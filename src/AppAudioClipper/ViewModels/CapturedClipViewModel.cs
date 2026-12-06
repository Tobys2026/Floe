using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AppAudioClipper.Core.Models;

namespace AppAudioClipper.ViewModels;

public enum ClipEdit
{
    TrimStart,
    TrimEnd,
    Split,
    MergeWithNext,
    /// <summary>Keep only <see cref="CapturedClipViewModel.TrimRange"/>.</summary>
    TrimToRange
}

public partial class CapturedClipViewModel : ObservableObject
{
    // One MediaPlayer per clip: loads asynchronously (no UI freeze on song-length files), raises MediaEnded,
    // and stopping one clip can never cut off another one.
    private MediaPlayer? _player;

    [ObservableProperty]
    private CapturedClip _model;

    [ObservableProperty]
    private string _customName;

    [ObservableProperty]
    private bool _selectedForExport;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isExported;

    /// <summary>Shown in the editor. Set by the main view model only.</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>Playhead, 0..1 of the clip. Playback starts here and edits cut here.</summary>
    [ObservableProperty]
    private double _cursorFraction;

    private DispatcherTimer? _cursorTimer;

    /// <summary>No edit leaves a piece shorter than this.</summary>
    public const long MinPieceMs = 50;

    /// <summary>The part to keep when <see cref="ClipEdit.TrimToRange"/> is requested.</summary>
    public (long FromMs, long ToMs) TrimRange { get; private set; }

    public Guid Id => Model.Id;
    public int Index => Model.Index;
    public string DefaultName => Model.DefaultName;
    public string TempFilePath => Model.TempFilePath;
    public long DurationMs => Model.DurationMs;
    public string FormattedDuration => Model.FormattedDuration;
    public float PeakDb => Model.PeakDb;
    public float[] WaveformPeaks => Model.WaveformPeaks;

    public event EventHandler? PlaybackRequested;
    public event EventHandler? DeleteRequested;
    public event EventHandler<ClipEdit>? EditRequested;

    public CapturedClipViewModel(CapturedClip model)
    {
        _model = model;
        _customName = model.CustomName;
        _selectedForExport = model.SelectedForExport;
    }

    partial void OnCustomNameChanged(string value)
    {
        Model.CustomName = value;
        // Crash recovery reads the name from this sidecar
        if (!File.Exists(TempFilePath)) return;
        try { File.WriteAllText(Path.ChangeExtension(TempFilePath, ".name"), value); } catch { }
    }

    partial void OnSelectedForExportChanged(bool value)
    {
        Model.SelectedForExport = value;
    }

    [RelayCommand]
    public void TogglePlay()
    {
        if (IsPlaying)
        {
            Stop();
        }
        else
        {
            Play();
        }
    }

    public void Play()
    {
        if (!File.Exists(TempFilePath)) return;

        try
        {
            PlaybackRequested?.Invoke(this, EventArgs.Empty);

            if (_player == null)
            {
                _player = new MediaPlayer();
                _player.MediaEnded += (s, e) =>
                {
                    StopCursorTimer();
                    CursorFraction = 0;
                    IsPlaying = false;
                };
                _player.MediaFailed += (s, e) =>
                {
                    StopCursorTimer();
                    IsPlaying = false;
                };
                _player.Open(new Uri(TempFilePath));
            }

            _player.Position = TimeSpan.FromMilliseconds(PlayStartMs(CursorFraction, DurationMs));
            _player.Play();
            IsPlaying = true;

            _cursorTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background,
                (_, _) =>
                {
                    if (IsPlaying && _player != null && DurationMs > 0)
                    {
                        CursorFraction = Math.Clamp(_player.Position.TotalMilliseconds / DurationMs, 0, 1);
                    }
                }, Dispatcher.CurrentDispatcher);
            _cursorTimer.Start();
        }
        catch
        {
            IsPlaying = false;
        }
    }

    /// <summary>Where playback begins: at the playhead, or from the top when it is at the very end.</summary>
    public static double PlayStartMs(double cursorFraction, long durationMs)
    {
        double ms = cursorFraction * durationMs;
        return ms < durationMs - MinPieceMs ? ms : 0;
    }

    private void StopCursorTimer() => _cursorTimer?.Stop();

    /// <summary>Moves the playhead there and plays from it.</summary>
    public void SeekAndPlay(double fraction)
    {
        Stop();
        CursorFraction = Math.Clamp(fraction, 0, 1);
        Play();
    }

    [RelayCommand]
    public void Edit(ClipEdit edit)
    {
        Stop();
        EditRequested?.Invoke(this, edit);
    }

    /// <summary>Trims both ends in one edit, so one undo brings both back.</summary>
    public void TrimToRange(long fromMs, long toMs)
    {
        TrimRange = (fromMs, toMs);
        Edit(ClipEdit.TrimToRange);
    }

    public void Stop()
    {
        StopCursorTimer();
        try
        {
            _player?.Stop();
        }
        catch { }
        IsPlaying = false;
    }

    /// <summary>Stops playback and closes the file so it can be deleted.</summary>
    public void Release()
    {
        Stop();
        try
        {
            _player?.Close();
        }
        catch { }
        _player = null;
    }

    [RelayCommand]
    public void Delete()
    {
        Release();
        DeleteRequested?.Invoke(this, EventArgs.Empty);
    }
}
