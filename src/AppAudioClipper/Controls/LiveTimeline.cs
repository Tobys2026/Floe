using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AppAudioClipper.Core.Audio;

namespace AppAudioClipper.Controls;

/// <summary>
/// Scrolling waveform of a <see cref="LevelHistory"/> (newest on the right) that shows audio being cut
/// into clips, with the silence threshold as a draggable, keyboard-adjustable line.
/// </summary>
public sealed class LiveTimeline : FrameworkElement
{
    public const double MinThresholdDb = -60, MaxThresholdDb = -20;
    private const double ScaleFloorDb = -60;

    private const int SlicesPerColumn = 2;      // 100 ms per bar
    private const double ColumnPitch = 3;       // DIPs, snapped to whole device pixels
    private const double HeaderHeight = 26, FooterHeight = 20, GutterWidth = 62, PadLeft = 10;
    private const double GrabDistance = 8;

    public static readonly DependencyProperty HistoryProperty = DependencyProperty.Register(
        nameof(History), typeof(LevelHistory), typeof(LiveTimeline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThresholdDbProperty = DependencyProperty.Register(
        nameof(ThresholdDb), typeof(double), typeof(LiveTimeline),
        new FrameworkPropertyMetadata(-45.0,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnThresholdChanged, CoerceThreshold));

    public static readonly DependencyProperty IsRunningProperty = DependencyProperty.Register(
        nameof(IsRunning), typeof(bool), typeof(LiveTimeline),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender,
            (d, _) => ((LiveTimeline)d).UpdateTimer()));

    public LevelHistory? History
    {
        get => (LevelHistory?)GetValue(HistoryProperty);
        set => SetValue(HistoryProperty, value);
    }

    public double ThresholdDb
    {
        get => (double)GetValue(ThresholdDbProperty);
        set => SetValue(ThresholdDbProperty, value);
    }

    public bool IsRunning
    {
        get => (bool)GetValue(IsRunningProperty);
        set => SetValue(IsRunningProperty, value);
    }

    private readonly LevelSlice[] _slices = new LevelSlice[LevelHistory.Capacity];
    private DispatcherTimer? _timer;
    private long _drawnVersion = -1;
    private int _dragSide;          // +1 upper line, -1 its mirror, 0 not dragging
    private bool _hovering;
    private Palette? _palette;

    public LiveTimeline()
    {
        Focusable = true;
        FocusVisualStyle = null;    // OnRender draws its own focus ring
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Loaded += (_, _) => UpdateTimer();
        Unloaded += (_, _) => _timer?.Stop();
        IsVisibleChanged += (_, _) => UpdateTimer();
    }

    private static object CoerceThreshold(DependencyObject d, object value)
    {
        double db = (double)value;
        return double.IsNaN(db) ? -45.0 : Math.Clamp(db, MinThresholdDb, MaxThresholdDb);
    }

    private static void OnThresholdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (UIElementAutomationPeer.FromElement((LiveTimeline)d) is { } peer)
        {
            peer.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, e.OldValue, e.NewValue);
        }
    }

    // ==================== REDRAW TIMER ====================

    private void UpdateTimer()
    {
        if (IsRunning && IsLoaded && IsVisible)
        {
            if (_timer == null)
            {
                // 30 ms lands on every second system tick, i.e. about 32 fps
                _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
                _timer.Tick += (_, _) =>
                {
                    if (History is { } h && h.Version != _drawnVersion
                        && Window.GetWindow(this)?.WindowState != WindowState.Minimized)
                    {
                        InvalidateVisual();
                    }
                };
            }
            _timer.Start();
        }
        else
        {
            _timer?.Stop();
        }
        if (IsVisible) InvalidateVisual();
    }

    // ==================== INPUT ====================

    private (double Center, double Half) Axis()
    {
        double half = Math.Max(1, (ActualHeight - HeaderHeight - FooterHeight) / 2);
        return (HeaderHeight + half, half);
    }

    private static double Amplitude(double db, double half) =>
        Math.Clamp((db - ScaleFloorDb) / -ScaleFloorDb, 0, 1) * half;

    /// <summary>Which threshold line (+1 upper, -1 mirror) a point would grab, or 0.</summary>
    private int HitSide(Point p)
    {
        var (center, half) = Axis();
        if (p.Y < HeaderHeight - GrabDistance || p.Y > center + half + GrabDistance) return 0;
        if (p.X >= ActualWidth - GutterWidth) return p.Y <= center + GrabDistance ? 1 : -1;
        double a = Amplitude(ThresholdDb, half);
        double upper = Math.Abs(p.Y - (center - a)), lower = Math.Abs(p.Y - (center + a));
        if (Math.Min(upper, lower) > GrabDistance) return 0;
        return upper <= lower ? 1 : -1;
    }

    private void DragTo(double y)
    {
        var (center, half) = Axis();
        double distance = (center - y) * _dragSide;
        SetThreshold(Math.Round(ScaleFloorDb - distance / half * ScaleFloorDb));
    }

    // SetCurrentValue keeps the caller's two-way binding alive
    private void SetThreshold(double db) => SetCurrentValue(ThresholdDbProperty, db);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var p = e.GetPosition(this);
        _dragSide = HitSide(p);
        if (_dragSide != 0)
        {
            CaptureMouse();
            // Grabbing the line must not nudge it; clicking the scale jumps to that level
            if (p.X >= ActualWidth - GutterWidth) DragTo(p.Y);
            InvalidateVisual();
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_dragSide != 0)
        {
            DragTo(p.Y);
            return;
        }
        SetHover(HitSide(p) != 0);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragSide != 0) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragSide = 0;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        SetHover(false);
    }

    private void SetHover(bool hovering)
    {
        Cursor = hovering ? Cursors.SizeNS : null;
        if (_hovering == hovering) return;
        _hovering = hovering;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        double? db = e.Key switch
        {
            Key.Up => ThresholdDb + 1,
            Key.Down => ThresholdDb - 1,
            Key.PageUp => ThresholdDb + 5,
            Key.PageDown => ThresholdDb - 5,
            Key.Home => MinThresholdDb,
            Key.End => MaxThresholdDb,
            _ => null
        };
        if (db is null || Keyboard.Modifiers != ModifierKeys.None) return;
        SetThreshold(db.Value);
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(LiveTimeline owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(LiveTimeline);
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;

        protected override string GetNameCore()
        {
            string name = base.GetNameCore();
            return string.IsNullOrEmpty(name) ? "Silence threshold in decibels" : name;
        }

        public override object? GetPattern(PatternInterface pattern) =>
            pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);

        public double Value => owner.ThresholdDb;
        public double Minimum => MinThresholdDb;
        public double Maximum => MaxThresholdDb;
        public double SmallChange => 1;
        public double LargeChange => 5;
        public bool IsReadOnly => false;

        public void SetValue(double value)
        {
            if (!owner.IsEnabled) throw new ElementNotEnabledException();
            owner.SetThreshold(value);
        }
    }

    // ==================== DRAWING ====================

    protected override Size MeasureOverride(Size availableSize) =>
        new(0, Math.Min(140, availableSize.Height));

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= GutterWidth + PadLeft || height <= HeaderHeight + FooterHeight) return;

        var p = _palette ??= new Palette(this);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var (center, half) = Axis();
        var plot = new Rect(PadLeft, HeaderHeight, width - PadLeft - GutterWidth, half * 2);

        dc.DrawRoundedRectangle(p.Inset, p.EdgePen, new Rect(0.5, 0.5, width - 1, height - 1), 8, 8);
        DrawGrid(dc, p, plot, center, half, dpi);

        LevelSnapshot snap = default;
        if (History is { } history)
        {
            _drawnVersion = history.Version;
            snap = history.CopyTo(_slices);
        }

        dc.PushClip(new RectangleGeometry(new Rect(plot.X, 0, plot.Width, height)));
        if (snap.Count > 0) DrawWave(dc, p, plot, center, half, snap, dpi);
        else DrawGhost(dc, p, plot, center, half);
        dc.Pop();

        DrawThreshold(dc, p, plot, center, half, dpi);
        if (snap.Count == 0) DrawEmptyText(dc, p, plot, center, dpi);

        if (IsKeyboardFocused)
        {
            dc.DrawRoundedRectangle(null, p.FocusPen, new Rect(1, 1, width - 2, height - 2), 7.5, 7.5);
        }
    }

    private void DrawGrid(DrawingContext dc, Palette p, Rect plot, double center, double half, double dpi)
    {
        double thresholdY = center - Amplitude(ThresholdDb, half);
        foreach (int db in new[] { 0, -20, -40 })
        {
            double a = Amplitude(db, half);
            double up = Snap(center - a, dpi), down = Snap(center + a, dpi);
            dc.DrawRectangle(p.Grid, null, new Rect(plot.X, up, plot.Width, 1 / dpi));
            dc.DrawRectangle(p.Grid, null, new Rect(plot.X, down - 1 / dpi, plot.Width, 1 / dpi));

            // The threshold readout takes priority over a scale number it would cover
            if (Math.Abs(up - thresholdY) < 15) continue;
            var label = Text(db.ToString(CultureInfo.InvariantCulture), 10, p.Tertiary, dpi);
            dc.DrawText(label, new Point(plot.Right + 10, up - label.Height / 2));
        }
        dc.DrawRectangle(p.CenterLine, null, new Rect(plot.X, Snap(center, dpi), plot.Width, 1 / dpi));

        // Time ruler: fixed positions measured back from "now"
        double pitch = Pitch(dpi);
        double secondsPerDip = SlicesPerColumn * LevelHistory.SliceMs / 1000.0 / pitch;
        double y = plot.Bottom + 4;
        var now = Text("now", 10, p.Secondary, dpi);
        dc.DrawText(now, new Point(plot.Right - now.Width, y));
        int step = plot.Width < 900 ? 5 : 10;
        for (int s = step; s <= LevelHistory.Capacity * LevelHistory.SliceMs / 1000; s += step)
        {
            double x = plot.Right - s / secondsPerDip;
            var label = Text($"-{s} s", 10, p.Tertiary, dpi);
            if (x - label.Width / 2 < plot.X) break;
            dc.DrawRectangle(p.CenterLine, null, new Rect(Snap(x, dpi), plot.Bottom, 1 / dpi, 3));
            dc.DrawText(label, new Point(x - label.Width / 2, y));
        }
    }

    private static double Pitch(double dpi) => Math.Max(2, Math.Round(ColumnPitch * dpi)) / dpi;

    private static double Snap(double v, double dpi) => Math.Round(v * dpi) / dpi;

    private void DrawWave(DrawingContext dc, Palette p, Rect plot, double center, double half,
        LevelSnapshot snap, double dpi)
    {
        double pitch = Pitch(dpi);
        double barWidth = pitch - Math.Max(1, Math.Round(dpi)) / dpi;
        double right = Snap(plot.Right, dpi);
        double threshold = ThresholdDb;

        // Columns are aligned to absolute slice positions so bars don't shimmer as they scroll
        long newest = (snap.FirstIndex + snap.Count - 1) / SlicesPerColumn;
        long oldest = Math.Max(snap.FirstIndex / SlicesPerColumn, newest - (long)(plot.Width / pitch) - 1);
        double X(long column) => right - (newest - column + 1) * pitch;

        (float Db, int Clip) Column(long column)
        {
            float db = -96f;
            int clip = 0;
            long from = Math.Max(column * SlicesPerColumn, snap.FirstIndex);
            long to = Math.Min((column + 1) * SlicesPerColumn, snap.FirstIndex + snap.Count);
            for (long i = from; i < to; i++)
            {
                var s = _slices[i - snap.FirstIndex];
                db = Math.Max(db, s.Db);
                if (s.Clip > 0) clip = s.Clip;
            }
            return (db, clip);
        }

        // 1. Clip regions and their labels
        double labelEnd = plot.X;
        long start = oldest;
        while (start <= newest)
        {
            int clip = Column(start).Clip;
            long end = start + 1;
            while (end <= newest && Column(end).Clip == clip) end++;

            if (clip > 0)
            {
                bool cutBefore = start > oldest && Column(start - 1).Clip > 0;
                bool cutAfter = end <= newest && Column(end).Clip > 0;
                double x0 = X(start) + (cutBefore ? 4 : -1);
                double x1 = X(end) - (cutAfter ? 4 : 0);
                if (x1 > x0)
                {
                    var region = new Rect(x0, plot.Y, x1 - x0, plot.Height);
                    dc.DrawRectangle(p.ClipWash, null, region);
                    dc.DrawRectangle(p.Accent, null, new Rect(x0, plot.Y - 3, x1 - x0, 2));
                    // End posts only where the clip really starts or stops
                    if (start > oldest) dc.DrawRectangle(p.ClipEdge, null, new Rect(x0, plot.Y - 3, 1, plot.Height + 3));
                    if (clip != snap.OpenClip && end <= newest)
                        dc.DrawRectangle(p.ClipEdge, null, new Rect(x1 - 1, plot.Y - 3, 1, plot.Height + 3));
                }

                double room = end > newest ? double.MaxValue : X(end) - Math.Max(x0, labelEnd);
                labelEnd = DrawClipLabel(dc, p, clip, Math.Max(x0, plot.X), labelEnd, room, plot,
                    live: IsRunning && clip == snap.OpenClip && end > newest, dpi);
            }
            start = end;
        }

        // 2. Bars
        int previousClip = Column(Math.Max(oldest - 1, 0)).Clip;
        for (long c = oldest; c <= newest; c++)
        {
            var (db, clip) = Column(c);
            bool loud = db >= threshold;
            double a = Math.Max(0.5, Amplitude(db, half - 2));
            double x = X(c);

            Brush upper, lower;
            if (clip > 0) (upper, lower) = loud ? (p.BarClip, p.BarClipMirror) : (p.BarClipQuiet, p.BarClipQuiet);
            else (upper, lower) = loud ? (p.BarLoose, p.BarLooseMirror) : (p.BarQuiet, p.BarQuiet);

            bool cut = clip > 0 && previousClip > 0 && clip != previousClip;
            bool beforeCut = clip > 0 && c < newest && Column(c + 1).Clip is var next && next > 0 && next != clip;
            if (!cut && !beforeCut)
            {
                dc.DrawRectangle(upper, null, new Rect(x, center - a, barWidth, a));
                dc.DrawRectangle(lower, null, new Rect(x, center, barWidth, a));
            }
            previousClip = clip;
        }

        // 3. Cut markers where one clip runs straight into the next
        for (long c = oldest + 1; c <= newest; c++)
        {
            int clip = Column(c).Clip, before = Column(c - 1).Clip;
            if (clip == 0 || before == 0 || clip == before) continue;
            double x = Snap(X(c), dpi);
            dc.DrawLine(p.CutPen, new Point(x, plot.Y), new Point(x, plot.Bottom));
            dc.DrawGeometry(p.Threshold, null, Triangle(x, plot.Y - 3, 5));
            dc.DrawGeometry(p.Threshold, null, Triangle(x, plot.Bottom + 2, -5));
        }

        // 4. Write head
        if (IsRunning) dc.DrawRectangle(p.Head, null, new Rect(right - 1, plot.Y, 1, plot.Height));
    }

    private static Geometry Triangle(double x, double y, double size)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(x - Math.Abs(size) * 0.8, y), true, true);
            ctx.LineTo(new Point(x + Math.Abs(size) * 0.8, y), false, false);
            ctx.LineTo(new Point(x, y + size), false, false);
        }
        g.Freeze();
        return g;
    }

    /// <summary>Draws "clip N" (or just N when cramped) above its region; returns where the label ends.</summary>
    private double DrawClipLabel(DrawingContext dc, Palette p, int clip, double x, double previousEnd,
        double room, Rect plot, bool live, double dpi)
    {
        x = Math.Max(x, previousEnd);
        double dot = live ? 11 : 0;
        var text = Text($"clip {clip}", 12, live ? p.Primary : p.Accent, dpi, FontWeights.SemiBold);
        double w = text.Width + 12 + dot;
        if (w > room)
        {
            text = Text(clip.ToString(CultureInfo.InvariantCulture), 11, p.Accent, dpi, FontWeights.SemiBold);
            w = text.Width + 6;
            if (w > room) return previousEnd;
        }
        // A clip that has only just begun still gets a full label, hanging back from "now"
        x = Math.Min(x, plot.Right - w);
        if (x < previousEnd) return previousEnd;

        dc.DrawRoundedRectangle(p.ChipFill, null, new Rect(x, 4, w, 17), 3, 3);
        if (live) dc.DrawEllipse(p.Record, null, new Point(x + 9, 12.5), 3, 3);
        dc.DrawText(text, new Point(x + (w - dot - text.Width) / 2 + dot, 12.5 - text.Height / 2));
        return x + w + 4;
    }

    /// <summary>Faint made-up clips behind the empty-state text, hinting at what will appear.</summary>
    private static void DrawGhost(DrawingContext dc, Palette p, Rect plot, double center, double half)
    {
        const double pitch = 4;
        int columns = (int)(plot.Width / pitch);
        for (int i = 0; i < columns; i++)
        {
            double t = (double)i / columns;
            double envelope = Burst(t, 0.04, 0.27) + Burst(t, 0.33, 0.66) + Burst(t, 0.72, 0.96);
            double texture = 0.55 + 0.25 * Math.Sin(i * 0.9) + 0.2 * Math.Sin(i * 0.37 + 1);
            double a = Math.Max(0.5, envelope * texture * half * 0.7);
            dc.DrawRectangle(p.Ghost, null, new Rect(plot.X + i * pitch, center - a, 2, a * 2));
        }

        static double Burst(double t, double from, double to) =>
            t < from || t > to ? 0 : Math.Pow(Math.Sin((t - from) / (to - from) * Math.PI), 0.35);
    }

    private void DrawEmptyText(DrawingContext dc, Palette p, Rect plot, double center, double dpi)
    {
        var title = Text(IsRunning ? "Listening for sound" : "Press record to see clips being cut",
            15, p.Primary, dpi, FontWeights.SemiBold);
        var hint = Text("Drag the line to set what counts as silence", 11, p.Secondary, dpi);
        double w = Math.Max(title.Width, hint.Width) + 36, h = title.Height + hint.Height + 12;
        var box = new Rect(plot.X + (plot.Width - w) / 2, center - h / 2, w, h);
        dc.DrawRoundedRectangle(p.TextBacking, p.EdgePen, box, 6, 6);
        dc.DrawText(title, new Point(box.X + (w - title.Width) / 2, box.Y + 6));
        dc.DrawText(hint, new Point(box.X + (w - hint.Width) / 2, box.Y + 6 + title.Height));
    }

    private void DrawThreshold(DrawingContext dc, Palette p, Rect plot, double center, double half, double dpi)
    {
        bool active = _hovering || _dragSide != 0 || IsKeyboardFocused;
        double a = Amplitude(ThresholdDb, half);
        double up = Snap(center - a, dpi) + 0.5 / dpi, down = Snap(center + a, dpi) - 0.5 / dpi;

        dc.DrawLine(p.HaloPen, new Point(plot.X, up), new Point(plot.Right, up));
        dc.DrawLine(active ? p.ThresholdActivePen : p.ThresholdPen, new Point(plot.X, up), new Point(plot.Right, up));
        dc.DrawLine(p.MirrorPen, new Point(plot.X, down), new Point(plot.Right, down));

        // Readout tag, pointing at the line
        var value = Text(ThresholdDb.ToString("0.#", CultureInfo.InvariantCulture) + " dB", 11.5,
            p.OnAccent, dpi, FontWeights.SemiBold);
        double y = Math.Clamp(up, 10, ActualHeight - 10);
        double left = plot.Right + 2, tagRight = ActualWidth - 5;
        var tag = new StreamGeometry();
        using (var ctx = tag.Open())
        {
            ctx.BeginFigure(new Point(left, y), true, true);
            ctx.LineTo(new Point(left + 6, y - 9), true, false);
            ctx.LineTo(new Point(tagRight, y - 9), true, false);
            ctx.LineTo(new Point(tagRight, y + 9), true, false);
            ctx.LineTo(new Point(left + 6, y + 9), true, false);
        }
        tag.Freeze();
        dc.DrawGeometry(active ? p.AccentHover : p.Threshold, null, tag);
        dc.DrawText(value, new Point(left + 5 + (tagRight - left - 5 - value.Width) / 2, y - value.Height / 2));
    }

    private FormattedText Text(string text, double size, Brush brush, double dpi, FontWeight? weight = null) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(_palette!.Font, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, dpi);

    /// <summary>Brushes and pens derived once from the theme's resources.</summary>
    private sealed class Palette
    {
        public readonly FontFamily Font;
        public readonly Brush Inset, Primary, Secondary, Tertiary, Accent, AccentHover, OnAccent, Threshold, Record,
            Grid, CenterLine, ClipWash, ClipEdge, ChipFill, Head, Ghost, TextBacking,
            BarClip, BarClipMirror, BarClipQuiet, BarLoose, BarLooseMirror, BarQuiet;
        public readonly Pen EdgePen, FocusPen, CutPen, HaloPen, ThresholdPen, ThresholdActivePen, MirrorPen;

        public Palette(FrameworkElement owner)
        {
            Color Look(string key, uint fallback) =>
                owner.TryFindResource(key) is SolidColorBrush b
                    ? b.Color
                    : Color.FromRgb((byte)(fallback >> 16), (byte)(fallback >> 8), (byte)fallback);

            var inset = Look("InsetBrush", 0x0A0E13);
            var edge = Look("InsetEdgeBrush", 0x1E2A37);
            var accent = Look("AccentBrush", 0x7CC8FF);
            var accentHover = Look("AccentHoverBrush", 0x9AD6FF);
            var secondary = Look("SecondaryTextBrush", 0x93A6BA);
            var tertiary = Look("TertiaryTextBrush", 0x8195AA);
            var threshold = Look("ThresholdBrush", 0xD6EEFF);

            Font = owner.TryFindResource("DisplayFont") as FontFamily ?? new FontFamily("Bahnschrift, Segoe UI");

            Inset = Solid(inset);
            Primary = Solid(Look("PrimaryTextBrush", 0xE8F1FA));
            Secondary = Solid(secondary);
            Tertiary = Solid(tertiary);
            Accent = Solid(accent);
            AccentHover = Solid(accentHover);
            OnAccent = Solid(Look("OnAccentBrush", 0x06213A));
            Threshold = Solid(threshold);
            Record = Solid(Look("RedBrush", 0xFF5C6C));

            Grid = Solid(edge, 0x70);
            CenterLine = Solid(edge);
            ClipWash = Solid(accent, 0x17);
            ClipEdge = Solid(accent, 0x66);
            ChipFill = Solid(accent, 0x1F);
            Head = Solid(threshold, 0x80);
            Ghost = Solid(accent, 0x38);
            TextBacking = Solid(inset, 0xE6);

            // Ice at the tips, deeper blue at the axis; the lower half is a dimmer reflection
            var deep = Color.FromRgb((byte)(accent.R * 0.62), (byte)(accent.G * 0.80), (byte)(accent.B * 0.94));
            // Each half-bar is its own rectangle, so map the gradient from its tip to the axis
            BarClip = Frozen(new LinearGradientBrush(accentHover, deep, 90));
            BarClipMirror = Frozen(new LinearGradientBrush(deep, accent, 90) { Opacity = 0.65 });
            BarClipQuiet = Solid(accent, 0x55);
            BarLoose = Solid(secondary, 0xB0);
            BarLooseMirror = Solid(secondary, 0x70);
            BarQuiet = Solid(tertiary, 0x50);

            EdgePen = MakePen(Solid(edge), 1);
            FocusPen = MakePen(Accent, 2);
            CutPen = MakePen(Solid(threshold, 0xC0), 1, new DashStyle(new double[] { 2, 3 }, 0));
            HaloPen = MakePen(Solid(inset, 0xB0), 3);
            var dash = new DashStyle(new double[] { 5, 4 }, 0);
            ThresholdPen = MakePen(Solid(threshold, 0xC8), 1, dash);
            ThresholdActivePen = MakePen(Threshold, 1.5);
            MirrorPen = MakePen(Solid(threshold, 0x48), 1, dash);
        }

        private static Brush Solid(Color c, byte alpha = 0xFF) =>
            Frozen(new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)));

        private static T Frozen<T>(T freezable) where T : Freezable
        {
            freezable.Freeze();
            return freezable;
        }

        private static Pen MakePen(Brush brush, double thickness, DashStyle? dash = null)
        {
            var pen = new Pen(brush, thickness);
            if (dash != null) pen.DashStyle = dash;
            return Frozen(pen);
        }
    }
}
