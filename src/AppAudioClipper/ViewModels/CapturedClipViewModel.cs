using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AppAudioClipper.Core.Models;

namespace AppAudioClipper.ViewModels;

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
                _player.MediaEnded += (s, e) => IsPlaying = false;
                _player.MediaFailed += (s, e) => IsPlaying = false;
                _player.Open(new Uri(TempFilePath));
            }

            _player.Position = TimeSpan.Zero;
            _player.Play();
            IsPlaying = true;
        }
        catch
        {
            IsPlaying = false;
        }
    }

    public void Stop()
    {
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
