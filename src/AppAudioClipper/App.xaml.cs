using System;
using System.IO;
using System.Windows;

namespace AppAudioClipper;

public partial class App : Application
{
    // Logs live in the user's local app data: the install folder may be read-only (e.g. Program Files)
    public static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppAudioClipper", "logs");
    private static readonly string LogFile = Path.Combine(LogDir, "startup.log");
    private static bool _errorDialogShown;
    private static readonly object LogLock = new();

    public static string Version => typeof(App).Assembly.GetName().Version?.ToString(3) ?? "unknown";

    // Only one copy may run: a second copy's crash recovery would treat the first copy's live
    // recording folder as abandoned and could delete it.
    private static System.Threading.Mutex? _singleInstanceMutex;

    public static void Log(string message)
    {
        try
        {
            lock (LogLock) // audio, export and UI threads all log
            {
                Directory.CreateDirectory(LogDir);
                File.AppendAllText(LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
            Console.WriteLine($"[Floe] {message}");
        }
        catch { }
    }

    private static void WriteCrashLog(string kind, string error)
    {
        Log($"[{kind}] {error}");
        try
        {
            Directory.CreateDirectory(LogDir);
            File.WriteAllText(Path.Combine(LogDir, $"crash_{DateTime.Now:yyyyMMdd_HHmmss}.log"), error);
        }
        catch { }
    }

    private static void TrimLogFile()
    {
        try
        {
            var info = new FileInfo(LogFile);
            // Keep the previous log: it usually holds the problem being reported
            if (info.Exists && info.Length > 512 * 1024) info.MoveTo(LogFile + ".old", overwrite: true);
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstanceMutex = new System.Threading.Mutex(true, @"Local\AppAudioClipper.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            if (!ActivateExistingInstance())
            {
                MessageBox.Show("Floe is already running. Switch to the open window to continue.",
                    "Floe", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown(0);
            return;
        }

        TrimLogFile();
        Log("=================================================");
        Log($" Floe {Version} starting on {Environment.OSVersion.VersionString}");
        Log("=================================================");

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            WriteCrashLog("Unhandled Domain Exception", args.ExceptionObject.ToString() ?? "Unknown domain error");
        };

        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            Log("[Unobserved Task Exception] " + args.Exception);
            args.SetObserved();
        };

        // Keep the app (and the user's unexported recordings) alive after a UI-thread error
        DispatcherUnhandledException += (s, args) =>
        {
            WriteCrashLog("Dispatcher Unhandled Exception", args.Exception.ToString());
            args.Handled = true;

            if (!_errorDialogShown)
            {
                _errorDialogShown = true;
                MessageBox.Show(
                    $"An unexpected error occurred:{Environment.NewLine}{Environment.NewLine}{args.Exception.Message}{Environment.NewLine}{Environment.NewLine}Your recordings have not been affected. " +
                    "Details were written to the log folder.",
                    "Floe", MessageBoxButton.OK, MessageBoxImage.Warning);
                _errorDialogShown = false;
            }
        };

        base.OnStartup(e);

        try
        {
            Log("Creating MainWindow instance...");
            var window = new MainWindow();
            this.MainWindow = window;

            Log("Calling window.Show()...");
            window.Show();

            Log("Activating window...");
            window.Activate();
            window.Focus();

            Log("MainWindow displayed successfully.");
        }
        catch (Exception ex)
        {
            string fatalMsg = $"Fatal error creating or displaying MainWindow:\n\n{ex}";
            Log(fatalMsg);
            MessageBox.Show(fatalMsg, "Floe - Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>Brings the already-running copy's window to the front. Returns false if it has no window yet.</summary>
    private static bool ActivateExistingInstance()
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            foreach (var other in System.Diagnostics.Process.GetProcessesByName(self.ProcessName))
            {
                using (other)
                {
                    if (other.Id == self.Id) continue;
                    IntPtr hwnd = other.MainWindowHandle;
                    if (hwnd == IntPtr.Zero) continue;

                    if (Core.Interop.NativeMethods.IsIconic(hwnd))
                    {
                        Core.Interop.NativeMethods.ShowWindow(hwnd, Core.Interop.NativeMethods.SW_RESTORE);
                    }
                    Core.Interop.NativeMethods.SetForegroundWindow(hwnd);
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }
        _singleInstanceMutex = null;
        base.OnExit(e);
    }
}
