using System;
using System.Collections.Generic;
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

    /// <summary>Playhead, 0..1 of the clip. Playback starts here and edits cut here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorOffset), nameof(HasCursor), nameof(CursorText))]
    private double _cursorFraction;

    /// <summary>On-screen width of the mini waveform (64 bars of 2 px with 0.6 px margins).</summary>
    public const double WaveformWidth = 204.8;

    public double CursorOffset => CursorFraction * WaveformWidth;
    public bool HasCursor => CursorFraction > 0;
    public string CursorText => TimeSpan.FromMilliseconds(CursorFraction * DurationMs).ToString(@"m\:ss\.f");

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

    public IReadOnlyList<double> WaveformHeights { get; }

    public event EventHandler? PlaybackRequested;
    public event EventHandler? DeleteRequested;
    public event EventHandler<ClipEdit>? EditRequested;

    public CapturedClipViewModel(CapturedClip model)
    {
        _model = model;
        _customName = model.CustomName;
        _selectedForExport = model.SelectedForExport;

        // Generate height list (2.0 to 24.0 pixels) for mini waveform visual
        var heights = new List<double>();
        if (model.WaveformPeaks != null && model.WaveformPeaks.Length > 0)
        {
            foreach (var p in model.WaveformPeaks)
            {
                heights.Add(Math.Max(2.0, p * 24.0));
            }
        }
        else
        {
            for (int i = 0; i < 48; i++) heights.Add(2.0);
        }
        WaveformHeights = heights;
    }

    partial void OnCustomNameChanged(string value)
    {
        Model.CustomName = value;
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

            _player.Position = TimeSpan.FromMilliseconds(CursorFraction < 0.99 ? CursorFraction * DurationMs : 0);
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
