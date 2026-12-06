using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AppAudioClipper.Core.Services;
using AppAudioClipper.ViewModels;

namespace AppAudioClipper.Controls;

/// <summary>
/// Waveform editor for the clip in DataContext. It only asks the clip for edits; the view model makes the new
/// files, so whoever hosts this must point DataContext at the replacement clip afterwards.
/// </summary>
public partial class ClipEditor : UserControl
{
    private const int Slices = 4000;
    private const long NudgeMs = 10;
    private const long BigNudgeMs = 500;
    private const long MinPieceMs = CapturedClipViewModel.MinPieceMs;

    private CapturedClipViewModel? _clip;
    private CancellationTokenSource? _load;
    private long _startMs, _endMs;
    private double _grabOffset;
    private bool _scrubbing, _resumeAfterScrub;

    public ClipEditor()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as CapturedClipViewModel);
        SizeChanged += (_, e) => LabelButtons(e.NewSize.Width);
        LabelButtons(0);
    }

    private long Duration => _clip?.DurationMs ?? 0;
    private bool IsTrimmed => _startMs > 0 || _endMs < Duration;

    private void LabelButtons(double width)
    {
        bool roomy = width >= 880;
        SplitButton.Content = roomy ? "Split at playhead" : "Split";
        MergeButton.Content = roomy ? "Merge with next" : "Merge next";
    }

    private void Attach(CapturedClipViewModel? clip)
    {
        if (clip == _clip) return;

        // Weak: a clip must not keep a discarded editor alive
        if (_clip != null) PropertyChangedEventManager.RemoveHandler(_clip, Clip_PropertyChanged, string.Empty);
        _load?.Cancel();

        // Nothing in progress may carry over to the next clip
        _scrubbing = false;
        Wave.ReleaseMouseCapture();
        StartHandle.CancelDrag();
        EndHandle.CancelDrag();

        _clip = clip;
        Wave.Waveform = null;
        EditorRoot.Visibility = clip == null ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = clip == null ? Visibility.Visible : Visibility.Collapsed;
        if (clip == null) return;

        PropertyChangedEventManager.AddHandler(clip, Clip_PropertyChanged, string.Empty);
        _startMs = 0;
        _endMs = clip.DurationMs;
        ShowName();
        ShowPlaying();
        ShowSelection();
        ShowCursor();
        _ = LoadWaveformAsync(clip.TempFilePath);
    }

    private async Task LoadWaveformAsync(string path)
    {
        var load = _load = new CancellationTokenSource();
        var token = load.Token;
        FormatText.Text = string.Empty;
        LoadText.Text = "Reading audio…";
        LoadText.Visibility = Visibility.Visible;

        try
        {
            var waveform = await Task.Run(() => WavPeaks.Read(path, Slices, token), token);
            if (token.IsCancellationRequested) return; // another clip is showing now

            Wave.Waveform = waveform;
            LoadText.Visibility = Visibility.Collapsed;
            var f = waveform.Format;
            string channels = f.Channels switch { 1 => "mono", 2 => "stereo", _ => $"{f.Channels} ch" };
            string peak = waveform.Peak > 0 ? $"Peak {20 * Math.Log10(waveform.Peak):0.0} dB" : "Silent";
            // Peak first: it is what survives when a narrow editor trims this line
            FormatText.Text = $"{peak} · {f.SampleRate / 1000.0:0.#} kHz · {f.Bits}-bit {channels}";
            FormatText.ToolTip = FormatText.Text;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            App.Log($"Could not draw waveform for '{path}': {ex.Message}");
            LoadText.Text = "Couldn't read this clip's audio.";
        }
    }

    private void Clip_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender != _clip) return;
        switch (e.PropertyName)
        {
            case nameof(CapturedClipViewModel.CursorFraction):
                ShowCursor();
                break;
            case nameof(CapturedClipViewModel.IsPlaying):
                ShowPlaying();
                break;
            case nameof(CapturedClipViewModel.CustomName):
                ShowName();
                break;
        }
    }

    // ==================== DISPLAY ====================

    private static string Time(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss\.ff");
    }

    private double Fraction(long ms) => Duration > 0 ? Math.Clamp((double)ms / Duration, 0, 1) : 0;

    private void ShowName()
    {
        NameText.Text = _clip?.CustomName;
        NameText.ToolTip = _clip?.CustomName;
    }

    private void ShowPlaying()
    {
        bool playing = _clip?.IsPlaying == true;
        PlayButton.Content = playing ? "" : "";
        PlayButton.ToolTip = playing ? "Stop (Space)" : "Play from the playhead (Space)";
        AutomationProperties.SetName(PlayButton, playing ? "Stop" : "Play");
    }

    private void ShowSelection()
    {
        Wave.Show(Duration, Fraction(_startMs), Fraction(_endMs));
        PlaceHandles();

        bool trimmed = IsTrimmed;
        RangeText.Text = trimmed ? $"{Time(_startMs)} – {Time(_endMs)}" : "Length";
        LengthText.Text = Time(_endMs - _startMs);
        LengthText.SetResourceReference(TextBlock.ForegroundProperty, trimmed ? "AccentBrush" : "PrimaryTextBrush");
        ApplyButton.IsEnabled = trimmed;
        ResetButton.Visibility = trimmed ? Visibility.Visible : Visibility.Hidden;
        AutomationProperties.SetHelpText(StartHandle, Time(_startMs));
        AutomationProperties.SetHelpText(EndHandle, Time(_endMs));
    }

    private void ShowCursor()
    {
        if (_clip == null) return;
        long cursor = (long)(_clip.CursorFraction * Duration);
        PositionText.Text = Time(cursor);
        Canvas.SetLeft(Playhead, _clip.CursorFraction * Wave.ActualWidth);
        SplitButton.IsEnabled = cursor >= MinPieceMs && cursor <= Duration - MinPieceMs;
    }

    private void PlaceHandles()
    {
        double width = Wave.ActualWidth;
        StartHandle.Height = EndHandle.Height = Math.Max(0, Wave.ActualHeight - WaveformView.RulerHeight);
        Canvas.SetLeft(StartHandle, Fraction(_startMs) * width);
        Canvas.SetLeft(EndHandle, Fraction(_endMs) * width - EndHandle.Width);
    }

    private void Wave_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        PlaceHandles();
        ShowCursor();
    }

    // ==================== TRIM HANDLES ====================

    private void MoveHandle(object handle, long ms)
    {
        long gap = Math.Min(MinPieceMs, Duration);
        if (handle == StartHandle) _startMs = Math.Clamp(ms, 0, Math.Max(0, _endMs - gap));
        else _endMs = Math.Clamp(ms, Math.Min(Duration, _startMs + gap), Duration);
        ShowSelection();
    }

    private void Handle_DragStarted(object sender, DragStartedEventArgs e)
    {
        ((Thumb)sender).Focus();
        double x = Fraction(sender == StartHandle ? _startMs : _endMs) * Wave.ActualWidth;
        _grabOffset = x - Mouse.GetPosition(Wave).X;
    }

    private void Handle_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (Wave.ActualWidth <= 0) return;
        double x = Mouse.GetPosition(Wave).X + _grabOffset;
        MoveHandle(sender, (long)Math.Round(x / Wave.ActualWidth * Duration));
    }

    private void Handle_KeyDown(object sender, KeyEventArgs e)
    {
        long current = sender == StartHandle ? _startMs : _endMs;
        if (Nudged(e, current) is not { } target) return;
        MoveHandle(sender, target);
        e.Handled = true;
    }

    /// <summary>Where an arrow, Home or End key moves a position, or null for other keys.</summary>
    private long? Nudged(KeyEventArgs e, long ms)
    {
        var modifiers = e.KeyboardDevice.Modifiers;
        if ((modifiers & ~ModifierKeys.Shift) != 0) return null;
        long step = modifiers.HasFlag(ModifierKeys.Shift) ? BigNudgeMs : NudgeMs;
        return e.Key switch
        {
            Key.Left => ms - step,
            Key.Right => ms + step,
            Key.Home => 0,
            Key.End => Duration,
            _ => null
        };
    }

    // ==================== PLAYHEAD ====================

    private void SeekToMouse(MouseEventArgs e)
    {
        if (_clip != null && Wave.ActualWidth > 0)
        {
            _clip.CursorFraction = Math.Clamp(e.GetPosition(Wave).X / Wave.ActualWidth, 0, 1);
        }
    }

    private void Wave_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_clip == null) return;
        Wave.Focus();
        _resumeAfterScrub = _clip.IsPlaying;
        _clip.Stop();
        _scrubbing = Wave.CaptureMouse();
        SeekToMouse(e);
        e.Handled = true;
    }

    private void Wave_MouseMove(object sender, MouseEventArgs e)
    {
        if (_scrubbing) SeekToMouse(e);
    }

    private void Wave_MouseUp(object sender, MouseButtonEventArgs e) => Wave.ReleaseMouseCapture();

    private void Wave_LostCapture(object sender, MouseEventArgs e)
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        if (_resumeAfterScrub) _clip?.Play();
    }

    private void Wave_KeyDown(object sender, KeyEventArgs e)
    {
        if (_clip == null || Nudged(e, (long)Math.Round(_clip.CursorFraction * Duration)) is not { } target) return;
        if (_clip.IsPlaying) _clip.SeekAndPlay(Fraction(target));
        else _clip.CursorFraction = Fraction(target);
        e.Handled = true;
    }

    // ==================== COMMANDS ====================

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_clip == null || e.KeyboardDevice.Modifiers != ModifierKeys.None) return;

        // A focused button keeps its own Space
        if (e.Key == Key.Space && e.OriginalSource is not ButtonBase)
        {
            if (!e.IsRepeat) _clip.TogglePlay();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && IsTrimmed)
        {
            ResetTrim();
            e.Handled = true;
        }
        else if (e.Key is Key.OemOpenBrackets or Key.OemCloseBrackets)
        {
            MoveHandle(e.Key == Key.OemOpenBrackets ? StartHandle : EndHandle, (long)Math.Round(_clip.CursorFraction * Duration));
            e.Handled = true;
        }
    }

    private void ResetTrim()
    {
        _startMs = 0;
        _endMs = Duration;
        ShowSelection();
    }

    // Each button hands focus back to the waveform, so the next Space plays instead of repeating the button

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        Wave.Focus();
        _clip?.TogglePlay();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        Wave.Focus();
        ResetTrim();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        Wave.Focus();
        // +1 keeps the final fraction of a millisecond when only the start moved
        _clip?.TrimToRange(_startMs, _endMs >= Duration ? Duration + 1 : _endMs);
    }

    private void Split_Click(object sender, RoutedEventArgs e)
    {
        Wave.Focus();
        _clip?.Edit(ClipEdit.Split);
    }

    private void Merge_Click(object sender, RoutedEventArgs e)
    {
        Wave.Focus();
        _clip?.Edit(ClipEdit.MergeWithNext);
    }
}
