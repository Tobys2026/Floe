using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace AppAudioClipper.Controls;

/// <summary>The small waveform in a clip row: thin bars that fill whatever width the row has, plus the playhead.</summary>
public sealed class MiniWave : FrameworkElement
{
    private const double Pitch = 4, BarWidth = 2;

    public static readonly DependencyProperty PeaksProperty = Register<IReadOnlyList<float>?>(nameof(Peaks), null);
    public static readonly DependencyProperty FillProperty = Register<Brush?>(nameof(Fill), null);
    public static readonly DependencyProperty CursorFractionProperty = Register(nameof(CursorFraction), 0.0);

    private static DependencyProperty Register<T>(string name, T fallback) => DependencyProperty.Register(
        name, typeof(T), typeof(MiniWave),
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<float>? Peaks
    {
        get => (IReadOnlyList<float>?)GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public double CursorFraction
    {
        get => (double)GetValue(CursorFractionProperty);
        set => SetValue(CursorFractionProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height)); // clickable between bars

        var peaks = Peaks;
        int bars = (int)(width / Pitch);
        for (int i = 0; i < bars; i++)
        {
            double level = 0;
            if (peaks is { Count: > 0 })
            {
                // Interpolate, so a wide row doesn't turn 64 peaks into blocky steps
                double at = (double)i / Math.Max(1, bars - 1) * (peaks.Count - 1);
                int low = (int)at, high = Math.Min(low + 1, peaks.Count - 1);
                level = peaks[low] + (peaks[high] - peaks[low]) * (at - low);
            }
            double h = Math.Max(2, level * height);
            dc.DrawRoundedRectangle(Fill, null, new Rect(i * Pitch, (height - h) / 2, BarWidth, h), 1, 1);
        }

        if (CursorFraction > 0 && TryFindResource("PrimaryTextBrush") is Brush cursor)
        {
            dc.DrawRectangle(cursor, null, new Rect(Math.Min(CursorFraction * width, width - 1.5), 0, 1.5, height));
        }
    }
}
