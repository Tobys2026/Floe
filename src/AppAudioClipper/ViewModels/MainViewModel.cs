using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AppAudioClipper.Core.Audio;
using AppAudioClipper.Core.Models;
using AppAudioClipper.Core.Services;

namespace AppAudioClipper.ViewModels;

public partial class MainViewModel : ObservableObject
{
    // Shared frozen brushes (avoids allocating a new brush on every meter update); match MainWindow's palette
    private static readonly Brush SlateBrush = CreateFrozenBrush(94, 113, 133);      // idle signal
    private static readonly Brush DarkSlateBrush = CreateFrozenBrush(94, 113, 133);  // ready / ended
    private static readonly Brush GrayBrush = CreateFrozenBrush(94, 113, 133);
    private static readonly Brush CornflowerBrush = CreateFrozenBrush(110, 221, 176); // armed, waiting for audio
    private static readonly Brush EmeraldBrush = CreateFrozenBrush(110, 221, 176);
    private static readonly Brush SkyBrush = CreateFrozenBrush(110, 221, 176);
    private static readonly Brush RoseBrush = CreateFrozenBrush(255, 92, 108);        // recording
    private static readonly Brush AmberBrush = CreateFrozenBrush(245, 199, 107);      // silence gap

    // Meter ballistics, in percent of the 60 dB scale per second: fast attack, smooth hardware-style release
    private const double MeterReleasePerSecond = 40.0;  // ~24 dB/s
    private const double PeakHoldSeconds = 1.5;
    private const double PeakFallPerSecond = 25.0;      // ~15 dB/s
    private readonly Stopwatch _meterClock = Stopwatch.StartNew();
    private double _lastMeterTime;
    private double _peakHoldSinceLeft, _peakHoldSinceRight;

    private readonly Stopwatch _sessionClock = new();
    private readonly DispatcherTimer _sessionTimer;

    private AudioDspProcessor? _dspProcessor;
    private Action? _detachTimeline;
    private ProcessLoopbackCapture? _captureEngine;
    private string _currentSessionDir = string.Empty;
    private string _monitorDir = string.Empty;
    private readonly List<string> _recoveredSessionDirs = new();
    private readonly HashSet<Guid> _exportedClipIds = new();
    private readonly DispatcherTimer _titleRefreshTimer;
    private bool _isStarting;
    private int _dropoutDispatchQueued;

    // Meter/state events arrive ~100x per second from the audio thread. Only the latest value is kept
    // and at most one dispatcher callback is queued at a time, so the UI thread is never flooded.
    private MeterEventArgs? _pendingMeter;
    private int _meterDispatchQueued;
    private DspStateEventArgs? _pendingState;
    private int _stateDispatchQueued;

    [ObservableProperty]
    private ObservableCollection<AudioProcessInfo> _availableProcesses = new();

    [ObservableProperty]
    private AudioProcessInfo? _selectedProcess;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVoicePreset), nameof(IsMusicPreset), nameof(SettingsSummary))]
    private float _silenceThresholdDb = -45.0f;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVoicePreset), nameof(IsMusicPreset), nameof(SettingsSummary))]
    private float _maxSilenceDurationSeconds = 2.0f;

    [ObservableProperty]
    private bool _isSettingsOpen;

    /// <summary>Levels drawn by the live timeline; a fresh one for every recording or level test.</summary>
    [ObservableProperty]
    private LevelHistory _timelineHistory = new();

    public bool IsTimelineRunning => IsSessionActive || IsMonitoringOnly;

    /// <summary>The app being recorded, whatever happens to the picker's selection.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordingTitle))]
    private AudioProcessInfo? _recordingSource;

    /// <summary>The source's window title, unless it only repeats the song shown under it (Spotify does that).</summary>
    public string RecordingTitle =>
        RecordingSource?.WindowTitle is { } title && title != NowPlayingText ? title : string.Empty;

    private static (float Threshold, float Gap, bool Songs) Preset(bool music) =>
        music ? (-50.0f, 2.0f, true) : (-45.0f, 1.0f, false);

    private bool MatchesPreset(bool music)
    {
        var p = Preset(music);
        // Song detection can't change mid-recording, so it doesn't count then
        return Math.Abs(SilenceThresholdDb - p.Threshold) < 0.05f && Math.Abs(MaxSilenceDurationSeconds - p.Gap) < 0.05f
               && (IsSessionActive || UseTrackDetection == p.Songs);
    }

    public bool IsVoicePreset => MatchesPreset(false);
    public bool IsMusicPreset => MatchesPreset(true);

    public string SettingsSummary =>
        $"{SilenceThresholdDb:0} dB  ·  {MaxSilenceDurationSeconds:0.0} s gap{(UseTrackDetection ? "  ·  by song" : string.Empty)}";

    /// <summary>The clip shown in the editor.</summary>
    [ObservableProperty]
    private CapturedClipViewModel? _selectedClip;

    partial void OnSelectedClipChanged(CapturedClipViewModel? oldValue, CapturedClipViewModel? newValue)
    {
        if (oldValue != null)
        {
            oldValue.IsSelected = false;
            oldValue.Stop(); // never leave a clip playing that is no longer on show
        }
        if (newValue != null) newValue.IsSelected = true;
    }

    partial void OnIsReviewingChanged(bool value)
    {
        if (value) SelectedClip ??= Clips.FirstOrDefault();
        else foreach (var clip in Clips) clip.Stop();
    }

    public bool HasTickedClips => Clips.Any(c => c.SelectedForExport);

    private void RefreshExportButton()
    {
        OnPropertyChanged(nameof(ExportButtonText));
        OnPropertyChanged(nameof(HasTickedClips));
    }

    public string ExportButtonText => Clips.Count(c => c.SelectedForExport) switch
    {
        0 => "Export clips",
        1 => "Export 1 clip",
        var n => $"Export {n} clips"
    };

    [ObservableProperty]
    private float _currentDbfs = -96.0f;

    [ObservableProperty]
    private float _currentPeakDb = -96.0f;

    [ObservableProperty]
    private float _currentDbfsLeft = -96.0f;

    [ObservableProperty]
    private float _currentDbfsRight = -96.0f;

    [ObservableProperty]
    private double _currentMeterPercentage = 0.0;

    [ObservableProperty]
    private double _currentMeterPercentageLeft = 0.0;

    [ObservableProperty]
    private double _currentMeterPercentageRight = 0.0;

    [ObservableProperty]
    private double _peakHoldPercentageLeft;

    [ObservableProperty]
    private double _peakHoldPercentageRight;

    /// <summary>Running time of the current recording session, "hh:mm:ss".</summary>
    [ObservableProperty]
    private string _sessionElapsedText = "00:00:00";

    [ObservableProperty]
    private double _thresholdPercentage = 25.0; // (-45 - (-60)) / 60 * 100 = 25%

    [ObservableProperty]
    private string _signalStatusText = "IDLE";

    [ObservableProperty]
    private Brush _signalStatusColor = SlateBrush;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVoicePreset), nameof(IsMusicPreset), nameof(SettingsSummary))]
    private bool _useTrackDetection = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordingTitle))]
    private string _nowPlayingText = string.Empty;

    [ObservableProperty]
    private string _dropoutText = string.Empty;

    public bool IsNotSessionActive => !IsSessionActive;

    partial void OnIsSessionActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotSessionActive));
        OnPropertyChanged(nameof(IsTimelineRunning));
        OnPropertyChanged(nameof(IsVoicePreset));
        OnPropertyChanged(nameof(IsMusicPreset));
        // Stop the PC sleeping mid-recording. Per thread, and this always runs on the UI thread.
        SetThreadExecutionState(value ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED : ES_CONTINUOUS);
    }

    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    /// <summary>A problem the user must see; shown as a banner on both views until dismissed.</summary>
    [ObservableProperty]
    private string _alertText = string.Empty;

    private void Alert(string message, Exception? ex = null)
    {
        App.Log(ex == null ? message : $"{message} {ex}");
        AlertText = message;
        StatusMessage = message;
    }

    [RelayCommand]
    public void DismissAlert() => AlertText = string.Empty;

    /// <summary>Shown while recording if the chosen app hasn't made a sound yet.</summary>
    [ObservableProperty]
    private string _silentSourceText = string.Empty;

    private bool _heardSound;
    private uint _capturedPid;
    private string _capturedName = string.Empty;
    private double _lastProcessCheck;

    /// <summary>Notices when the recorded app has closed: Windows keeps "capturing" silence otherwise.</summary>
    private void CheckCapturedApp()
    {
        double now = _meterClock.Elapsed.TotalSeconds;
        if (now - _lastProcessCheck < 2.0) return;
        _lastProcessCheck = now;

        if (ProcessEnumerator.IsRunning(_capturedPid)) return;

        if (IsSessionActive)
        {
            StopSession();
            Alert($"{_capturedName} closed, so recording stopped. What was captured is ready to review.");
            _ = RefreshProcesses();
        }
        else if (IsMonitoringOnly)
        {
            StopMonitoringOnly();
            Alert($"{_capturedName} closed.");
            _ = RefreshProcesses();
        }
    }

    private void RememberCapturedApp(AudioProcessInfo app)
    {
        _capturedPid = app.Pid;
        _capturedName = app.FriendlyName;
    }

    public IReadOnlyList<KeyValuePair<ExportFormat, string>> ExportFormats { get; } = new[]
    {
        new KeyValuePair<ExportFormat, string>(ExportFormat.Wav16, "WAV 16-bit"),
        new KeyValuePair<ExportFormat, string>(ExportFormat.Wav24, "WAV 24-bit"),
        new KeyValuePair<ExportFormat, string>(ExportFormat.Flac, "FLAC"),
        new KeyValuePair<ExportFormat, string>(ExportFormat.Mp3, "MP3"),
    };

    [ObservableProperty]
    private ExportFormat _exportFormat = ExportFormat.Wav16;

    [RelayCommand]
    public void ApplyPreset(string preset)
    {
        var p = Preset(preset == "Music");
        SilenceThresholdDb = p.Threshold;
        MaxSilenceDurationSeconds = p.Gap;
        if (!IsSessionActive) UseTrackDetection = p.Songs;
    }

    [RelayCommand]
    public void ToggleRecording()
    {
        if (IsSessionActive) StopSession();
        else if (StartSessionCommand.CanExecute(null)) StartSessionCommand.Execute(null);
    }

    [RelayCommand]
    public void SplitNow()
    {
        if (!IsSessionActive) return;
        try
        {
            _dspProcessor?.SplitNow();
        }
        catch (Exception ex)
        {
            Alert($"Couldn't split the clip: {ex.Message}", ex);
        }
    }

    /// <summary>Clips not exported yet, ticked or not: closing or re-recording would delete all of them.</summary>
    public int UnexportedCount => Clips.Count(c => !_exportedClipIds.Contains(c.Id));

    private TrackMonitor? _trackMonitor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTimelineRunning))]
    private bool _isMonitoringOnly;

    [ObservableProperty]
    private bool _isSessionActive;

    [ObservableProperty]
    private bool _isReviewing;

    [ObservableProperty]
    private string _stateBadgeText = "Ready";

    [ObservableProperty]
    private Brush _stateBadgeColor = DarkSlateBrush;

    [ObservableProperty]
    private int _clipCount;

    public bool HasClips => ClipCount > 0;

    [ObservableProperty]
    private string _totalSessionDuration = "00:00";

    [ObservableProperty]
    private ObservableCollection<CapturedClipViewModel> _clips = new();

    [ObservableProperty]
    private string _prefixText = "Clip_";

    [ObservableProperty]
    private string _exportDirectory = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>True while clips are being copied; anything that deletes temp files is blocked meanwhile.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(DiscardSessionCommand))]
    private bool _isExporting;

    private bool CanModifySession() => !IsExporting;

    public MainViewModel()
    {
        Clips.CollectionChanged += (_, _) => RefreshExportButton();

        string defaultMusicDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "Floe");

        var settings = SettingsStore.Load();
        SilenceThresholdDb = Math.Clamp(settings.SilenceThresholdDb, -60.0f, -20.0f);
        MaxSilenceDurationSeconds = Math.Clamp(settings.MaxSilenceDurationSeconds, 0.5f, 5.0f);
        UseTrackDetection = settings.UseTrackDetection;
        PrefixText = settings.PrefixText ?? "Clip_";
        ExportDirectory = string.IsNullOrWhiteSpace(settings.ExportDirectory) ? defaultMusicDir : settings.ExportDirectory;

        ExportFormat = Enum.IsDefined(settings.ExportFormat) ? settings.ExportFormat : ExportFormat.Wav16;

        UpdateThresholdPercentage();

        // Run process discovery asynchronously so window renders instantly
        _ = RefreshProcesses();

        // Window titles (e.g. Spotify showing the current song) change; keep the list's labels fresh
        _titleRefreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
        _titleRefreshTimer.Tick += async (_, _) => await RefreshWindowTitlesAsync();
        _titleRefreshTimer.Start();

        _sessionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _sessionTimer.Tick += (_, _) =>
        {
            UpdateSessionElapsed();
            CheckCapturedApp();
            SilentSourceText = IsSessionActive && !_heardSound && _sessionClock.Elapsed.TotalSeconds > 10
                ? $"No sound from {_capturedName} yet. Check it is playing, or lower the silence threshold."
                : string.Empty;
        };
    }

    private void UpdateSessionElapsed()
    {
        var t = _sessionClock.Elapsed;
        SessionElapsedText = $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}";
    }

    private void ResetMeters()
    {
        CurrentDbfs = -96.0f;
        CurrentPeakDb = -96.0f;
        CurrentMeterPercentage = 0.0;
        CurrentMeterPercentageLeft = 0.0;
        CurrentMeterPercentageRight = 0.0;
        PeakHoldPercentageLeft = 0.0;
        PeakHoldPercentageRight = 0.0;
        SignalStatusText = "IDLE";
        SignalStatusColor = SlateBrush;
    }

    private async Task RefreshWindowTitlesAsync()
    {
        // While recording only the header card's title matters
        var snapshot = IsSessionActive && RecordingSource != null
            ? new List<AudioProcessInfo> { RecordingSource }
            : AvailableProcesses.ToList();
        if (snapshot.Count == 0) return;
        var titles = await Task.Run(() =>
        {
            var map = new Dictionary<uint, string>();
            foreach (var info in snapshot)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)info.Pid);
                    string title = proc.MainWindowTitle;
                    if (!string.IsNullOrWhiteSpace(title)) map[info.Pid] = title;
                }
                catch { }
            }
            return map;
        });

        foreach (var info in snapshot)
        {
            if (titles.TryGetValue(info.Pid, out var title) && info.WindowTitle != title)
            {
                info.WindowTitle = title;
            }
        }
        OnPropertyChanged(nameof(RecordingTitle));
    }

    /// <summary>
    /// Dialog owned by the main window: centred over the app and kept with it, rather than an ownerless box
    /// that can end up behind other windows. Closing it without choosing returns <see cref="MessageBoxResult.None"/>.
    /// </summary>
    private static MessageBoxResult ShowMessage(string text, string caption, MessageBoxButton button, MessageBoxImage icon,
        string yes = "Yes", string no = "No", MessageBoxResult destructive = MessageBoxResult.None)
    {
        bool nested = IsShowingDialog; // an export can finish while the close question is up
        IsShowingDialog = true;
        try
        {
            return ThemedDialog.Show(Application.Current?.MainWindow, text, caption, button, icon, yes, no, destructive);
        }
        finally
        {
            IsShowingDialog = nested;
        }
    }

    public static bool IsShowingDialog { get; private set; }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    partial void OnClipCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasClips));
    }

    partial void OnSilenceThresholdDbChanged(float value)
    {
        if (_dspProcessor != null)
        {
            _dspProcessor.SilenceThresholdDb = value;
        }
        UpdateThresholdPercentage();
    }

    partial void OnMaxSilenceDurationSecondsChanged(float value)
    {
        if (_dspProcessor != null)
        {
            _dspProcessor.MaxSilenceDurationMs = (int)(value * 1000.0f);
        }
    }

    private void UpdateThresholdPercentage()
    {
        // Map [-60dBFS, 0dBFS] to [0%, 100%]
        double pct = (SilenceThresholdDb - (-60.0)) / 60.0 * 100.0;
        ThresholdPercentage = Math.Clamp(pct, 0.0, 100.0);
    }

    [RelayCommand]
    public async Task RefreshProcesses()
    {
        try
        {
            // Enumeration touches COM, process handles and icons: keep it off the UI thread
            var processes = await Task.Run(ProcessEnumerator.EnumerateProcesses);
            var prevPid = SelectedProcess?.Pid;
            var prevName = SelectedProcess?.ProcessName;

            AvailableProcesses.Clear();
            foreach (var proc in processes)
            {
                AvailableProcesses.Add(proc);
            }

            if (prevPid.HasValue)
            {
                // Same process, else the same app after a restart
                SelectedProcess = AvailableProcesses.FirstOrDefault(p => p.Pid == prevPid.Value)
                                  ?? AvailableProcesses.FirstOrDefault(p => p.ProcessName == prevName)
                                  ?? AvailableProcesses.FirstOrDefault();
            }
            else
            {
                SelectedProcess = AvailableProcesses.FirstOrDefault(p => p.HasActiveAudio)
                                  ?? AvailableProcesses.FirstOrDefault();
            }

        }
        catch (Exception ex)
        {
            StatusMessage = $"Process enumeration error: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanModifySession))]
    public async Task StartSession()
    {
        if (_isStarting || IsSessionActive || IsExporting) return;

        if (SelectedProcess == null)
        {
            ShowMessage("Please select an application to record.", "No App Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int pending = UnexportedCount;
        if (pending > 0)
        {
            var answer = ShowMessage(
                $"You have {pending} clip(s) from the previous session that haven't been exported.\n\nStarting a new recording will delete them. Continue?",
                "Unexported Clips", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                yes: "Delete them", no: "Keep", destructive: MessageBoxResult.Yes);
            if (answer != MessageBoxResult.Yes) return;
        }

        _isStarting = true;
        if (IsMonitoringOnly)
        {
            StopMonitoringOnly();
        }

        // Read once: the selection can change while we await
        var target = SelectedProcess;

        // The previous session's files are only deleted once the new capture is really running
        string previousSessionDir = _currentSessionDir;
        try
        {
            // 1. Create unique session temp directory
            string sessionId = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24];
            _currentSessionDir = Path.Combine(Path.GetTempPath(), "AppAudioClipper", $"session_{sessionId}");
            Directory.CreateDirectory(_currentSessionDir);

            // 2. Initialize DSP processor
            _dspProcessor = new AudioDspProcessor(_currentSessionDir)
            {
                BitsPerSample = 24,
                SilenceThresholdDb = SilenceThresholdDb,
                MaxSilenceDurationMs = (int)(MaxSilenceDurationSeconds * 1000.0f)
            };

            _dspProcessor.MeterUpdated += OnMeterUpdated;
            _dspProcessor.StateChanged += OnStateChanged;
            _dspProcessor.ClipCreated += OnClipCreated;
            var history = new LevelHistory();
            _detachTimeline = history.Follow(_dspProcessor);

            // 2b. Optional: follow the app's "now playing" info to split and name clips per song
            if (UseTrackDetection)
            {
                await StartTrackMonitorAsync(target.ProcessName, _dspProcessor);
            }

            // 3. Initialize & Start WASAPI Capture
            _captureEngine = new ProcessLoopbackCapture(target.Pid, _dspProcessor);
            _captureEngine.CaptureError += OnCaptureError;
            _captureEngine.DropoutDetected += OnDropoutDetected;
            await _captureEngine.StartAsync();

            // Capture is live: now it is safe to retire the previous session
            ClearClips();
            BatchExporter.CleanupSessionDirectory(previousSessionDir);
            CleanupRecoveredDirs();
            DropoutText = string.Empty;
            AlertText = string.Empty;
            RememberCapturedApp(target);
            _heardSound = false;
            _sessionClock.Restart();
            UpdateSessionElapsed();
            _sessionTimer.Start();
            RecordingSource = target;
            TimelineHistory = history;
            IsReviewing = false;
            IsSessionActive = true;
            StateBadgeText = "Waiting for audio";
            StateBadgeColor = CornflowerBrush;
            StatusMessage = string.Empty;
            App.Log($"Recording started: {target.ProcessName}");
            WarnIfDiskLow();
        }
        catch (OperationCanceledException)
        {
            // The capture was torn down while it was starting (e.g. the window closed); nothing to report
            TearDownCapture();
            BatchExporter.CleanupSessionDirectory(_currentSessionDir);
            _currentSessionDir = previousSessionDir;
            NowPlayingText = string.Empty;
        }
        catch (Exception ex)
        {
            TearDownCapture();
            BatchExporter.CleanupSessionDirectory(_currentSessionDir); // the new, empty folder
            _currentSessionDir = previousSessionDir;                   // previous clips stay playable/exportable
            NowPlayingText = string.Empty;
            string hint = Environment.OSVersion.Version.Build < 20348
                ? "Per-app recording is only officially supported on Windows 11."
                : "Make sure the selected app is still running.";
            Alert($"Couldn't start recording: {ex.Message} {hint}", ex);
        }
        finally
        {
            _isStarting = false;
        }
    }

    private void WarnIfDiskLow()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!);
            if (drive.AvailableFreeSpace < 3L * 1024 * 1024 * 1024)
            {
                Alert($"Drive {drive.Name} has only {drive.AvailableFreeSpace / (1024 * 1024)} MB free. Recording uses about 1 GB per hour.");
            }
        }
        catch (Exception ex)
        {
            App.Log($"Free space check failed: {ex.Message}");
        }
    }

    private void ClearClips()
    {
        ClearUndo();
        SelectedClip = null;
        foreach (var clip in Clips)
        {
            clip.Release(); // closes the file so the folder can be deleted
        }
        Clips.Clear();
        _exportedClipIds.Clear();
        ClipCount = 0;
        TotalSessionDuration = "00:00";
    }

    private void CleanupRecoveredDirs()
    {
        foreach (var dir in _recoveredSessionDirs)
        {
            BatchExporter.CleanupSessionDirectory(dir);
        }
        _recoveredSessionDirs.Clear();
    }

    private void OnDropoutDetected(object? sender, EventArgs e)
    {
        // Rare event, but coalesce anyway so a burst can't flood the dispatcher
        if (Interlocked.Exchange(ref _dropoutDispatchQueued, 1) != 0) return;

        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            Volatile.Write(ref _dropoutDispatchQueued, 0);
            if (!ReferenceEquals(sender, _captureEngine)) return;

            long count = _captureEngine?.DropoutCount ?? 0;
            if (count > 0)
            {
                DropoutText = $"Warning: {count} audio dropout(s) detected. Some clips may have small gaps.";
            }
        }, DispatcherPriority.Background);
    }

    private async Task StartTrackMonitorAsync(string processName, AudioDspProcessor dsp)
    {
        var monitor = new TrackMonitor(processName);
        monitor.TrackChanged += (_, track) =>
        {
            // null = the app's media session went away: later clips stop using the old song's name
            dsp.NotifyTrackChanged(track?.DisplayName);
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_trackMonitor, monitor)) return; // session already ended
                NowPlayingText = track?.DisplayName ?? "Waiting for track info...";
            });
        };

        if (await monitor.StartAsync())
        {
            _trackMonitor = monitor;
            dsp.NotifyTrackChanged(monitor.Current?.DisplayName);
            NowPlayingText = monitor.Current?.DisplayName ?? "Waiting for track info...";
        }
        else
        {
            monitor.Dispose();
            NowPlayingText = "Track info unavailable";
        }
    }

    [RelayCommand]
    public void StopSession()
    {
        if (!IsSessionActive) return;

        TearDownCapture();

        _sessionClock.Stop();
        _sessionTimer.Stop();
        UpdateSessionElapsed();

        IsSessionActive = false;
        SilentSourceText = string.Empty;
        ResetMeters();
        StateBadgeText = "Session ended";
        StateBadgeColor = DarkSlateBrush;
        NowPlayingText = string.Empty;

        UpdateSessionTotals();

        // Switch to Review View
        IsReviewing = true;
        StatusMessage = string.Empty;
    }

    /// <summary>
    /// Stops and disposes the capture engine and DSP processor. Safe to call in any state,
    /// including after a partially failed start.
    /// </summary>
    private void TearDownCapture()
    {
        var engine = _captureEngine;
        var dsp = _dspProcessor;
        _captureEngine = null;
        _dspProcessor = null;
        _trackMonitor?.Dispose();
        _trackMonitor = null;

        // Detach live UI feeds first so late meter/state events can't overwrite the final UI state.
        // ClipCreated and the timeline stay attached: the flush delivers or discards the clip in progress.
        var detachTimeline = _detachTimeline;
        _detachTimeline = null;
        if (dsp != null)
        {
            dsp.MeterUpdated -= OnMeterUpdated;
            dsp.StateChanged -= OnStateChanged;
        }
        if (engine != null)
        {
            engine.CaptureError -= OnCaptureError;
            engine.DropoutDetected -= OnDropoutDetected;
        }
        Interlocked.Exchange(ref _pendingMeter, null);
        Interlocked.Exchange(ref _pendingState, null);

        // Separate blocks: a failure in one (e.g. disk full while saving the last clip) must not skip the other
        try { engine?.Dispose(); } catch (Exception ex) { App.Log($"Capture engine dispose failed: {ex.Message}"); }
        try { dsp?.Dispose(); } catch (Exception ex) { App.Log($"DSP dispose failed: {ex.Message}"); }

        detachTimeline?.Invoke();
        if (dsp != null)
        {
            dsp.ClipCreated -= OnClipCreated;
        }
    }

    private void OnCaptureError(object? sender, Exception ex)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(sender, _captureEngine)) return;

            if (IsSessionActive)
            {
                StopSession();
            }
            else if (IsMonitoringOnly)
            {
                StopMonitoringOnly();
            }
            Alert($"Recording stopped unexpectedly: {ex.Message}", ex);
        });
    }

    private void OnMeterUpdated(object? sender, MeterEventArgs e)
    {
        Interlocked.Exchange(ref _pendingMeter, e);
        if (Interlocked.Exchange(ref _meterDispatchQueued, 1) == 0)
        {
            Application.Current?.Dispatcher.InvokeAsync(ApplyPendingMeter, DispatcherPriority.Background);
        }
    }

    private void ApplyPendingMeter()
    {
        Volatile.Write(ref _meterDispatchQueued, 0);
        var e = Interlocked.Exchange(ref _pendingMeter, null);
        if (e == null || (!IsSessionActive && !IsMonitoringOnly)) return;

        CurrentDbfs = e.Dbfs;
        CurrentPeakDb = e.PeakDb;
        CurrentDbfsLeft = e.DbfsLeft;
        CurrentDbfsRight = e.DbfsRight;

        double now = _meterClock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastMeterTime, 0.0, 0.5);
        _lastMeterTime = now;

        // Rise instantly, fall smoothly, so the bars read like a hardware meter instead of flickering
        CurrentMeterPercentageLeft = Math.Max(ToMeterPercent(e.DbfsLeft), CurrentMeterPercentageLeft - MeterReleasePerSecond * dt);
        CurrentMeterPercentageRight = Math.Max(ToMeterPercent(e.DbfsRight), CurrentMeterPercentageRight - MeterReleasePerSecond * dt);
        CurrentMeterPercentage = Math.Max(CurrentMeterPercentageLeft, CurrentMeterPercentageRight);

        PeakHoldPercentageLeft = UpdatePeakHold(PeakHoldPercentageLeft, ToMeterPercent(e.PeakDbLeft), ref _peakHoldSinceLeft, now, dt);
        PeakHoldPercentageRight = UpdatePeakHold(PeakHoldPercentageRight, ToMeterPercent(e.PeakDbRight), ref _peakHoldSinceRight, now, dt);

        if (e.Dbfs >= SilenceThresholdDb)
        {
            _heardSound = true;
            SignalStatusText = "AUDIO ACTIVE (ABOVE THRESHOLD)";
            SignalStatusColor = EmeraldBrush;
        }
        else
        {
            SignalStatusText = "SILENT (BELOW THRESHOLD)";
            SignalStatusColor = SlateBrush;
        }
    }

    // Map [-60dBFS, 0dBFS] to [0%, 100%]
    private static double ToMeterPercent(float db) => Math.Clamp((db + 60.0) / 60.0 * 100.0, 0.0, 100.0);

    /// <summary>Holds the loudest recent peak for a moment, then lets it fall.</summary>
    private static double UpdatePeakHold(double held, double peak, ref double heldSince, double now, double dt)
    {
        if (peak >= held)
        {
            heldSince = now;
            return peak;
        }
        if (now - heldSince < PeakHoldSeconds) return held;
        return Math.Max(peak, held - PeakFallPerSecond * dt);
    }

    [RelayCommand]
    public async Task ToggleMonitoring()
    {
        if (IsSessionActive) return;

        if (IsMonitoringOnly)
        {
            StopMonitoringOnly();
        }
        else
        {
            await StartMonitoringOnly();
        }
    }

    private async Task StartMonitoringOnly()
    {
        if (_isStarting) return;

        if (SelectedProcess == null)
        {
            ShowMessage("Please select an application to monitor.", "No App Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _isStarting = true;
        var target = SelectedProcess;
        try
        {
            // Kept separate from _currentSessionDir so monitoring never clobbers a recorded session awaiting review
            string sessionId = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24];
            _monitorDir = Path.Combine(Path.GetTempPath(), "AppAudioClipper", $"monitor_{sessionId}");

            _dspProcessor = new AudioDspProcessor(_monitorDir)
            {
                SilenceThresholdDb = SilenceThresholdDb,
                MaxSilenceDurationMs = (int)(MaxSilenceDurationSeconds * 1000.0f),
                MeterOnly = true
            };

            _dspProcessor.MeterUpdated += OnMeterUpdated;
            var history = new LevelHistory();
            _detachTimeline = history.Follow(_dspProcessor);
            _captureEngine = new ProcessLoopbackCapture(target.Pid, _dspProcessor);
            _captureEngine.CaptureError += OnCaptureError;
            await _captureEngine.StartAsync();

            TimelineHistory = history;
            IsMonitoringOnly = true;
            RememberCapturedApp(target);
            _sessionTimer.Start();
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            StopMonitoringOnly();
            ShowMessage($"Could not start audio monitor:\n\n{ex.Message}", "Monitor Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isStarting = false;
        }
    }

    private void StopMonitoringOnly()
    {
        _sessionTimer.Stop();
        TearDownCapture();
        BatchExporter.CleanupSessionDirectory(_monitorDir);
        _monitorDir = string.Empty;

        IsMonitoringOnly = false;
        ResetMeters();
        StatusMessage = string.Empty;
    }

    /// <summary>Asks before closing if that would throw away recordings. Returns false to keep the window open.</summary>
    public bool ConfirmClose()
    {
        int pending = UnexportedCount;
        if (!IsSessionActive && !IsExporting && pending == 0) return true;

        string what = IsExporting
            ? "An export is still running. Closing now will interrupt it and delete the clips that haven't been copied yet."
            : IsSessionActive
                ? "A recording is in progress. Closing now will discard everything captured in it."
                : $"You have {pending} clip(s) that haven't been exported. Closing now will delete them.";

        return ShowMessage($"{what}\n\nClose anyway?", "Close Floe",
            MessageBoxButton.YesNo, MessageBoxImage.Warning,
            yes: "Close anyway", no: "Keep open", destructive: MessageBoxResult.Yes) == MessageBoxResult.Yes;
    }

    public void Cleanup()
    {
        SaveSettings();

        try
        {
            _titleRefreshTimer.Stop();
            _sessionTimer.Stop();
            foreach (var clip in Clips)
            {
                clip.Release();
            }
            TearDownCapture();
            BatchExporter.CleanupSessionDirectory(_monitorDir);
            BatchExporter.CleanupSessionDirectory(_currentSessionDir);
            CleanupRecoveredDirs();
        }
        catch { }
    }

    /// <summary>
    /// Offers back recordings left in the temp folder by a crash or forced close.
    /// Call once after the window is shown.
    /// </summary>
    public async Task RecoverOrphanedSessionsAsync()
    {
        try
        {
            // List the folders now, before the user can start a session, so a new live folder is never included
            var dirs = ClipRecovery.FindOrphanedSessionDirs(_currentSessionDir);

            // Reading song-length WAVs takes a while: keep the window responsive
            var loaded = await Task.Run(() =>
            {
                ClipRecovery.DeleteOrphanedMonitorDirs();

                var found = new List<(string Dir, List<CapturedClip> Clips)>();
                foreach (var dir in dirs)
                {
                    var clips = ClipRecovery.LoadClips(dir, out bool hadErrors);
                    if (clips.Count > 0)
                    {
                        found.Add((dir, clips));
                    }
                    else if (!hadErrors)
                    {
                        BatchExporter.CleanupSessionDirectory(dir); // nothing worth keeping
                    }
                    else
                    {
                        // Unreadable right now (locked, I/O error): leave it alone rather than risk deleting audio
                        App.Log($"Recovery: could not read clips in '{dir}', leaving it in place.");
                    }
                }
                return found;
            });

            if (loaded.Count == 0) return;

            // The user started recording or is reviewing something else meanwhile; offer it next launch instead
            if (IsSessionActive || _isStarting || Clips.Count > 0) return;

            int total = loaded.Sum(l => l.Clips.Count);
            App.Log($"Recovery: offering {total} clip(s) from {loaded.Count} folder(s).");
            var answer = ShowMessage(
                $"Found {total} unexported clip(s) from a previous session that ended unexpectedly.\n\nRecover them for review? If you don't, they are deleted for good. Press Esc to decide next time.",
                "Recover Recordings", MessageBoxButton.YesNo, MessageBoxImage.Question,
                yes: "Recover", no: "Delete them", destructive: MessageBoxResult.No);
            App.Log($"Recovery: answer = {answer}.");

            // Only an explicit "No" throws recordings away. If the prompt closed any other way (or failed to show),
            // keep the files and ask again next launch.
            if (answer == MessageBoxResult.No)
            {
                foreach (var (dir, _) in loaded) BatchExporter.CleanupSessionDirectory(dir);
                return;
            }
            if (answer != MessageBoxResult.Yes) return;

            foreach (var (dir, clips) in loaded)
            {
                _recoveredSessionDirs.Add(dir);
                foreach (var clip in clips)
                {
                    AddClipViewModel(clip);
                }
            }

            ClipCount = Clips.Count;
            UpdateSessionTotals();
            IsReviewing = true;
            StatusMessage = $"Recovered {total} clip(s) from a previous session.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Recovery failed: {ex.Message}";
        }
    }

    private void OnStateChanged(object? sender, DspStateEventArgs e)
    {
        Interlocked.Exchange(ref _pendingState, e);
        if (Interlocked.Exchange(ref _stateDispatchQueued, 1) == 0)
        {
            Application.Current?.Dispatcher.InvokeAsync(ApplyPendingState, DispatcherPriority.Background);
        }
    }

    private void ApplyPendingState()
    {
        Volatile.Write(ref _stateDispatchQueued, 0);
        var e = Interlocked.Exchange(ref _pendingState, null);
        if (e == null || !IsSessionActive) return;

        switch (e.State)
        {
            case DspState.Idle:
                StateBadgeText = "Waiting for audio";
                StateBadgeColor = SkyBrush;
                break;
            case DspState.Recording:
                StateBadgeText = $"Recording clip {e.ClipIndex}";
                StateBadgeColor = RoseBrush;
                break;
            case DspState.SilenceWatch:
                float maxSilence = e.MaxSilenceSeconds > 0 ? e.MaxSilenceSeconds : MaxSilenceDurationSeconds;
                StateBadgeText = $"Silence {e.SilenceElapsedSeconds:F1} / {maxSilence:F1} s";
                StateBadgeColor = AmberBrush;
                break;
        }
    }

    private void OnClipCreated(object? sender, CapturedClip clip)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            AddClipViewModel(clip);
            ClipCount = Clips.Count;
            UpdateSessionTotals();
            StatusMessage = $"Captured {clip.CustomName} ({clip.FormattedDuration})";
        });
    }

    private void AddClipViewModel(CapturedClip clip)
    {
        var vm = CreateClipViewModel(clip);
        Clips.Add(vm);
        if (IsReviewing) SelectedClip ??= vm; // the last clip can arrive after the view opened
    }

    private CapturedClipViewModel CreateClipViewModel(CapturedClip clip)
    {
        var vm = new CapturedClipViewModel(clip);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CapturedClipViewModel.SelectedForExport)) RefreshExportButton();
        };
        vm.PlaybackRequested += (_, _) =>
        {
            // Stop other clips when one starts playing, and close their players so a long review doesn't pile them up
            foreach (var other in Clips)
            {
                if (other != vm) other.Release();
            }
        };
        vm.DeleteRequested += (_, _) => DeleteClip(vm);
        vm.EditRequested += (_, edit) => EditClip(vm, edit);
        return vm;
    }

    private void UpdateSessionTotals()
    {
        long totalMs = Clips.Sum(c => c.DurationMs);
        var ts = TimeSpan.FromMilliseconds(totalMs);
        TotalSessionDuration = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
    }

    [RelayCommand]
    public void SelectAll()
    {
        foreach (var clip in Clips) clip.SelectedForExport = true;
    }

    [RelayCommand]
    public void DeselectAll()
    {
        foreach (var clip in Clips) clip.SelectedForExport = false;
    }

    [RelayCommand]
    public void BrowseExportDirectory()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select Export Destination Folder",
            InitialDirectory = Directory.Exists(ExportDirectory) ? ExportDirectory : Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)
        };

        if (dialog.ShowDialog() == true)
        {
            ExportDirectory = dialog.FolderName;
        }
    }

    [RelayCommand]
    public async Task ExportSelected()
    {
        if (!IsReviewing) return; // Ctrl+E reaches here from the Record view too
        var selected = Clips.Where(c => c.SelectedForExport).Select(c => c.Model).ToList();
        if (selected.Count == 0)
        {
            ShowMessage("Please select at least one clip to export.", "No Clips Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.IsNullOrWhiteSpace(ExportDirectory))
        {
            ShowMessage("Please specify an export directory.", "Directory Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string targetDir = ExportDirectory;
        var format = ExportFormat;
        StatusMessage = $"Exporting {selected.Count} clip(s)...";

        BatchExportResult result;
        IsExporting = true;
        try
        {
            // File copies of song-length clips can take a while; keep the window responsive
            result = await Task.Run(() => BatchExporter.ExportClips(selected, targetDir, format));
        }
        finally
        {
            IsExporting = false;
        }

        foreach (var id in result.ExportedClipIds) _exportedClipIds.Add(id);
        foreach (var clip in Clips) clip.IsExported = _exportedClipIds.Contains(clip.Id);
        App.Log($"Export: {result.ExportedCount} ok, {result.Errors.Count} failed, format {format}.");
        StatusMessage = $"Exported {result.ExportedCount} clips to {targetDir}.";
        SaveSettings();

        if (result.Errors.Count > 0)
        {
            string err = string.Join("\n", result.Errors.Take(5));
            ShowMessage($"Export finished with warnings/errors:\n{err}", "Export Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            var open = ShowMessage($"Successfully exported {result.ExportedCount} clip(s) to:\n{targetDir}\n\nOpen the folder now?",
                "Export Complete", MessageBoxButton.YesNo, MessageBoxImage.Information,
                yes: "Open folder", no: "Not now");
            if (open == MessageBoxResult.Yes) OpenExportFolder();
        }
    }

    [RelayCommand]
    public void OpenExportFolder()
    {
        if (string.IsNullOrWhiteSpace(ExportDirectory) || !Directory.Exists(ExportDirectory))
        {
            StatusMessage = "The export folder doesn't exist yet. Export some clips first.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{ExportDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Couldn't open the folder: {ex.Message}";
        }
    }

    private void SaveSettings()
    {
        SettingsStore.Save(new AppSettings
        {
            SilenceThresholdDb = SilenceThresholdDb,
            MaxSilenceDurationSeconds = MaxSilenceDurationSeconds,
            ExportDirectory = ExportDirectory,
            UseTrackDetection = UseTrackDetection,
            PrefixText = PrefixText,
            ExportFormat = ExportFormat
        });
    }

    [RelayCommand(CanExecute = nameof(CanModifySession))]
    public void DiscardSession()
    {
        if (IsExporting) return;

        var confirm = ShowMessage("Are you sure you want to discard this entire session and all captured clips?",
            "Discard Session", MessageBoxButton.YesNo, MessageBoxImage.Question,
            yes: "Discard", no: "Keep", destructive: MessageBoxResult.Yes);

        if (confirm != MessageBoxResult.Yes) return;

        ClearClips();
        BatchExporter.CleanupSessionDirectory(_currentSessionDir);
        CleanupRecoveredDirs();

        IsReviewing = false;
        TimelineHistory = new LevelHistory();
        StateBadgeText = "Ready";
        StateBadgeColor = GrayBrush;
        StatusMessage = "Session discarded.";
    }

    [RelayCommand]
    public void ShowReview()
    {
        if (!IsSessionActive) IsReviewing = true; // never ends a recording; Stop does that
    }

    [RelayCommand]
    public void ReturnToDashboard()
    {
        IsReviewing = false;

        // Don't clobber the live badge while a recording is in progress
        if (!IsSessionActive)
        {
            StateBadgeText = "Ready";
            StateBadgeColor = GrayBrush;
        }
    }
}
