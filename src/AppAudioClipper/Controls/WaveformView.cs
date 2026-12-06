using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using AppAudioClipper.Core.Services;

namespace AppAudioClipper.Controls;

/// <summary>
/// Time ruler and waveform with the part outside the selection dimmed. The playhead and trim handles are
/// separate elements on top, so moving the playhead never redraws the audio.
/// </summary>
public sealed class WaveformView : FrameworkElement
{
    public const double RulerHeight = 18;

    private static readonly double[] TickSeconds =
        { 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200 };

    private WavPeaks.Waveform? _waveform;
    private Geometry? _envelope, _body;
    private Size _geometrySize;
    private long _durationMs;
    private double _start, _end = 1;

    public WavPeaks.Waveform? Waveform
    {
        get => _waveform;
        set
        {
            _waveform = value;
            _envelope = _body = null;
            InvalidateVisual();
        }
    }

    public void Show(long durationMs, double startFraction, double endFraction)
    {
        _durationMs = durationMs;
        _start = startFraction;
        _end = endFraction;
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width < 2 || height <= RulerHeight + 8) return;

        // Transparent fill so clicks land anywhere, not only on drawn pixels
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var area = new Rect(0, RulerHeight, width, height - RulerHeight);
        var selection = new Rect(_start * width, area.Y, Math.Max(0, (_end - _start) * width), area.Height);
        dc.DrawRectangle(Find("WaveSelectionBrush"), null, selection);
        DrawRuler(dc, width, height);

        double middle = Math.Floor(area.Y + area.Height / 2) + 0.5;
        dc.DrawLine(new Pen(Find("WaveCenterBrush"), 1), new Point(0, middle), new Point(width, middle));

        if (_waveform is not { Slices.Length: > 0 }) return;
        if (_envelope == null || _geometrySize != area.Size)
        {
            _geometrySize = area.Size;
            _envelope = Build(area, rms: false);
            _body = Build(area, rms: true);
        }

        DrawWave(dc, new Rect(0, area.Y, selection.Left, area.Height), "WaveMutedBrush", "WaveMutedBodyBrush");
        DrawWave(dc, selection, "WaveEnvelopeBrush", "WaveBodyBrush");
        DrawWave(dc, new Rect(selection.Right, area.Y, Math.Max(0, width - selection.Right), area.Height),
            "WaveMutedBrush", "WaveMutedBodyBrush");
    }

    private void DrawWave(DrawingContext dc, Rect clip, string envelope, string body)
    {
        if (clip.Width <= 0) return;
        dc.PushClip(new RectangleGeometry(clip));
        dc.DrawGeometry(Find(envelope), null, _envelope);
        dc.DrawGeometry(Find(body), null, _body);
        dc.Pop();
    }

    /// <summary>A filled outline with one point per pixel column.</summary>
    private Geometry Build(Rect area, bool rms)
    {
        var slices = _waveform!.Slices;
        int columns = Math.Max(2, (int)Math.Ceiling(area.Width));
        var top = new Point[columns];
        var bottom = new Point[columns];
        double middle = area.Y + area.Height / 2;
        // Quiet recordings are magnified (up to 8x) so their shape stays readable; the header shows the real peak
        double scale = (area.Height / 2 - 3) * Math.Min(8, 1 / Math.Max(1e-6, _waveform.Peak));

        for (int x = 0; x < columns; x++)
        {
            int from = (int)((long)x * slices.Length / columns);
            int to = Math.Max(from + 1, (int)((long)(x + 1) * slices.Length / columns));
            float min = float.MaxValue, max = float.MinValue;
            double squares = 0;
            for (int i = from; i < to; i++)
            {
                min = Math.Min(min, slices[i].Min);
                max = Math.Max(max, slices[i].Max);
                squares += (double)slices[i].Rms * slices[i].Rms;
            }
            if (rms)
            {
                float level = (float)Math.Sqrt(squares / (to - from));
                (min, max) = (Math.Max(min, -level), Math.Min(max, level));
            }

            double px = x * area.Width / (columns - 1);
            double y1 = middle - max * scale, y2 = middle - min * scale;
            if (y2 - y1 < 1) (y1, y2) = ((y1 + y2) / 2 - 0.5, (y1 + y2) / 2 + 0.5);
            top[x] = new Point(px, y1);
            bottom[columns - 1 - x] = new Point(px, y2);
        }

        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var g = geometry.Open())
        {
            g.BeginFigure(top[0], isFilled: true, isClosed: true);
            g.PolyLineTo(top, false, false);
            g.PolyLineTo(bottom, false, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private void DrawRuler(DrawingContext dc, double width, double height)
    {
        dc.DrawRectangle(Find("WaveRulerBrush"), null, new Rect(0, 0, width, RulerHeight));
        if (_durationMs <= 0) return;

        double seconds = _durationMs / 1000.0;
        double step = TickSeconds[^1];
        foreach (var candidate in TickSeconds)
        {
            if (candidate / seconds * width >= 72)
            {
                step = candidate;
                break;
            }
        }

        var tick = new Pen(Find("ControlEdgeBrush"), 1);
        var grid = new Pen(Find("WaveGridBrush"), 1);
        var font = new Typeface((FontFamily)FindResource("DisplayFont"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string format = step < 0.1 ? @"m\:ss\.ff" : step < 1 ? @"m\:ss\.f" : seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss";

        for (int i = 0; ; i++)
        {
            double time = i * step / 5;
            if (time > seconds) break;
            double x = Math.Floor(time / seconds * width) + 0.5;
            bool major = i % 5 == 0;
            dc.DrawLine(tick, new Point(x, RulerHeight - (major ? 7 : 3)), new Point(x, RulerHeight));
            if (!major) continue;

            if (i > 0) dc.DrawLine(grid, new Point(x, RulerHeight), new Point(x, height));
            var label = new FormattedText(TimeSpan.FromSeconds(time).ToString(format), CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, font, 10, Find("TertiaryTextBrush"), dpi);
            if (x + 4 + label.Width <= width) dc.DrawText(label, new Point(x + 4, 2));
        }
    }

    private Brush Find(string key) => (Brush)FindResource(key);
}
