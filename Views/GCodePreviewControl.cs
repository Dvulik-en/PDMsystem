using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using BKMsystem.Services;

namespace BKMsystem.Views;

public class GCodePreviewControl : Control
{
    public static readonly StyledProperty<string?> FilePathProperty =
        AvaloniaProperty.Register<GCodePreviewControl, string?>(nameof(FilePath));
    public string? FilePath { get => GetValue(FilePathProperty); set => SetValue(FilePathProperty, value); }

    public static readonly StyledProperty<double> SpeedProperty =
        AvaloniaProperty.Register<GCodePreviewControl, double>(nameof(Speed), 3000);
    public double Speed { get => GetValue(SpeedProperty); set => SetValue(SpeedProperty, value); }

    private static readonly SolidColorBrush BgBrush = new(Color.Parse("#101014"));
    private static readonly SolidColorBrush SheetFillBrush = new(Color.Parse("#18181E"));
    private static readonly Pen SheetBorderPen = new(new SolidColorBrush(Color.Parse("#3A3A48")), 1.2);
    private static readonly Pen CutPen = new(new SolidColorBrush(Color.Parse("#C8C8C8")), 1.3);
    private static readonly Pen RapidPen = new(new SolidColorBrush(Color.Parse("#4A4A4A")), 0.6)
        { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) };
    private static readonly Pen DonePen = new(new SolidColorBrush(Color.Parse("#66BB6A")), 1.8);
    private static readonly Pen DoneRapidPen = new(new SolidColorBrush(Color.Parse("#5A7A5A")), 0.7)
        { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) };
    private static readonly Pen ScribePen = new(new SolidColorBrush(Color.Parse("#4FC3F7")), 1.1);
    private static readonly Pen DoneScribePen = new(new SolidColorBrush(Color.Parse("#81D4FA")), 1.4);
    private static readonly SolidColorBrush HeadFillBrush = new(Color.Parse("#FF6A00"));
    private static readonly Pen HeadRingPen = new(HeadFillBrush, 1.0);

    private MpgPathResult? _parsed;
    private double _totalLen;   // рез + холостые (для непрерывного движения кружка)
    private double _elapsed;
    private DateTime _lastTick;
    private readonly DispatcherTimer _timer;

    // Пользовательский зум/панорама
    private double _userZoom = 1.0;
    private Point _pan;
    private bool _dragging;
    private Point _dragStart;

    public GCodePreviewControl()
    {
        Focusable = true;
        ClipToBounds = true;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _timer.Tick += (_, _) =>
        {
            if (_totalLen <= 0 || !IsVisible) return;
            var now = DateTime.Now;
            _elapsed += Speed * (now - _lastTick).TotalSeconds;
            _lastTick = now;
            if (_elapsed > _totalLen) _elapsed = 0;
            InvalidateVisual();
        };

        PointerWheelChanged += (_, e) =>
        {
            var rect = new Rect(Bounds.Size);
            if (_parsed == null || !TryComputeTransform(rect, out double minX, out double minY, out double bw, out double bh, out double baseScale, out double scale, out double offX, out double offY))
                return;

            var cursor = e.GetPosition(this);
            // Мировая координата под курсором до зума
            double wx = (cursor.X - offX) / scale;
            double wy = (offY - cursor.Y) / scale;

            double f = e.Delta.Y > 0 ? 1.2 : 1.0 / 1.2;
            _userZoom = Math.Clamp(_userZoom * f, 0.3, 12.0);

            double newScale = baseScale * _userZoom;
            double baseOffX = (rect.Width - bw * newScale) / 2.0 - minX * newScale;
            double baseOffY = (rect.Height + bh * newScale) / 2.0 + minY * newScale;
            // Поддерживаем ту же мировую точку под курсором
            _pan = new Point(
                cursor.X - wx * newScale - baseOffX,
                cursor.Y + wy * newScale - baseOffY);

            InvalidateVisual();
            e.Handled = true;
        };
        PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(this).Properties;
            if (props.IsRightButtonPressed || e.ClickCount == 2)
            {
                _userZoom = 1.0;
                _pan = default;
                _dragging = false;
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (props.IsLeftButtonPressed)
            {
                _dragStart = e.GetPosition(this);
                _dragging = true;
            }
        };
        PointerReleased += (_, _) => _dragging = false;
        PointerMoved += (_, e) =>
        {
            if (!_dragging) return;
            var p = e.GetPosition(this);
            _pan = new Point(_pan.X + (p.X - _dragStart.X), _pan.Y + (p.Y - _dragStart.Y));
            _dragStart = p;
            InvalidateVisual();
        };
    }

    static GCodePreviewControl()
    {
        AffectsRender<GCodePreviewControl>(FilePathProperty, BoundsProperty);
        FilePathProperty.Changed.AddClassHandler<GCodePreviewControl>((o, _) => o.Reload());
        IsVisibleProperty.Changed.AddClassHandler<GCodePreviewControl>((o, _) => o.UpdateTimerState());
    }

    private bool _isAttached;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateTimerState()
    {
        bool shouldRun = _isAttached && IsVisible && _totalLen > 0;
        if (shouldRun && !_timer.IsEnabled)
        {
            _lastTick = DateTime.Now;
            _timer.Start();
        }
        else if (!shouldRun && _timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    private void Reload()
    {
        _parsed = null; _totalLen = 0; _elapsed = 0; _userZoom = 1; _pan = default;
        if (!string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath))
        {
            try { _parsed = AjanMpgParser.Parse(FilePath); } catch { }
        }
        if (_parsed != null)
        {
            foreach (var s in _parsed.Segments)
            {
                // Холостые ускоряем в таймлайне (короче по времени), но кружок всё равно едет по ним
                _totalLen += s.IsCut ? s.Length : s.Length / 4.0;
            }
        }
        _lastTick = DateTime.Now;
        UpdateTimerState();
        InvalidateVisual();
    }

    private bool TryComputeTransform(
        Rect rect,
        out double minX, out double minY, out double bw, out double bh,
        out double baseScale, out double scale, out double offX, out double offY)
    {
        minX = minY = bw = bh = baseScale = scale = offX = offY = 0;
        if (_parsed == null || _parsed.Segments.Count == 0) return false;

        // Viewport = bounding box всей траектории (подходы часто вне габарита листа)
        minX = _parsed.MinX;
        minY = _parsed.MinY;
        double maxX = _parsed.MaxX;
        double maxY = _parsed.MaxY;
        if (maxX <= minX || maxY <= minY)
        {
            if (_parsed.SheetW > 0 && _parsed.SheetH > 0)
            { minX = 0; minY = 0; maxX = _parsed.SheetW; maxY = _parsed.SheetH; }
            else return false;
        }

        bw = Math.Max(maxX - minX, 1);
        bh = Math.Max(maxY - minY, 1);
        const double m = 20;
        baseScale = Math.Min(Math.Max(1, rect.Width - m * 2) / bw, Math.Max(1, rect.Height - m * 2) / bh);
        scale = baseScale * _userZoom;
        offX = (rect.Width - bw * scale) / 2.0 - minX * scale + _pan.X;
        offY = (rect.Height + bh * scale) / 2.0 + minY * scale + _pan.Y;
        return true;
    }

    public override void Render(DrawingContext ctx)
    {
        var rect = new Rect(Bounds.Size);
        if (rect.Width < 10 || rect.Height < 10) return;

        using (ctx.PushClip(rect))
        {
            ctx.FillRectangle(BgBrush, rect);
            if (!TryComputeTransform(rect, out _, out _, out _, out _, out _, out double scale, out double offX, out double offY))
                return;

            // ось Y станка вверх → инвертируем
            Point Tr(Point p) => new(p.X * scale + offX, offY - p.Y * scale);

            // Контур листа (справочно)
            if (_parsed!.SheetW > 0 && _parsed.SheetH > 0)
            {
                var p1 = Tr(new Point(0, 0));
                var p2 = Tr(new Point(_parsed.SheetW, _parsed.SheetH));
                var lr = new Rect(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y),
                                  Math.Abs(p2.X - p1.X), Math.Abs(p2.Y - p1.Y));
                ctx.DrawRectangle(SheetFillBrush, SheetBorderPen, lr);
            }

            double acc = 0;
            Point? head = null;
            foreach (var s in _parsed.Segments)
            {
                var todoPen = !s.IsCut ? RapidPen : (s.IsScribe ? ScribePen : CutPen);
                var donePen = !s.IsCut ? DoneRapidPen : (s.IsScribe ? DoneScribePen : DonePen);

                double weight = s.IsCut ? s.Length : s.Length / 4.0;
                if (weight < 1e-9) { Draw(ctx, s, todoPen, Tr); continue; }

                if (acc + weight <= _elapsed)
                {
                    Draw(ctx, s, donePen, Tr);
                    acc += weight;
                    head = Tr(s.To);
                    continue;
                }
                if (acc >= _elapsed)
                {
                    Draw(ctx, s, todoPen, Tr);
                    continue;
                }

                double t = (_elapsed - acc) / weight;
                head = Tr(AjanMpgParser.Interpolate(s, t));
                DrawPart(ctx, s, 0, t, donePen, Tr);
                DrawPart(ctx, s, t, 1, todoPen, Tr);
                acc += weight;
            }

            if (head.HasValue)
            {
                ctx.DrawEllipse(HeadFillBrush, null, head.Value, 5, 5);
                ctx.DrawEllipse(null, HeadRingPen, head.Value, 9, 9);
            }
        }
    }

    private static void Draw(DrawingContext ctx, MpgSegment s, Pen pen, Func<Point, Point> tr)
    {
        if (!s.IsArc) { ctx.DrawLine(pen, tr(s.From), tr(s.To)); return; }
        const int n = 24;
        var prev = tr(AjanMpgParser.Interpolate(s, 0));
        for (int i = 1; i <= n; i++)
        {
            var cur = tr(AjanMpgParser.Interpolate(s, i / (double)n));
            ctx.DrawLine(pen, prev, cur);
            prev = cur;
        }
    }
    private static void DrawPart(DrawingContext ctx, MpgSegment s, double a, double b, Pen pen, Func<Point, Point> tr)
    {
        const int n = 14;
        var prev = tr(AjanMpgParser.Interpolate(s, a));
        for (int i = 1; i <= n; i++)
        {
            double t = a + (b - a) * i / n;
            var cur = tr(AjanMpgParser.Interpolate(s, t));
            ctx.DrawLine(pen, prev, cur);
            prev = cur;
        }
    }
}
