using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using AppAudioClipper.Core.Interop;
using AppAudioClipper.Core.Models;

namespace AppAudioClipper.Core.Services;

public class ProcessEnumerator
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    public static List<AudioProcessInfo> EnumerateProcesses()
    {
        var result = new Dictionary<uint, AudioProcessInfo>();
        var currentPid = (uint)Environment.ProcessId;

        // 1. Discover processes with active WASAPI audio sessions
        var (audioPids, activePids) = GetAudioSessionProcessIds();
        foreach (var pid in audioPids)
        {
            if (pid == 0 || pid == currentPid) continue;

            try
            {
                string procName = GetProcessNameByPid(pid);
                string? exePath = GetProcessExecutablePath(pid);

                var info = new AudioProcessInfo
                {
                    Pid = pid,
                    ProcessName = procName,
                    WindowTitle = string.Empty,
                    HasActiveAudio = activePids.Contains(pid),
                    Icon = ExtractIconFromPath(exePath)
                };
                result[pid] = info;
            }
            catch { }
        }

        // 2. Discover processes via Process.GetProcesses() (fast and comprehensive)
        try
        {
            var processes = Process.GetProcesses();
            foreach (var proc in processes)
            {
                try
                {
                    uint pid = (uint)proc.Id;
                    if (pid == 0 || pid == currentPid) continue;

                    string title = proc.MainWindowTitle;
                    bool hasWindow = proc.MainWindowHandle != IntPtr.Zero && !string.IsNullOrWhiteSpace(title);

                    if (result.TryGetValue(pid, out var existing))
                    {
                        if (string.IsNullOrEmpty(existing.WindowTitle) && !string.IsNullOrWhiteSpace(title))
                        {
                            existing.WindowTitle = title;
                        }
                    }
                    else if (hasWindow || audioPids.Contains(pid))
                    {
                        string procName = proc.ProcessName + ".exe";
                        string? exePath = GetProcessExecutablePath(pid);

                        result[pid] = new AudioProcessInfo
                        {
                            Pid = pid,
                            ProcessName = procName,
                            WindowTitle = title,
                            HasActiveAudio = activePids.Contains(pid),
                            Icon = ExtractIconFromPath(exePath)
                        };
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }

        // 3. Discover any additional top-level windows via EnumWindows
        try
        {
            IntPtr shellWnd = NativeMethods.GetShellWindow();
            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (hWnd == shellWnd || !NativeMethods.IsWindowVisible(hWnd))
                    return true;

                int length = NativeMethods.GetWindowTextLength(hWnd);
                if (length == 0) return true;

                var sb = new StringBuilder(length + 1);
                NativeMethods.GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString();

                if (string.IsNullOrWhiteSpace(title)) return true;

                NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0 || pid == currentPid) return true;

                if (result.TryGetValue(pid, out var existing))
                {
                    if (string.IsNullOrEmpty(existing.WindowTitle))
                    {
                        existing.WindowTitle = title;
                    }
                }
                else
                {
                    string procName = GetProcessNameByPid(pid);
                    string? exePath = GetProcessExecutablePath(pid);

                    result[pid] = new AudioProcessInfo
                    {
                        Pid = pid,
                        ProcessName = procName,
                        WindowTitle = title,
                        HasActiveAudio = activePids.Contains(pid),
                        Icon = ExtractIconFromPath(exePath)
                    };
                }

                return true;
            }, IntPtr.Zero);
        }
        catch { }

        // Browsers play audio from helper processes. Capture covers a process *tree*, so list only the top
        // process of each app: one entry, and it survives helpers restarting.
        var parents = GetParentProcessIds();
        var apps = GroupUnderRoot(result.Values, parents, pid => GetProcessNameByPid(pid));
        foreach (var app in apps)
        {
            string? path = GetProcessExecutablePath(app.Pid);
            app.Icon ??= ExtractIconFromPath(path);
            app.FriendlyName = GetFriendlyName(path, app.ProcessName);
        }

        // Sort: active audio first, then applications with titles, then alphabetical
        var sorted = new List<AudioProcessInfo>(apps);
        sorted.Sort((a, b) =>
        {
            if (a.HasActiveAudio != b.HasActiveAudio)
                return a.HasActiveAudio ? -1 : 1;

            bool aHasTitle = !string.IsNullOrWhiteSpace(a.WindowTitle);
            bool bHasTitle = !string.IsNullOrWhiteSpace(b.WindowTitle);
            if (aHasTitle != bHasTitle)
                return aHasTitle ? -1 : 1;

            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        return sorted;
    }

    /// <summary>Merges each process into its highest ancestor that has the same executable name.</summary>
    public static List<AudioProcessInfo> GroupUnderRoot(IEnumerable<AudioProcessInfo> processes,
        IReadOnlyDictionary<uint, uint> parents, Func<uint, string> nameOf)
    {
        var apps = new Dictionary<uint, AudioProcessInfo>();
        foreach (var info in processes)
        {
            uint root = info.Pid;
            var seen = new HashSet<uint> { root }; // reused PIDs can form a loop
            while (parents.TryGetValue(root, out uint parent) && parent != 0 && seen.Add(parent) &&
                   string.Equals(nameOf(parent), info.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                root = parent;
            }

            if (!apps.TryGetValue(root, out var app))
            {
                apps[root] = app = new AudioProcessInfo { Pid = root, ProcessName = info.ProcessName };
            }
            app.HasActiveAudio |= info.HasActiveAudio;
            app.Icon ??= info.Icon;
            // The root's own title wins over a helper's
            if (info.WindowTitle.Length > 0 && (app.WindowTitle.Length == 0 || info.Pid == root)) app.WindowTitle = info.WindowTitle;
        }
        return new List<AudioProcessInfo>(apps.Values);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32 entry);

    private static Dictionary<uint, uint> GetParentProcessIds()
    {
        var map = new Dictionary<uint, uint>();
        IntPtr snapshot = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == new IntPtr(-1)) return map;
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (bool ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
            {
                map[entry.th32ProcessID] = entry.th32ParentProcessID;
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return map;
    }

    /// <summary>"Google Chrome" rather than "chrome.exe".</summary>
    private static string GetFriendlyName(string? exePath, string processName)
    {
        try
        {
            if (exePath != null)
            {
                string? description = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
                if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
            }
        }
        catch { }
        return Path.GetFileNameWithoutExtension(processName);
    }

    /// <summary>False once the process has exited.</summary>
    public static bool IsRunning(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string GetProcessNameByPid(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName + ".exe";
        }
        catch
        {
            return $"PID_{pid}.exe";
        }
    }

    private static string? GetProcessExecutablePath(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;

        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageName(hProc, 0, sb, ref size))
            {
                return sb.ToString();
            }
        }
        catch { }
        finally
        {
            CloseHandle(hProc);
        }

        return null;
    }

    private const int AudioSessionStateActive = 1;
    private const uint DEVICE_STATE_ACTIVE = 1;

    /// <summary>
    /// Returns every process that owns an audio session on any active output device, and the subset whose
    /// session is currently active (actually rendering sound), not merely open or paused.
    /// </summary>
    private static (HashSet<uint> All, HashSet<uint> Active) GetAudioSessionProcessIds()
    {
        var all = new HashSet<uint>();
        var active = new HashSet<uint>();
        try
        {
            Type? enumeratorType = Type.GetTypeFromCLSID(ComGuids.CLSID_MMDeviceEnumerator);
            if (enumeratorType == null) return (all, active);

            var enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(enumeratorType);
            if (enumerator == null) return (all, active);

            int hr = enumerator.EnumAudioEndpoints(EDataFlow.eRender, DEVICE_STATE_ACTIVE, out var devicesObj);
            if (hr != 0 || devicesObj is not IMMDeviceCollection devices) return (all, active);

            if (devices.GetCount(out uint deviceCount) != 0) return (all, active);

            for (uint d = 0; d < deviceCount; d++)
            {
                try
                {
                    if (devices.Item(d, out var device) != 0 || device == null) continue;
                    CollectSessions(device, all, active);
                    Marshal.ReleaseComObject(device);
                }
                catch { }
            }
        }
        catch { }

        return (all, active);
    }

    private static void CollectSessions(IMMDevice device, HashSet<uint> all, HashSet<uint> active)
    {
        var iidSessionManager2 = ComGuids.IID_IAudioSessionManager2;
        int hr = device.Activate(ref iidSessionManager2, 1 /* CLSCTX_INPROC_SERVER */, IntPtr.Zero, out var sessionMgrObj);
        if (hr != 0 || sessionMgrObj == null) return;

        var sessionMgr = (IAudioSessionManager2)sessionMgrObj;
        hr = sessionMgr.GetSessionEnumerator(out var sessionEnum);
        if (hr != 0 || sessionEnum == null) return;

        if (sessionEnum.GetCount(out int count) != 0) return;

        for (int i = 0; i < count; i++)
        {
            hr = sessionEnum.GetSession(i, out var sessionControl);
            if (hr == 0 && sessionControl is IAudioSessionControl2 sessionControl2)
            {
                if (sessionControl2.GetProcessId(out uint pid) == 0 && pid > 0)
                {
                    all.Add(pid);
                    if (sessionControl2.GetState(out int state) == 0 && state == AudioSessionStateActive)
                    {
                        active.Add(pid);
                    }
                }
            }
            if (sessionControl != null) Marshal.ReleaseComObject(sessionControl);
        }

        Marshal.ReleaseComObject(sessionEnum);
        Marshal.ReleaseComObject(sessionMgr);
    }

    private static BitmapSource? ExtractIconFromPath(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return null;

        try
        {
            using var icon = Icon.ExtractAssociatedIcon(exePath);
            if (icon != null)
            {
                var bmp = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bmp.Freeze();
                return bmp;
            }
        }
        catch { }

        return null;
    }
}
