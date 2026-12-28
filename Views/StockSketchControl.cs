using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BKMsystem.Models;

namespace BKMsystem.Views;

public enum SketchLineMode
{
    Straight90 = 0,
    Straight45 = 1,
    FreeAngle = 2,
    ArcCurve = 3
}

/// <summary>Базовые инструменты рисования в стиле КОМПАС-3D.</summary>
public enum SketchTool
{
    Line = 0,
    Arc = 1,
    Rectangle = 2,
    Circle = 3,
    Ellipse = 4,
    Select = 5
}

/// <summary>
/// CAD-холст рисования деловых остатков по логике КОМПАС-3D:
/// - Линия: клик точки → ведём мышкой ИЛИ вводим с клавиатуры длину и угол (Tab переключает длина/угол, Enter строит).
/// - Дуга: строится ТОЛЬКО между двумя прямыми линиями под 90° (скругление угла) или между двумя параллельными линиями.
/// - Круг: клик центра (сразу рисуется перекрестие!) → тянем диаметр мышкой ИЛИ вводим диаметр с клавиатуры + Enter.
/// - Эллипс: клик центра → задаём вертикальную ось (мышкой или число + Enter) → задаём горизонтальную ось.
/// - Прямоугольник: клик первого угла → клик второго угла.
/// - Правка: перетаскивание вершин, клик по бейджу размера, ПКМ по стороне.
/// </summary>
public class StockSketchControl : Grid
{
    private readonly List<Point> _points = new(); // мм (экранная ось Y вниз)
    private readonly List<RemnantEdgeDto> _edges = new();
    private readonly Stack<string> _undoStack = new();
    private readonly Stack<string> _redoStack = new();

    private double _scale = 0.22;
    private Vector _panOffset = new(160, 140);
    private bool _viewInitialized;

    private readonly SketchSurface _surface;
    private readonly Canvas _overlayCanvas;
    private readonly Border _inlineEditBoxHost;
    private readonly TextBox _inlineLengthBox;
    private int? _editingEdgeIndex;
    private readonly Dictionary<int, Rect> _edgeBadgeRects = new();

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);

    private SketchTool _activeTool = SketchTool.Line;
    public SketchTool ActiveTool
    {
        get => _activeTool;
        set
        {
            if (_activeTool == value) return;
            _activeTool = value;
            ResetActiveOperation();
            EmitToolHint(DefaultHintForTool(value));
            _surface.InvalidateVisual();
        }
    }

    public SketchLineMode LineMode { get; set; } = SketchLineMode.FreeAngle;

    private double _thicknessMm = 4.0;
    public double ThicknessMm
    {
        get => _thicknessMm;
        set { _thicknessMm = Math.Max(0.1, value); RaiseMetricsChanged(); }
    }

    public event Action? GeometryChanged;
    public event Action<string>? ToolHintChanged;

    public bool IsClosedContour => IsContourClosedInternal();
    public bool HasSelfIntersection => _intersectingEdgeIndices.Count > 0;
    public int PointsCount => _points.Count;
    public int EdgesCount => _edges.Count;

    // --- Состояние инструментов ---
    private Point _currentMouseScreen;
    private Point _currentMouseMm;

    // Линия
    private int? _lineFromIndex;
    private Point _lineCandidateMm;
    private int? _hoverSnapNodeIndex;
    private string _lengthBuffer = "";
    private string _angleBuffer = "";
    private bool _typingAngle;

    // Дуга между двумя линиями (90° или параллельными)
    private int? _arcFirstEdgeIndex;
    private int? _arcHoverEdgeIndex;

    // Прямоугольник / Круг
    private Point? _shapeCenterOrStartMm;

    // Эллипс (3 шага: 0 = не начат, 1 = задаём вертикальную ось, 2 = задаём горизонтальную ось)
    private int _ellipseStep;
    private Point _ellipseCenterMm;
    private double _ellipseRyMm;

    // Правка / перетаскивание углов
    private int? _hoverNodeIndex;
    private int? _hoverEdgeIndex;
    private int? _draggingNodeIndex;
    private bool _draggingNodePushedUndo;

    // По умолчанию прямоугольники сохраняют углы 90° (можно переключить на свободные углы через ПКМ по стороне)
    private bool _lockRectangles90 = true;

    // Панорамирование
    private bool _isPanning;
    private Point _panStartScreen;
    private Vector _panStartOffset;

    // Пересечения
    private readonly HashSet<int> _intersectingEdgeIndices = new();

    private int? _contextMenuEdgeIndex;

    public StockSketchControl()
    {
        Focusable = true;
        ClipToBounds = true;
        Background = new SolidColorBrush(Color.Parse("#11161C"));

        _surface = new SketchSurface(this)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _inlineLengthBox = new TextBox
        {
            Width = 96,
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(6, 3),
            Background = new SolidColorBrush(Color.Parse("#0D2538")),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.Parse("#00E5FF")),
            BorderThickness = new Thickness(2),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        _inlineLengthBox.KeyDown += OnInlineLengthBoxKeyDown;
        _inlineLengthBox.LostFocus += (_, __) => CommitOrCloseInlineEdit(commit: true);

        _inlineEditBoxHost = new Border { IsVisible = false, Child = _inlineLengthBox };
        _overlayCanvas = new Canvas { IsHitTestVisible = true };
        _overlayCanvas.Children.Add(_inlineEditBoxHost);

        Children.Add(_surface);
        Children.Add(_overlayCanvas);

        PointerPressed += OnSketchPointerPressed;
        PointerMoved += OnSketchPointerMoved;
        PointerReleased += OnSketchPointerReleased;
        PointerWheelChanged += OnSketchPointerWheelChanged;
        KeyDown += OnSketchKeyDown;
        SizeChanged += (_, __) =>
        {
            if (!_viewInitialized && Bounds.Width > 50 && Bounds.Height > 50)
            {
                _viewInitialized = true;
                FitToView();
            }
            _surface.InvalidateVisual();
        };
    }

    private void ResetActiveOperation()
    {
        _lineFromIndex = null;
        _arcFirstEdgeIndex = null;
        _shapeCenterOrStartMm = null;
        _ellipseStep = 0;
        _ellipseRyMm = 0;
        _lengthBuffer = "";
        _angleBuffer = "";
        _typingAngle = false;
        _hoverSnapNodeIndex = null;
    }

    private static string DefaultHintForTool(SketchTool tool) => tool switch
    {
        SketchTool.Line => "Линия: кликните точку → тяните или введите длину (Tab — угол, Enter — построить)",
        SketchTool.Arc => "Дуга: выберите первую линию (дуга строится между линиями под 90° или параллельными)",
        SketchTool.Rectangle => "Прямоугольник: кликните первый угол, затем противоположный угол",
        SketchTool.Circle => "Круг: кликните центр → тяните диаметр или введите диаметр с клавиатуры + Enter",
        SketchTool.Ellipse => "Эллипс: шаг 1 — кликните центр, шаг 2 — вертикальная ось, шаг 3 — горизонтальная ось",
        SketchTool.Select => "Правка: перетаскивайте углы, кликайте по размеру или ПКМ по линии",
        _ => ""
    };

    private void EmitToolHint(string msg) => ToolHintChanged?.Invoke(msg);

    // =====================================================================
    //  ПУБЛИЧНОЕ API
    // =====================================================================

    public void FlipArcDirection()
    {
        _surface.InvalidateVisual();
    }

    public void ClearCanvas()
    {
        PushUndo();
        _points.Clear();
        _edges.Clear();
        ResetActiveOperation();
        CloseInlineEdit();
        _panOffset = new Vector(Math.Max(120, Bounds.Width * 0.2), Math.Max(120, Bounds.Height * 0.2));
        _scale = 0.22;
        RaiseMetricsChanged();
        EmitToolHint(DefaultHintForTool(_activeTool));
        _surface.InvalidateVisual();
    }

    public void Undo()
    {
        CloseInlineEdit();
        if (_lineFromIndex.HasValue || _shapeCenterOrStartMm.HasValue || _ellipseStep > 0 || _arcFirstEdgeIndex.HasValue)
        {
            ResetActiveOperation();
            _surface.InvalidateVisual();
            return;
        }
        if (_undoStack.Count == 0) return;
        _redoStack.Push(Services.StockRepository.SerializeGeometry(ExportGeometry()));
        var payload = Services.StockRepository.DeserializeGeometry(_undoStack.Pop());
        LoadGeometry(payload, pushUndo: false, fitView: false);
    }

    public void Redo()
    {
        CloseInlineEdit();
        if (_redoStack.Count == 0) return;
        _undoStack.Push(Services.StockRepository.SerializeGeometry(ExportGeometry()));
        var payload = Services.StockRepository.DeserializeGeometry(_redoStack.Pop());
        LoadGeometry(payload, pushUndo: false, fitView: false);
    }

    public void AutoCloseContour()
    {
        var openEnds = GetOpenEndpointIndices();
        if (openEnds.Count == 2 && _points.Count >= 3 && !EdgeExists(openEnds[0], openEnds[1]))
        {
            PushUndo();
            _edges.Add(new RemnantEdgeDto { FromIndex = openEnds[1], ToIndex = openEnds[0], Bulge = 0 });
            ResetActiveOperation();
            RaiseMetricsChanged();
            _surface.InvalidateVisual();
        }
    }

    public void LoadRectangleTemplate(double widthMm, double heightMm)
    {
        widthMm = Math.Max(50, widthMm);
        heightMm = Math.Max(50, heightMm);
        PushUndo();
        LoadGeometry(new RemnantGeometryPayload
        {
            Points = new()
            {
                new() { X = 0, Y = 0 },
                new() { X = widthMm, Y = 0 },
                new() { X = widthMm, Y = heightMm },
                new() { X = 0, Y = heightMm }
            },
            Edges = new()
            {
                new() { FromIndex = 0, ToIndex = 1 },
                new() { FromIndex = 1, ToIndex = 2 },
                new() { FromIndex = 2, ToIndex = 3 },
                new() { FromIndex = 3, ToIndex = 0 }
            }
        }, pushUndo: false, fitView: true);
    }

    public void LoadLShapeTemplate(double totalWidthMm = 2000, double totalHeightMm = 1500, double stepWidthMm = 900, double stepHeightMm = 700)
    {
        PushUndo();
        LoadGeometry(new RemnantGeometryPayload
        {
            Points = new()
            {
                new() { X = 0, Y = 0 },
                new() { X = stepWidthMm, Y = 0 },
                new() { X = stepWidthMm, Y = totalHeightMm - stepHeightMm },
                new() { X = totalWidthMm, Y = totalHeightMm - stepHeightMm },
                new() { X = totalWidthMm, Y = totalHeightMm },
                new() { X = 0, Y = totalHeightMm }
            },
            Edges = new()
            {
                new() { FromIndex = 0, ToIndex = 1 },
                new() { FromIndex = 1, ToIndex = 2 },
                new() { FromIndex = 2, ToIndex = 3 },
                new() { FromIndex = 3, ToIndex = 4 },
                new() { FromIndex = 4, ToIndex = 5 },
                new() { FromIndex = 5, ToIndex = 0 }
            }
        }, pushUndo: false, fitView: true);
    }

    public void LoadUShapeTemplate(double totalWidthMm = 2000, double totalHeightMm = 1200, double notchWidthMm = 800, double notchDepthMm = 600)
    {
        PushUndo();
        double side = Math.Max(100, (totalWidthMm - notchWidthMm) * 0.5);
        LoadGeometry(new RemnantGeometryPayload
        {
            Points = new()
            {
                new() { X = 0, Y = 0 },
                new() { X = side, Y = 0 },
                new() { X = side, Y = notchDepthMm },
                new() { X = side + notchWidthMm, Y = notchDepthMm },
                new() { X = side + notchWidthMm, Y = 0 },
                new() { X = totalWidthMm, Y = 0 },
                new() { X = totalWidthMm, Y = totalHeightMm },
                new() { X = 0, Y = totalHeightMm }
            },
            Edges = new()
            {
                new() { FromIndex = 0, ToIndex = 1 },
                new() { FromIndex = 1, ToIndex = 2 },
                new() { FromIndex = 2, ToIndex = 3 },
                new() { FromIndex = 3, ToIndex = 4 },
                new() { FromIndex = 4, ToIndex = 5 },
                new() { FromIndex = 5, ToIndex = 6 },
                new() { FromIndex = 6, ToIndex = 7 },
                new() { FromIndex = 7, ToIndex = 0 }
            }
        }, pushUndo: false, fitView: true);
    }

    public void LoadTShapeTemplate(double topWidthMm = 2000, double topHeightMm = 500, double stemWidthMm = 700, double stemHeightMm = 900)
    {
        PushUndo();
        double offset = Math.Max(50, (topWidthMm - stemWidthMm) * 0.5);
        LoadGeometry(new RemnantGeometryPayload
        {
            Points = new()
            {
                new() { X = 0, Y = 0 },
                new() { X = topWidthMm, Y = 0 },
                new() { X = topWidthMm, Y = topHeightMm },
                new() { X = offset + stemWidthMm, Y = topHeightMm },
                new() { X = offset + stemWidthMm, Y = topHeightMm + stemHeightMm },
                new() { X = offset, Y = topHeightMm + stemHeightMm },
                new() { X = offset, Y = topHeightMm },
                new() { X = 0, Y = topHeightMm }
            },
            Edges = new()
            {
                new() { FromIndex = 0, ToIndex = 1 },
                new() { FromIndex = 1, ToIndex = 2 },
                new() { FromIndex = 2, ToIndex = 3 },
                new() { FromIndex = 3, ToIndex = 4 },
                new() { FromIndex = 4, ToIndex = 5 },
                new() { FromIndex = 5, ToIndex = 6 },
                new() { FromIndex = 6, ToIndex = 7 },
                new() { FromIndex = 7, ToIndex = 0 }
            }
        }, pushUndo: false, fitView: true);
    }

    public void LoadChamferedTemplate(double widthMm = 1800, double heightMm = 1200, double chamferMm = 500)
    {
        PushUndo();
        LoadGeometry(new RemnantGeometryPayload
        {
            Points = new()
            {
                new() { X = 0, Y = 0 },
                new() { X = widthMm - chamferMm, Y = 0 },
                new() { X = widthMm, Y = chamferMm },
                new() { X = widthMm, Y = heightMm },
                new() { X = 0, Y = heightMm }
            },
            Edges = new()
            {
                new() { FromIndex = 0, ToIndex = 1 },
                new() { FromIndex = 1, ToIndex = 2 },
                new() { FromIndex = 2, ToIndex = 3 },
                new() { FromIndex = 3, ToIndex = 4 },
                new() { FromIndex = 4, ToIndex = 0 }
            }
        }, pushUndo: false, fitView: true);
    }

    public void AddRectangle(Point p1Mm, Point p2Mm)
    {
        double minX = Math.Round(Math.Min(p1Mm.X, p2Mm.X), 1);
        double maxX = Math.Round(Math.Max(p1Mm.X, p2Mm.X), 1);
        double minY = Math.Round(Math.Min(p1Mm.Y, p2Mm.Y), 1);
        double maxY = Math.Round(Math.Max(p1Mm.Y, p2Mm.Y), 1);
        if (maxX - minX < 10 || maxY - minY < 10) return;

        PushUndo();
        int b = _points.Count;
        _points.Add(new Point(minX, minY));
        _points.Add(new Point(maxX, minY));
        _points.Add(new Point(maxX, maxY));
        _points.Add(new Point(minX, maxY));
        _edges.Add(new RemnantEdgeDto { FromIndex = b + 0, ToIndex = b + 1 });
        _edges.Add(new RemnantEdgeDto { FromIndex = b + 1, ToIndex = b + 2 });
        _edges.Add(new RemnantEdgeDto { FromIndex = b + 2, ToIndex = b + 3 });
        _edges.Add(new RemnantEdgeDto { FromIndex = b + 3, ToIndex = b + 0 });

        RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    public void AddCircle(Point centerMm, double diameterMm)
    {
        double r = Math.Round(Math.Max(5, diameterMm * 0.5), 1);
        PushUndo();
        int b = _points.Count;
        _points.Add(new Point(Math.Round(centerMm.X - r, 1), Math.Round(centerMm.Y, 1)));
        _points.Add(new Point(Math.Round(centerMm.X + r, 1), Math.Round(centerMm.Y, 1)));
        _edges.Add(new RemnantEdgeDto { FromIndex = b, ToIndex = b + 1, Bulge = 1.0 });
        _edges.Add(new RemnantEdgeDto { FromIndex = b + 1, ToIndex = b, Bulge = 1.0 });

        RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    public void AddEllipse(Point centerMm, double rxMm, double ryMm, int segments = 36)
    {
        rxMm = Math.Round(Math.Max(5, rxMm), 1);
        ryMm = Math.Round(Math.Max(5, ryMm), 1);
        PushUndo();
        int b = _points.Count;
        for (int i = 0; i < segments; i++)
        {
            double ang = (2.0 * Math.PI * i) / segments;
            _points.Add(new Point(
                Math.Round(centerMm.X + rxMm * Math.Cos(ang), 1),
                Math.Round(centerMm.Y + ryMm * Math.Sin(ang), 1)));
            _edges.Add(new RemnantEdgeDto { FromIndex = b + i, ToIndex = b + ((i + 1) % segments) });
        }

        RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    public void FitToView()
    {
        double viewW = Bounds.Width > 40 ? Bounds.Width : 760;
        double viewH = Bounds.Height > 40 ? Bounds.Height : 520;
        if (_points.Count == 0)
        {
            _scale = 0.22;
            _panOffset = new Vector(viewW * 0.25, viewH * 0.25);
            _surface.InvalidateVisual();
            return;
        }

        var (minX, minY, maxX, maxY) = ComputeTrueBoundsMm();
        double spanW = Math.Max(200, maxX - minX);
        double spanH = Math.Max(200, maxY - minY);
        double margin = 90;
        double sx = Math.Max(60, viewW - margin * 2) / spanW;
        double sy = Math.Max(60, viewH - margin * 2) / spanH;
        _scale = Math.Clamp(Math.Min(sx, sy), 0.03, 2.5);
        _panOffset = new Vector(viewW * 0.5 - (minX + maxX) * 0.5 * _scale, viewH * 0.5 - (minY + maxY) * 0.5 * _scale);
        _surface.InvalidateVisual();
    }

    public RemnantGeometryPayload ExportGeometry() => new()
    {
        Points = _points.Select(p => new RemnantPointDto { X = Math.Round(p.X, 1), Y = Math.Round(p.Y, 1) }).ToList(),
        Edges = _edges.Select(e => new RemnantEdgeDto { FromIndex = e.FromIndex, ToIndex = e.ToIndex, Bulge = e.Bulge }).ToList()
    };

    public void LoadGeometry(RemnantGeometryPayload payload, bool pushUndo = false, bool fitView = true)
    {
        if (pushUndo) PushUndo();
        CloseInlineEdit();
        ResetActiveOperation();
        _points.Clear();
        _edges.Clear();

        if (payload != null)
        {
            foreach (var pt in payload.Points)
                _points.Add(new Point(pt.X, pt.Y));
            foreach (var ed in payload.Edges)
            {
                if (ed.FromIndex >= 0 && ed.FromIndex < _points.Count &&
                    ed.ToIndex >= 0 && ed.ToIndex < _points.Count &&
                    ed.FromIndex != ed.ToIndex)
                {
                    _edges.Add(new RemnantEdgeDto { FromIndex = ed.FromIndex, ToIndex = ed.ToIndex, Bulge = ed.Bulge });
                }
            }
        }

        if (fitView) FitToView();
        RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    public (double WidthMm, double HeightMm, double AreaM2, double WeightKg, bool IsClosed) ComputeMetrics()
    {
        if (_points.Count < 2 || _edges.Count == 0)
            return (0, 0, 0, 0, false);

        var (minX, minY, maxX, maxY) = ComputeTrueBoundsMm();
        double w = Math.Round(maxX - minX, 1);
        double h = Math.Round(maxY - minY, 1);

        var loops = BuildClosedLoopsWithArcs();
        bool allClosed = IsContourClosedInternal();
        if (!allClosed || loops.Count == 0)
            return (w, h, 0, 0, false);

        var areas = loops.Select(PolygonAreaMm2).OrderByDescending(a => a).ToList();
        double netAreaMm2 = areas[0];
        for (int i = 1; i < areas.Count; i++)
            netAreaMm2 = Math.Max(0, netAreaMm2 - areas[i]);

        double areaM2 = netAreaMm2 / 1_000_000.0;
        double weightKg = areaM2 * _thicknessMm * 7.85;
        return (w, h, Math.Round(areaM2, 3), Math.Round(weightKg, 1), true);
    }

    private (double MinX, double MinY, double MaxX, double MaxY) ComputeTrueBoundsMm()
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

        void Include(Point p)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        foreach (var p in _points) Include(p);
        foreach (var e in _edges)
        {
            if (Math.Abs(e.Bulge) < 1e-5) continue;
            foreach (var mp in SampleArcIntermediatePoints(_points[e.FromIndex], _points[e.ToIndex], e.Bulge, 32))
                Include(mp);
        }

        if (double.IsInfinity(minX)) return (0, 0, 0, 0);
        return (minX, minY, maxX, maxY);
    }

    // =====================================================================
    //  ВВОД МЫШИ И КЛАВИАТУРЫ
    // =====================================================================

    private Point ScreenToMm(Point screen) =>
        new((screen.X - _panOffset.X) / _scale, (screen.Y - _panOffset.Y) / _scale);

    private Point MmToScreen(Point mm) =>
        new(mm.X * _scale + _panOffset.X, mm.Y * _scale + _panOffset.Y);

    private void OnSketchPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        CloseInlineEdit();
        var pos = e.GetPosition(_surface);
        var beforeMm = ScreenToMm(pos);
        double factor = e.Delta.Y > 0 ? 1.16 : (1.0 / 1.16);
        _scale = Math.Clamp(_scale * factor, 0.025, 4.0);
        _panOffset = new Vector(pos.X - beforeMm.X * _scale, pos.Y - beforeMm.Y * _scale);
        _surface.InvalidateVisual();
        e.Handled = true;
    }

    private void OnSketchPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(_surface).Properties;
        var pos = e.GetPosition(_surface);
        _currentMouseScreen = pos;
        _currentMouseMm = SnapToGridMm(ScreenToMm(pos), 10);

        if (_inlineEditBoxHost.IsVisible)
        {
            var boxPos = e.GetPosition(_inlineEditBoxHost);
            if (boxPos.X < 0 || boxPos.Y < 0 || boxPos.X > _inlineEditBoxHost.Bounds.Width || boxPos.Y > _inlineEditBoxHost.Bounds.Height)
                CommitOrCloseInlineEdit(commit: true);
            else
                return;
        }

        Focus();

        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            if (props.IsRightButtonPressed && (_lineFromIndex.HasValue || _shapeCenterOrStartMm.HasValue || _ellipseStep > 0 || _arcFirstEdgeIndex.HasValue))
            {
                ResetActiveOperation();
                EmitToolHint(DefaultHintForTool(_activeTool));
                _surface.InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (props.IsRightButtonPressed)
            {
                int? edgeHit = HitTestEdgeBadge(pos) ?? HitTestEdgeLine(pos, 10.0);
                if (edgeHit.HasValue)
                {
                    ShowEdgeContextMenu(edgeHit.Value, _surface);
                    e.Handled = true;
                    return;
                }
            }

            _isPanning = true;
            _panStartScreen = pos;
            _panStartOffset = _panOffset;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed) return;

        switch (_activeTool)
        {
            case SketchTool.Circle:
                HandleCircleClick();
                break;
            case SketchTool.Ellipse:
                HandleEllipseClick();
                break;
            case SketchTool.Rectangle:
                HandleRectangleClick();
                break;
            case SketchTool.Arc:
                HandleArcClick(pos);
                break;
            case SketchTool.Line:
                HandleLineClick(pos);
                break;
            case SketchTool.Select:
                HandleSelectClick(pos, e);
                break;
        }

        e.Handled = true;
    }

    private void HandleCircleClick()
    {
        if (!_shapeCenterOrStartMm.HasValue)
        {
            _shapeCenterOrStartMm = _currentMouseMm;
            _lengthBuffer = "";
            EmitToolHint("Круг: тяните мышь для изменения диаметра или введите диаметр в мм + Enter");
            _surface.InvalidateVisual();
        }
        else
        {
            Point c = _shapeCenterOrStartMm.Value;
            double diam = Distance(c, _currentMouseMm) * 2.0;
            if (double.TryParse(_lengthBuffer, NumberStyles.Any, CultureInfo.InvariantCulture, out double typedD) && typedD >= 10)
                diam = typedD;
            if (diam >= 10)
                AddCircle(c, diam);
            ResetActiveOperation();
            EmitToolHint("Круг построен! Кликните центр нового круга или выберите другой инструмент.");
            _surface.InvalidateVisual();
        }
    }

    private void HandleEllipseClick()
    {
        if (_ellipseStep == 0)
        {
            _ellipseCenterMm = _currentMouseMm;
            _ellipseRyMm = 0;
            _ellipseStep = 1;
            _lengthBuffer = "";
            EmitToolHint("Эллипс (шаг 2/3): потяните ВВЕРХ/ВНИЗ (или введите длину вертикальной оси в мм + Enter)");
            _surface.InvalidateVisual();
        }
        else if (_ellipseStep == 1)
        {
            double fullV = Math.Abs(_currentMouseMm.Y - _ellipseCenterMm.Y) * 2.0;
            if (double.TryParse(_lengthBuffer, NumberStyles.Any, CultureInfo.InvariantCulture, out double typedV) && typedV >= 10)
                fullV = typedV;
            _ellipseRyMm = Math.Max(10, fullV * 0.5);
            _ellipseStep = 2;
            _lengthBuffer = "";
            EmitToolHint("Эллипс (шаг 3/3): потяните ВЛЕВО/ВПРАВО (или введите длину горизонтальной оси в мм + Enter)");
            _surface.InvalidateVisual();
        }
        else
        {
            double fullH = Math.Abs(_currentMouseMm.X - _ellipseCenterMm.X) * 2.0;
            if (double.TryParse(_lengthBuffer, NumberStyles.Any, CultureInfo.InvariantCulture, out double typedH) && typedH >= 10)
                fullH = typedH;
            double rx = Math.Max(10, fullH * 0.5);
            AddEllipse(_ellipseCenterMm, rx, _ellipseRyMm);
            ResetActiveOperation();
            EmitToolHint("Эллипс построен! Кликните центр нового эллипса или выберите другой инструмент.");
            _surface.InvalidateVisual();
        }
    }

    private void HandleRectangleClick()
    {
        if (!_shapeCenterOrStartMm.HasValue)
        {
            _shapeCenterOrStartMm = _currentMouseMm;
            EmitToolHint("Прямоугольник: кликните противоположный угол");
            _surface.InvalidateVisual();
        }
        else
        {
            AddRectangle(_shapeCenterOrStartMm.Value, _currentMouseMm);
            ResetActiveOperation();
            EmitToolHint("Прямоугольник построен!");
            _surface.InvalidateVisual();
        }
    }

    private void HandleLineClick(Point screenPos)
    {
        int? hitNode = HitTestNode(screenPos, 18);

        if (!_lineFromIndex.HasValue)
        {
            if (hitNode.HasValue && GetNodeDegree(hitNode.Value) < 2)
            {
                _lineFromIndex = hitNode.Value;
            }
            else
            {
                PushUndo();
                _points.Add(_currentMouseMm);
                _lineFromIndex = _points.Count - 1;
            }
            _lengthBuffer = "";
            _angleBuffer = "";
            _typingAngle = false;
            UpdateLineCandidate(screenPos);
            EmitToolHint("Линия: кликните конец, либо введите длину (Tab — угол, Enter — построить)");
            RaiseMetricsChanged();
            _surface.InvalidateVisual();
            return;
        }

        int fromIdx = _lineFromIndex.Value;
        if (_hoverSnapNodeIndex.HasValue && _hoverSnapNodeIndex.Value != fromIdx)
        {
            int targetIdx = _hoverSnapNodeIndex.Value;
            if (!EdgeExists(fromIdx, targetIdx))
            {
                PushUndo();
                _edges.Add(new RemnantEdgeDto { FromIndex = fromIdx, ToIndex = targetIdx });
            }
            ResetActiveOperation();
            RaiseMetricsChanged();
            _surface.InvalidateVisual();
            return;
        }

        if (Distance(_points[fromIdx], _lineCandidateMm) >= 5.0)
        {
            PushUndo();
            _points.Add(_lineCandidateMm);
            int newIdx = _points.Count - 1;
            _edges.Add(new RemnantEdgeDto { FromIndex = fromIdx, ToIndex = newIdx });
            _lineFromIndex = newIdx;
            _lengthBuffer = "";
            _angleBuffer = "";
            _typingAngle = false;
            UpdateLineCandidate(screenPos);
            RaiseMetricsChanged();
            _surface.InvalidateVisual();
        }
    }

    /// <summary>Дуга (КОМПАС-3D): строится ТОЛЬКО между двумя перпендикулярными (90°) или параллельными прямыми.</summary>
    private void HandleArcClick(Point screenPos)
    {
        int? hitEdge = HitTestEdgeLine(screenPos, 14.0);
        if (!hitEdge.HasValue)
        {
            EmitToolHint("Дуга: нажмите на прямую линию (нужны 2 линии под 90° или 2 параллельные линии)");
            return;
        }
        if (Math.Abs(_edges[hitEdge.Value].Bulge) > 1e-4)
        {
            EmitToolHint("Дуга: выберите прямую линию, а не дугу.");
            return;
        }

        if (!_arcFirstEdgeIndex.HasValue)
        {
            _arcFirstEdgeIndex = hitEdge.Value;
            EmitToolHint("Дуга: теперь выберите ВТОРУЮ линию (под 90° к первой или параллельную ей)");
            _surface.InvalidateVisual();
            return;
        }

        int e1Idx = _arcFirstEdgeIndex.Value;
        int e2Idx = hitEdge.Value;
        _arcFirstEdgeIndex = null;

        if (e1Idx == e2Idx)
        {
            EmitToolHint("Дуга: выберите две РАЗНЫЕ линии.");
            _surface.InvalidateVisual();
            return;
        }

        bool ok = TryCreateArcBetweenTwoLines(e1Idx, e2Idx, out string message);
        EmitToolHint(message);
        if (ok) RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    private bool TryCreateArcBetweenTwoLines(int e1Idx, int e2Idx, out string message)
    {
        var e1 = _edges[e1Idx];
        var e2 = _edges[e2Idx];
        Point a1 = _points[e1.FromIndex], a2 = _points[e1.ToIndex];
        Point b1 = _points[e2.FromIndex], b2 = _points[e2.ToIndex];

        Vector v1 = new(a2.X - a1.X, a2.Y - a1.Y);
        Vector v2 = new(b2.X - b1.X, b2.Y - b1.Y);
        double l1 = v1.Length, l2 = v2.Length;
        if (l1 < 1e-3 || l2 < 1e-3)
        {
            message = "Дуга: линия слишком короткая.";
            return false;
        }
        Vector u1 = v1 / l1;
        Vector u2 = v2 / l2;
        double dot = Math.Abs(u1.X * u2.X + u1.Y * u2.Y);

        // СЛУЧАЙ 1: две линии под 90° и соприкасаются в общем углу → плавное скругление угла!
        int shared = -1;
        if (e1.FromIndex == e2.FromIndex || e1.FromIndex == e2.ToIndex) shared = e1.FromIndex;
        else if (e1.ToIndex == e2.FromIndex || e1.ToIndex == e2.ToIndex) shared = e1.ToIndex;

        if (shared >= 0 && dot <= 0.12)
        {
            int o1 = e1.FromIndex == shared ? e1.ToIndex : e1.FromIndex;
            int o2 = e2.FromIndex == shared ? e2.ToIndex : e2.FromIndex;
            Point corner = _points[shared];
            Point p1 = _points[o1];
            Point p2 = _points[o2];
            double len1 = Distance(corner, p1);
            double len2 = Distance(corner, p2);
            double r = Math.Round(Math.Clamp(Math.Min(len1, len2) * 0.35, 10, Math.Min(len1, len2) * 0.49), 1);

            Vector d1 = new((p1.X - corner.X) / len1, (p1.Y - corner.Y) / len1);
            Vector d2 = new((p2.X - corner.X) / len2, (p2.Y - corner.Y) / len2);
            Point t1 = new(Math.Round(corner.X + d1.X * r, 1), Math.Round(corner.Y + d1.Y * r, 1));
            Point t2 = new(Math.Round(corner.X + d2.X * r, 1), Math.Round(corner.Y + d2.Y * r, 1));

            // Определяем правильный знак bulge так, чтобы дуга была ВЫПУКЛОЙ к углу (касательной к обеим линиям)
            double cross = (t2.X - t1.X) * (corner.Y - t1.Y) - (t2.Y - t1.Y) * (corner.X - t1.X);
            double bulge = (cross > 0 ? 1.0 : -1.0) * Math.Tan(Math.PI / 8.0); // 90° дуга

            PushUndo();
            int t1Idx = _points.Count;
            _points.Add(t1);
            int t2Idx = _points.Count;
            _points.Add(t2);

            _edges.RemoveAt(Math.Max(e1Idx, e2Idx));
            _edges.RemoveAt(Math.Min(e1Idx, e2Idx));
            _edges.Add(new RemnantEdgeDto { FromIndex = o1, ToIndex = t1Idx, Bulge = 0 });
            _edges.Add(new RemnantEdgeDto { FromIndex = o2, ToIndex = t2Idx, Bulge = 0 });
            _edges.Add(new RemnantEdgeDto { FromIndex = t1Idx, ToIndex = t2Idx, Bulge = bulge });
            RemoveIsolatedPoints();

            message = $"✔ Построено скругление R={r:0} мм на угле 90°.";
            return true;
        }

        // СЛУЧАЙ 2: две параллельные линии на расстоянии → соединяем открытые концы полукругом (180°)!
        if (dot >= 0.985 && shared < 0)
        {
            var candidates = new[]
            {
                (e1.FromIndex, e2.FromIndex),
                (e1.FromIndex, e2.ToIndex),
                (e1.ToIndex, e2.FromIndex),
                (e1.ToIndex, e2.ToIndex)
            };
            var best = candidates.OrderBy(pair => Distance(_points[pair.Item1], _points[pair.Item2])).First();
            double sep = Distance(_points[best.Item1], _points[best.Item2]);
            if (sep < 5)
            {
                message = "Дуга: параллельные линии совпадают.";
                return false;
            }

            // Выгиб наружу от средних точек отрезков
            Point m1 = new((a1.X + a2.X) * 0.5, (a1.Y + a2.Y) * 0.5);
            Point m2 = new((b1.X + b2.X) * 0.5, (b1.Y + b2.Y) * 0.5);
            Point bodyMid = new((m1.X + m2.X) * 0.5, (m1.Y + m2.Y) * 0.5);
            Point sp = _points[best.Item1];
            Point ep = _points[best.Item2];
            double side = (ep.X - sp.X) * (bodyMid.Y - sp.Y) - (ep.Y - sp.Y) * (bodyMid.X - sp.X);
            double bulge = side > 0 ? -1.0 : 1.0;

            PushUndo();
            _edges.Add(new RemnantEdgeDto { FromIndex = best.Item1, ToIndex = best.Item2, Bulge = bulge });
            message = $"✔ Построена дуга Ø={sep:0} мм между параллельными линиями.";
            return true;
        }

        message = "⚠ Дугу можно построить только между двумя линиями под 90° (с общим углом) или двумя параллельными линиями.";
        return false;
    }

    private void HandleSelectClick(Point screenPos, PointerPressedEventArgs e)
    {
        int? clickedBadge = HitTestEdgeBadge(screenPos);
        if (clickedBadge.HasValue)
        {
            OpenInlineLengthEditor(clickedBadge.Value);
            return;
        }
        int? hitNode = HitTestNode(screenPos, 18);
        if (hitNode.HasValue)
        {
            _draggingNodeIndex = hitNode.Value;
            _draggingNodePushedUndo = false;
            e.Pointer.Capture(this);
        }
    }

    private void OnSketchPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(_surface);
        _currentMouseScreen = pos;
        _currentMouseMm = SnapToGridMm(ScreenToMm(pos), 10);

        if (_isPanning)
        {
            _panOffset = _panStartOffset + new Vector(pos.X - _panStartScreen.X, pos.Y - _panStartScreen.Y);
            _surface.InvalidateVisual();
            return;
        }

        if (_draggingNodeIndex.HasValue)
        {
            if (!_draggingNodePushedUndo)
            {
                PushUndo();
                _draggingNodePushedUndo = true;
            }
            MoveVertexWithConstraints(_draggingNodeIndex.Value, _currentMouseMm);
            RaiseMetricsChanged();
            _surface.InvalidateVisual();
            return;
        }

        _hoverNodeIndex = HitTestNode(pos, 18);
        _hoverEdgeIndex = _activeTool == SketchTool.Select ? HitTestEdgeBadge(pos) : null;
        _arcHoverEdgeIndex = _activeTool == SketchTool.Arc ? HitTestEdgeLine(pos, 14.0) : null;

        Cursor = (_hoverNodeIndex.HasValue || _hoverEdgeIndex.HasValue || _arcHoverEdgeIndex.HasValue)
            ? HandCursor
            : CrossCursor;

        if (_lineFromIndex.HasValue)
            UpdateLineCandidate(pos);

        _surface.InvalidateVisual();
    }

    private void OnSketchPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isPanning) { _isPanning = false; e.Pointer.Capture(null); }
        if (_draggingNodeIndex.HasValue) { _draggingNodeIndex = null; _draggingNodePushedUndo = false; e.Pointer.Capture(null); }
    }

    private void OnSketchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_inlineEditBoxHost.IsVisible) return;

        if (e.Key == Key.Escape)
        {
            ResetActiveOperation();
            EmitToolHint(DefaultHintForTool(_activeTool));
            _surface.InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) Redo(); else Undo();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Y && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            Redo();
            e.Handled = true;
            return;
        }

        // Tab в режиме Линия переключает ввод между Длиной и Углом!
        if (e.Key == Key.Tab && _lineFromIndex.HasValue)
        {
            _typingAngle = !_typingAngle;
            UpdateLineCandidate(_currentMouseScreen);
            _surface.InvalidateVisual();
            e.Handled = true;
            return;
        }

        char? ch = TryMapKeyToNumberChar(e.Key);
        if (ch.HasValue)
        {
            string val = ch.Value == ',' ? "." : ch.Value.ToString();
            if (_lineFromIndex.HasValue)
            {
                if (_typingAngle)
                {
                    if (val == "." && _angleBuffer.Contains('.')) return;
                    _angleBuffer += val;
                }
                else
                {
                    if (val == "." && _lengthBuffer.Contains('.')) return;
                    _lengthBuffer += val;
                }
                UpdateLineCandidate(_currentMouseScreen);
                _surface.InvalidateVisual();
                e.Handled = true;
                return;
            }

            if ((_activeTool == SketchTool.Circle && _shapeCenterOrStartMm.HasValue) ||
                (_activeTool == SketchTool.Ellipse && _ellipseStep is 1 or 2))
            {
                if (val == "." && _lengthBuffer.Contains('.')) return;
                _lengthBuffer += val;
                _surface.InvalidateVisual();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Back)
        {
            if (_lineFromIndex.HasValue)
            {
                if (_typingAngle && _angleBuffer.Length > 0) _angleBuffer = _angleBuffer[..^1];
                else if (!_typingAngle && _lengthBuffer.Length > 0) _lengthBuffer = _lengthBuffer[..^1];
                UpdateLineCandidate(_currentMouseScreen);
                _surface.InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_lengthBuffer.Length > 0)
            {
                _lengthBuffer = _lengthBuffer[..^1];
                _surface.InvalidateVisual();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Enter)
        {
            if (_lineFromIndex.HasValue && _lengthBuffer.Length > 0)
            {
                CommitLineFromBuffers();
                e.Handled = true;
                return;
            }
            if (_activeTool == SketchTool.Circle && _shapeCenterOrStartMm.HasValue && _lengthBuffer.Length > 0)
            {
                HandleCircleClick();
                e.Handled = true;
                return;
            }
            if (_activeTool == SketchTool.Ellipse && _ellipseStep is 1 or 2 && _lengthBuffer.Length > 0)
            {
                HandleEllipseClick();
                e.Handled = true;
                return;
            }
        }
    }

    private void CommitLineFromBuffers()
    {
        if (!_lineFromIndex.HasValue) return;
        UpdateLineCandidate(_currentMouseScreen);
        int fromIdx = _lineFromIndex.Value;
        Point target = _lineCandidateMm;
        if (Distance(_points[fromIdx], target) < 5) return;

        PushUndo();
        int? closeIdx = FindCloseOpenEndpoint(target, fromIdx, 15.0);
        if (closeIdx.HasValue && !EdgeExists(fromIdx, closeIdx.Value))
        {
            _edges.Add(new RemnantEdgeDto { FromIndex = fromIdx, ToIndex = closeIdx.Value });
            ResetActiveOperation();
        }
        else
        {
            _points.Add(target);
            int newIdx = _points.Count - 1;
            _edges.Add(new RemnantEdgeDto { FromIndex = fromIdx, ToIndex = newIdx });
            _lineFromIndex = newIdx;
            _lengthBuffer = "";
            _angleBuffer = "";
            _typingAngle = false;
            UpdateLineCandidate(_currentMouseScreen);
        }
        RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    private void UpdateLineCandidate(Point mouseScreen)
    {
        if (!_lineFromIndex.HasValue) return;
        int fromIdx = _lineFromIndex.Value;
        Point fromMm = _points[fromIdx];
        Point rawMm = ScreenToMm(mouseScreen);

        _hoverSnapNodeIndex = null;
        if (_points.Count >= 3 && string.IsNullOrEmpty(_lengthBuffer) && string.IsNullOrEmpty(_angleBuffer))
        {
            foreach (int openIdx in GetOpenEndpointIndices())
            {
                if (openIdx == fromIdx) continue;
                if (Distance(MmToScreen(_points[openIdx]), mouseScreen) <= 22.0)
                {
                    _hoverSnapNodeIndex = openIdx;
                    _lineCandidateMm = _points[openIdx];
                    return;
                }
            }
        }

        double angleRad;
        if (!string.IsNullOrEmpty(_angleBuffer) &&
            double.TryParse(_angleBuffer, NumberStyles.Any, CultureInfo.InvariantCulture, out double typedDeg))
        {
            // В чертёжной системе 0° вправо, 90° вверх (на экране Y вниз → -deg)
            angleRad = -typedDeg * Math.PI / 180.0;
        }
        else
        {
            angleRad = Math.Atan2(rawMm.Y - fromMm.Y, rawMm.X - fromMm.X);
            double stepRad = LineMode switch
            {
                SketchLineMode.Straight90 => Math.PI / 2.0,
                SketchLineMode.Straight45 => Math.PI / 4.0,
                _ => 0.0
            };
            if (stepRad > 0) angleRad = Math.Round(angleRad / stepRad) * stepRad;
        }

        double lenMm;
        if (!string.IsNullOrEmpty(_lengthBuffer) &&
            double.TryParse(_lengthBuffer, NumberStyles.Any, CultureInfo.InvariantCulture, out double typedLen) &&
            typedLen > 0)
        {
            lenMm = typedLen;
        }
        else
        {
            lenMm = Math.Max(10, Math.Round(Distance(rawMm, fromMm) / 10.0) * 10.0);
        }

        _lineCandidateMm = new Point(
            Math.Round(fromMm.X + Math.Cos(angleRad) * lenMm, 1),
            Math.Round(fromMm.Y + Math.Sin(angleRad) * lenMm, 1));
    }

    // =====================================================================
    //  РЕДАКТИРОВАНИЕ ДЛИНЫ И КОНТЕКСТНОЕ МЕНЮ СТОРОНЫ
    // =====================================================================

    private void OpenInlineLengthEditor(int edgeIndex)
    {
        if (edgeIndex < 0 || edgeIndex >= _edges.Count) return;
        var edge = _edges[edgeIndex];
        double curLen = Math.Round(Distance(_points[edge.FromIndex], _points[edge.ToIndex]), 0);
        Point midScr = GetEdgeLabelScreenCenter(edge);
        _editingEdgeIndex = edgeIndex;
        _inlineLengthBox.Text = curLen.ToString("0", CultureInfo.InvariantCulture);

        Canvas.SetLeft(_inlineEditBoxHost, Math.Clamp(midScr.X - 48, 8, Math.Max(8, Bounds.Width - 106)));
        Canvas.SetTop(_inlineEditBoxHost, Math.Clamp(midScr.Y - 16, 8, Math.Max(8, Bounds.Height - 40)));
        _inlineEditBoxHost.IsVisible = true;
        Dispatcher.UIThread.Post(() => { _inlineLengthBox.Focus(); _inlineLengthBox.SelectAll(); });
    }

    private void OnInlineLengthBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitOrCloseInlineEdit(true); Focus(); e.Handled = true; }
        else if (e.Key == Key.Escape) { CommitOrCloseInlineEdit(false); Focus(); e.Handled = true; }
    }

    private void MoveVertexWithConstraints(int nodeIdx, Point targetMm)
    {
        if (nodeIdx < 0 || nodeIdx >= _points.Count) return;
        Point oldPt = _points[nodeIdx];
        double dx = targetMm.X - oldPt.X;
        double dy = targetMm.Y - oldPt.Y;

        if (_lockRectangles90 && IsNodeInAxisAlignedQuad(nodeIdx, out var xPartners, out var yPartners))
        {
            _points[nodeIdx] = targetMm;
            foreach (int xi in xPartners)
                _points[xi] = new Point(_points[xi].X + dx, _points[xi].Y);
            foreach (int yi in yPartners)
                _points[yi] = new Point(_points[yi].X, _points[yi].Y + dy);
            return;
        }

        _points[nodeIdx] = targetMm;
    }

    private bool IsNodeInAxisAlignedQuad(int nodeIdx, out List<int> sameXPartners, out List<int> sameYPartners)
    {
        sameXPartners = new List<int>();
        sameYPartners = new List<int>();

        var loop = GetConnectedNodeIndices(nodeIdx);
        if (loop.Count != 4) return false;

        // Проверяем, что все 4 ребра в контуре — прямые и горизонтальные/вертикальные (углы 90°)
        foreach (var e in _edges)
        {
            if (!loop.Contains(e.FromIndex) || !loop.Contains(e.ToIndex)) continue;
            if (Math.Abs(e.Bulge) > 1e-4) return false;
            Point p1 = _points[e.FromIndex], p2 = _points[e.ToIndex];
            bool isH = Math.Abs(p1.Y - p2.Y) < 1.5;
            bool isV = Math.Abs(p1.X - p2.X) < 1.5;
            if (!isH && !isV) return false;
        }

        Point cur = _points[nodeIdx];
        foreach (int idx in loop)
        {
            if (idx == nodeIdx) continue;
            if (Math.Abs(_points[idx].X - cur.X) < 1.5) sameXPartners.Add(idx);
            if (Math.Abs(_points[idx].Y - cur.Y) < 1.5) sameYPartners.Add(idx);
        }
        return sameXPartners.Count == 1 && sameYPartners.Count == 1;
    }

    private HashSet<int> GetConnectedNodeIndices(int startIdx)
    {
        var visited = new HashSet<int> { startIdx };
        var q = new Queue<int>();
        q.Enqueue(startIdx);
        while (q.Count > 0)
        {
            int cur = q.Dequeue();
            foreach (var e in _edges)
            {
                int next = e.FromIndex == cur ? e.ToIndex : (e.ToIndex == cur ? e.FromIndex : -1);
                if (next >= 0 && visited.Add(next))
                    q.Enqueue(next);
            }
        }
        return visited;
    }

    private void CommitOrCloseInlineEdit(bool commit)
    {
        if (!_inlineEditBoxHost.IsVisible || !_editingEdgeIndex.HasValue) { CloseInlineEdit(); return; }
        int edgeIdx = _editingEdgeIndex.Value;
        string raw = (_inlineLengthBox.Text ?? "").Trim().Replace(',', '.');
        CloseInlineEdit();
        if (!commit || edgeIdx < 0 || edgeIdx >= _edges.Count) return;
        if (!double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out double newLen) || newLen < 5) return;

        var edge = _edges[edgeIdx];
        Point p1 = _points[edge.FromIndex], p2 = _points[edge.ToIndex];
        double oldLen = Distance(p1, p2);
        if (oldLen < 1e-4) return;
        PushUndo();
        Vector dir = new((p2.X - p1.X) / oldLen, (p2.Y - p1.Y) / oldLen);
        Point nextP2 = new(Math.Round(p1.X + dir.X * newLen, 1), Math.Round(p1.Y + dir.Y * newLen, 1));
        MoveVertexWithConstraints(edge.ToIndex, nextP2);
        RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    private void CloseInlineEdit() { _inlineEditBoxHost.IsVisible = false; _editingEdgeIndex = null; }

    private void ShowEdgeContextMenu(int edgeIdx, Control target)
    {
        _contextMenuEdgeIndex = edgeIdx;
        var items = new List<object>();

        var loop = GetConnectedNodeIndices(_edges[edgeIdx].FromIndex);
        if (loop.Count == 4)
        {
            var miLock = new MenuItem
            {
                Header = _lockRectangles90
                    ? "Свободные углы (разрешить трапецию / перекос)"
                    : "Зафиксировать углы 90° (прямоугольник)"
            };
            miLock.Click += (_, _) =>
            {
                _lockRectangles90 = !_lockRectangles90;
                EmitToolHint(_lockRectangles90
                    ? "Углы прямоугольника зафиксированы на 90°."
                    : "Режим свободных углов: теперь можно тянуть любой угол (трапеция / перекос).");
            };
            items.Add(miLock);

            var miTrap = new MenuItem { Header = "Превратить в трапецию (сузить верх)" };
            miTrap.Click += (_, _) =>
            {
                if (!_contextMenuEdgeIndex.HasValue) return;
                ConvertQuadToTrapezoid(_contextMenuEdgeIndex.Value);
            };
            items.Add(miTrap);

            var miRect = new MenuItem { Header = "Выровнять в прямоугольник (90°)" };
            miRect.Click += (_, _) =>
            {
                if (!_contextMenuEdgeIndex.HasValue) return;
                AlignQuadToRectangle90(_contextMenuEdgeIndex.Value);
            };
            items.Add(miRect);

            items.Add(new Separator());
        }

        var miSplit = new MenuItem { Header = "Добавить точку посередине" };
        miSplit.Click += (_, _) =>
        {
            if (!_contextMenuEdgeIndex.HasValue) return;
            int idx = _contextMenuEdgeIndex.Value;
            PushUndo();
            var e = _edges[idx];
            Point mid = new(Math.Round((_points[e.FromIndex].X + _points[e.ToIndex].X) * 0.5, 1),
                            Math.Round((_points[e.FromIndex].Y + _points[e.ToIndex].Y) * 0.5, 1));
            int ni = _points.Count;
            _points.Add(mid);
            _edges.RemoveAt(idx);
            _edges.Add(new RemnantEdgeDto { FromIndex = e.FromIndex, ToIndex = ni });
            _edges.Add(new RemnantEdgeDto { FromIndex = ni, ToIndex = e.ToIndex });
            RaiseMetricsChanged();
            _surface.InvalidateVisual();
        };
        items.Add(miSplit);

        var miDel = new MenuItem { Header = "Удалить сторону" };
        miDel.Click += (_, _) =>
        {
            if (!_contextMenuEdgeIndex.HasValue) return;
            PushUndo();
            _edges.RemoveAt(_contextMenuEdgeIndex.Value);
            RemoveIsolatedPoints();
            RaiseMetricsChanged();
            _surface.InvalidateVisual();
        };
        items.Add(new Separator());
        items.Add(miDel);

        var menu = new ContextMenu { ItemsSource = items };
        menu.Open(target);
    }

    private void ConvertQuadToTrapezoid(int edgeIdx)
    {
        var loop = GetConnectedNodeIndices(_edges[edgeIdx].FromIndex).ToList();
        if (loop.Count != 4) return;
        double minY = loop.Min(i => _points[i].Y);
        double maxY = loop.Max(i => _points[i].Y);
        double minX = loop.Min(i => _points[i].X);
        double maxX = loop.Max(i => _points[i].X);
        double inset = Math.Round(Math.Max(20, (maxX - minX) * 0.15), 1);

        var topNodes = loop.OrderBy(i => _points[i].Y).Take(2).OrderBy(i => _points[i].X).ToList();
        var botNodes = loop.Except(topNodes).OrderBy(i => _points[i].X).ToList();

        PushUndo();
        _lockRectangles90 = false;
        _points[topNodes[0]] = new Point(minX + inset, minY);
        _points[topNodes[1]] = new Point(maxX - inset, minY);
        _points[botNodes[0]] = new Point(minX, maxY);
        _points[botNodes[1]] = new Point(maxX, maxY);
        EmitToolHint("Преобразовано в трапецию (углы разблокированы).");
        RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    private void AlignQuadToRectangle90(int edgeIdx)
    {
        var loop = GetConnectedNodeIndices(_edges[edgeIdx].FromIndex).ToList();
        if (loop.Count != 4) return;
        double minX = loop.Min(i => _points[i].X);
        double maxX = loop.Max(i => _points[i].X);
        double minY = loop.Min(i => _points[i].Y);
        double maxY = loop.Max(i => _points[i].Y);

        var topNodes = loop.OrderBy(i => _points[i].Y).Take(2).OrderBy(i => _points[i].X).ToList();
        var botNodes = loop.Except(topNodes).OrderBy(i => _points[i].X).ToList();

        PushUndo();
        _lockRectangles90 = true;
        _points[topNodes[0]] = new Point(minX, minY);
        _points[topNodes[1]] = new Point(maxX, minY);
        _points[botNodes[0]] = new Point(minX, maxY);
        _points[botNodes[1]] = new Point(maxX, maxY);
        EmitToolHint("Выровнено в прямоугольник (углы 90° зафиксированы).");
        RaiseMetricsChanged();
        _surface.InvalidateVisual();
    }

    private void RemoveIsolatedPoints()
    {
        for (int i = _points.Count - 1; i >= 0; i--)
        {
            if (GetNodeDegree(i) != 0) continue;
            _points.RemoveAt(i);
            foreach (var e in _edges)
            {
                if (e.FromIndex > i) e.FromIndex--;
                if (e.ToIndex > i) e.ToIndex--;
            }
        }
    }

    // =====================================================================
    //  ГЕОМЕТРИЯ И ТОПОЛОГИЯ
    // =====================================================================

    private List<int> GetOpenEndpointIndices()
    {
        var res = new List<int>();
        for (int i = 0; i < _points.Count; i++)
            if (GetNodeDegree(i) < 2) res.Add(i);
        return res;
    }

    private int GetNodeDegree(int nodeIdx)
    {
        int d = 0;
        foreach (var e in _edges)
            if (e.FromIndex == nodeIdx || e.ToIndex == nodeIdx) d++;
        return d;
    }

    private bool EdgeExists(int a, int b) =>
        _edges.Any(e => (e.FromIndex == a && e.ToIndex == b) || (e.FromIndex == b && e.ToIndex == a));

    /// <summary>Контур считается замкнутым, если у КАЖДОЙ вершины степень ровно 2 (поддерживает и круг из 2 точек и 2 дуг!).</summary>
    private bool IsContourClosedInternal()
    {
        if (_points.Count < 2 || _edges.Count < 2) return false;
        for (int i = 0; i < _points.Count; i++)
            if (GetNodeDegree(i) != 2) return false;
        return true;
    }

    private List<List<Point>> BuildClosedLoopsWithArcs()
    {
        var loops = new List<List<Point>>();
        var usedEdges = new HashSet<int>();

        for (int startEdge = 0; startEdge < _edges.Count; startEdge++)
        {
            if (usedEdges.Contains(startEdge)) continue;
            var poly = new List<Point>();
            int startNode = _edges[startEdge].FromIndex;
            int current = startNode;
            int edgeIdx = startEdge;

            while (edgeIdx >= 0)
            {
                usedEdges.Add(edgeIdx);
                var edge = _edges[edgeIdx];
                bool forward = edge.FromIndex == current;
                int nextNode = forward ? edge.ToIndex : edge.FromIndex;
                double bulge = forward ? edge.Bulge : -edge.Bulge;

                poly.Add(_points[current]);
                if (Math.Abs(bulge) > 1e-5)
                    poly.AddRange(SampleArcIntermediatePoints(_points[current], _points[nextNode], bulge, 24));

                current = nextNode;
                if (current == startNode)
                {
                    if (poly.Count >= 3) loops.Add(poly);
                    break;
                }

                edgeIdx = -1;
                for (int ei = 0; ei < _edges.Count; ei++)
                {
                    if (usedEdges.Contains(ei)) continue;
                    if (_edges[ei].FromIndex == current || _edges[ei].ToIndex == current)
                    {
                        edgeIdx = ei;
                        break;
                    }
                }
            }
        }
        return loops;
    }

    private static double PolygonAreaMm2(List<Point> poly)
    {
        double area = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(area) * 0.5;
    }

    private static List<Point> SampleArcIntermediatePoints(Point p1, Point p2, double bulge, int segments)
    {
        var pts = new List<Point>();
        double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
        double chord = Math.Sqrt(dx * dx + dy * dy);
        if (chord < 1e-6) return pts;

        double theta = 4.0 * Math.Atan(bulge);
        double radius = chord / (2.0 * Math.Sin(Math.Abs(theta) * 0.5));
        double sagitta = bulge * chord * 0.5;
        double distToCenter = radius - Math.Abs(sagitta);
        if (Math.Abs(theta) > Math.PI) distToCenter = -distToCenter;

        double nx = -dy / chord, ny = dx / chord;
        double sign = bulge >= 0 ? 1.0 : -1.0;
        double cx = (p1.X + p2.X) * 0.5 + nx * distToCenter * sign;
        double cy = (p1.Y + p2.Y) * 0.5 + ny * distToCenter * sign;

        double startAngle = Math.Atan2(p1.Y - cy, p1.X - cx);
        for (int i = 1; i < segments; i++)
        {
            double ang = startAngle + theta * i / segments;
            pts.Add(new Point(cx + radius * Math.Cos(ang), cy + radius * Math.Sin(ang)));
        }
        return pts;
    }

    private int? HitTestNode(Point screenPos, double radiusPx)
    {
        int? best = null;
        double bestDist = radiusPx;
        for (int i = 0; i < _points.Count; i++)
        {
            double d = Distance(MmToScreen(_points[i]), screenPos);
            if (d <= bestDist) { bestDist = d; best = i; }
        }
        return best;
    }

    private int? HitTestEdgeBadge(Point screenPos)
    {
        foreach (var kv in _edgeBadgeRects)
            if (kv.Value.Inflate(4).Contains(screenPos)) return kv.Key;
        return null;
    }

    private int? HitTestEdgeLine(Point screenPos, double tolerancePx)
    {
        for (int i = 0; i < _edges.Count; i++)
        {
            var e = _edges[i];
            if (Math.Abs(e.Bulge) > 1e-4) continue;
            Point a = MmToScreen(_points[e.FromIndex]);
            Point b = MmToScreen(_points[e.ToIndex]);
            if (DistancePointToSegment(screenPos, a, b) <= tolerancePx) return i;
        }
        return null;
    }

    private static double DistancePointToSegment(Point p, Point a, Point b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6) return Distance(p, a);
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        return Distance(p, new Point(a.X + t * dx, a.Y + t * dy));
    }

    private int? FindCloseOpenEndpoint(Point ptMm, int excludeIdx, double tolMm)
    {
        foreach (int idx in GetOpenEndpointIndices())
            if (idx != excludeIdx && Distance(_points[idx], ptMm) <= tolMm) return idx;
        return null;
    }

    private Point GetEdgeLabelScreenCenter(RemnantEdgeDto edge)
    {
        Point p1 = _points[edge.FromIndex], p2 = _points[edge.ToIndex];
        return MmToScreen(new Point((p1.X + p2.X) * 0.5, (p1.Y + p2.Y) * 0.5));
    }

    private static Point SnapToGridMm(Point pt, double step) =>
        new(Math.Round(pt.X / step) * step, Math.Round(pt.Y / step) * step);

    private static double Distance(Point a, Point b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static char? TryMapKeyToNumberChar(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => (char)('0' + (key - Key.D0)),
        >= Key.NumPad0 and <= Key.NumPad9 => (char)('0' + (key - Key.NumPad0)),
        Key.OemPeriod or Key.Decimal => '.',
        Key.OemComma => ',',
        Key.OemMinus or Key.Subtract => '-',
        _ => null
    };

    private void PushUndo()
    {
        _undoStack.Push(Services.StockRepository.SerializeGeometry(ExportGeometry()));
        _redoStack.Clear();
    }

    private void RaiseMetricsChanged()
    {
        RecomputeSelfIntersections();
        GeometryChanged?.Invoke();
    }

    private void RecomputeSelfIntersections()
    {
        _intersectingEdgeIndices.Clear();
        for (int i = 0; i < _edges.Count; i++)
        {
            var e1 = _edges[i];
            if (Math.Abs(e1.Bulge) > 1e-4) continue;
            Point a = _points[e1.FromIndex], b = _points[e1.ToIndex];
            for (int j = i + 1; j < _edges.Count; j++)
            {
                var e2 = _edges[j];
                if (Math.Abs(e2.Bulge) > 1e-4) continue;
                if (e1.FromIndex == e2.FromIndex || e1.FromIndex == e2.ToIndex ||
                    e1.ToIndex == e2.FromIndex || e1.ToIndex == e2.ToIndex) continue;
                Point c = _points[e2.FromIndex], d = _points[e2.ToIndex];
                if (SegmentsProperlyIntersect(a, b, c, d))
                {
                    _intersectingEdgeIndices.Add(i);
                    _intersectingEdgeIndices.Add(j);
                }
            }
        }
    }

    private static bool SegmentsProperlyIntersect(Point a, Point b, Point c, Point d)
    {
        static double Cross(Point o, Point p, Point q) => (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
        double d1 = Cross(a, b, c), d2 = Cross(a, b, d);
        double d3 = Cross(c, d, a), d4 = Cross(c, d, b);
        return ((d1 > 1e-3 && d2 < -1e-3) || (d1 < -1e-3 && d2 > 1e-3))
            && ((d3 > 1e-3 && d4 < -1e-3) || (d3 < -1e-3 && d4 > 1e-3));
    }

    // =====================================================================
    //  ОТРИСОВКА
    // =====================================================================

    private sealed class SketchSurface : Control
    {
        private readonly StockSketchControl _owner;

        private static readonly Pen MinorGridPen = new(new SolidColorBrush(Color.Parse("#1B2430")), 1);
        private static readonly Pen MajorGridPen = new(new SolidColorBrush(Color.Parse("#263445")), 1.2);
        private static readonly IBrush ClosedFillBrush = new SolidColorBrush(Color.Parse("#2E00E676"));
        private static readonly Pen EdgePen = new(new SolidColorBrush(Color.Parse("#4FC3F7")), 2.6, lineCap: PenLineCap.Round);
        private static readonly Pen ClosedEdgePen = new(new SolidColorBrush(Color.Parse("#00E676")), 2.6, lineCap: PenLineCap.Round);
        private static readonly Pen ArcSelectedPen = new(new SolidColorBrush(Color.Parse("#FFD54F")), 3.6, lineCap: PenLineCap.Round);
        private static readonly Pen ErrorEdgePen = new(new SolidColorBrush(Color.Parse("#FF5252")), 3.2, lineCap: PenLineCap.Round);
        private static readonly Pen PreviewPen = new(new SolidColorBrush(Color.Parse("#FFD54F")), 2.2, new DashStyle(new[] { 6.0, 4.0 }, 0));
        private static readonly Pen AxisPen = new(new SolidColorBrush(Color.Parse("#80FFD54F")), 1.2, new DashStyle(new[] { 4.0, 3.0 }, 0));

        private static readonly IBrush PlusNodeFill = new SolidColorBrush(Color.Parse("#00C853"));
        private static readonly Pen NodeBorder = new(Brushes.White, 1.8);
        private static readonly Pen PlusCrossPen = new(new SolidColorBrush(Color.Parse("#072612")), 2.2, lineCap: PenLineCap.Round);
        private static readonly IBrush CornerNodeFill = new SolidColorBrush(Color.Parse("#1E293B"));
        private static readonly Pen CornerNodeBorder = new(new SolidColorBrush(Color.Parse("#4FC3F7")), 1.8);

        private static readonly IBrush BadgeBgBrush = new SolidColorBrush(Color.Parse("#E616222F"));
        private static readonly IBrush BadgeHoverBgBrush = new SolidColorBrush(Color.Parse("#F21E3A5F"));
        private static readonly Pen BadgeBorderPen = new(new SolidColorBrush(Color.Parse("#4FC3F7")), 1.1);
        private static readonly IBrush ActiveBadgeBgBrush = new SolidColorBrush(Color.Parse("#F52E2000"));
        private static readonly Pen ActiveBadgeBorderPen = new(new SolidColorBrush(Color.Parse("#FFD54F")), 1.6);

        public SketchSurface(StockSketchControl owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var bounds = Bounds;
            if (bounds.Width <= 2 || bounds.Height <= 2) return;

            DrawGrid(context, bounds);
            _owner._edgeBadgeRects.Clear();

            // 1. Заливка замкнутых контуров
            bool isClosed = _owner.IsContourClosedInternal();
            var loops = isClosed ? _owner.BuildClosedLoopsWithArcs() : new List<List<Point>>();
            foreach (var poly in loops)
            {
                if (poly.Count < 3) continue;
                var geo = new StreamGeometry();
                using (var gctx = geo.Open())
                {
                    gctx.BeginFigure(_owner.MmToScreen(poly[0]), isFilled: true);
                    for (int i = 1; i < poly.Count; i++)
                        gctx.LineTo(_owner.MmToScreen(poly[i]));
                    gctx.EndFigure(isClosed: true);
                }
                context.DrawGeometry(ClosedFillBrush, null, geo);
            }

            // 2. Рёбра и непересекающиеся бейджи
            bool isPureCircle = _owner._edges.Count == 2 && _owner._edges.All(e => Math.Abs(e.Bulge) > 0.9);
            bool hideEdgeBadges = _owner._edges.Count > 12 || isPureCircle;
            var placedRects = new List<Rect>();

            for (int ei = 0; ei < _owner._edges.Count; ei++)
            {
                var edge = _owner._edges[ei];
                var p1 = _owner._points[edge.FromIndex];
                var p2 = _owner._points[edge.ToIndex];
                Pen pen = _owner._intersectingEdgeIndices.Contains(ei)
                    ? ErrorEdgePen
                    : (_owner._arcFirstEdgeIndex == ei || _owner._arcHoverEdgeIndex == ei)
                        ? ArcSelectedPen
                        : (isClosed ? ClosedEdgePen : EdgePen);

                DrawSegmentOrArc(context, p1, p2, edge.Bulge, pen);

                if (hideEdgeBadges || Math.Abs(edge.Bulge) > 0.9) continue;
                double scrLen = Distance(_owner.MmToScreen(p1), _owner.MmToScreen(p2));
                if (scrLen < 68 && _owner._hoverEdgeIndex != ei) continue;

                Point c = _owner.GetEdgeLabelScreenCenter(edge);
                var est = new Rect(c.X - 42, c.Y - 12, 84, 24);
                if (_owner._hoverEdgeIndex != ei && placedRects.Any(r => r.Intersects(est))) continue;

                Rect rect = DrawBadge(context, c, $"{Distance(p1, p2):0} мм",
                    _owner._hoverEdgeIndex == ei ? BadgeHoverBgBrush : BadgeBgBrush, BadgeBorderPen, Brushes.White);
                _owner._edgeBadgeRects[ei] = rect;
                placedRects.Add(rect.Inflate(4));
            }

            // Габаритный бейдж по центру для круга / эллипса
            if ((isPureCircle || _owner._edges.Count > 12) && _owner._points.Count >= 2)
            {
                var (minX, minY, maxX, maxY) = _owner.ComputeTrueBoundsMm();
                double w = maxX - minX, h = maxY - minY;
                string label = Math.Abs(w - h) < 2 ? $"Ø {w:0} мм" : $"{w:0} × {h:0} мм";
                DrawBadge(context, _owner.MmToScreen(new Point((minX + maxX) * 0.5, (minY + maxY) * 0.5)),
                    label, BadgeBgBrush, BadgeBorderPen, Brushes.White);
            }

            // 3. Предпросмотр активного инструмента
            DrawActivePreviews(context);

            // 4. Узлы
            for (int i = 0; i < _owner._points.Count; i++)
            {
                Point scr = _owner.MmToScreen(_owner._points[i]);
                bool isOpen = _owner.GetNodeDegree(i) < 2;
                if (isOpen && _owner.ActiveTool is SketchTool.Line or SketchTool.Select)
                {
                    context.DrawEllipse(PlusNodeFill, NodeBorder, scr, 10, 10);
                    context.DrawLine(PlusCrossPen, new Point(scr.X - 4, scr.Y), new Point(scr.X + 4, scr.Y));
                    context.DrawLine(PlusCrossPen, new Point(scr.X, scr.Y - 4), new Point(scr.X, scr.Y + 4));
                }
                else if (_owner._edges.Count <= 12)
                {
                    context.DrawEllipse(CornerNodeFill, CornerNodeBorder, scr, 4.5, 4.5);
                }
            }
        }

        private void DrawActivePreviews(DrawingContext context)
        {
            // Линия
            if (_owner._lineFromIndex.HasValue && _owner._lineFromIndex.Value < _owner._points.Count)
            {
                Point from = _owner._points[_owner._lineFromIndex.Value];
                Point to = _owner._lineCandidateMm;
                DrawSegmentOrArc(context, from, to, 0, PreviewPen);

                double len = Distance(from, to);
                double deg = -Math.Atan2(to.Y - from.Y, to.X - from.X) * 180.0 / Math.PI;
                if (deg < 0) deg += 360;
                string lenPart = string.IsNullOrEmpty(_owner._lengthBuffer) ? $"{len:0}" : _owner._lengthBuffer;
                string angPart = string.IsNullOrEmpty(_owner._angleBuffer) ? $"{deg:0}°" : $"{_owner._angleBuffer}°";
                string text = _owner._hoverSnapNodeIndex.HasValue
                    ? $"Замкнуть ({len:0} мм)"
                    : (_owner._typingAngle
                        ? $"L={lenPart} мм · ∠ [{angPart}] (Tab/Enter)"
                        : $"L=[{lenPart} мм] · ∠ {angPart} (Tab/Enter)");
                DrawBadge(context, _owner.MmToScreen(new Point((from.X + to.X) * 0.5, (from.Y + to.Y) * 0.5)),
                    text, ActiveBadgeBgBrush, ActiveBadgeBorderPen, new SolidColorBrush(Color.Parse("#FFE082")));
                context.DrawEllipse(new SolidColorBrush(Color.Parse("#FFD54F")), NodeBorder, _owner.MmToScreen(to), 5, 5);
            }

            // Прямоугольник
            if (_owner.ActiveTool == SketchTool.Rectangle && _owner._shapeCenterOrStartMm.HasValue)
            {
                Point p1 = _owner._shapeCenterOrStartMm.Value, p2 = _owner._currentMouseMm;
                Point s1 = _owner.MmToScreen(p1), s2 = _owner.MmToScreen(p2);
                DrawCrosshair(context, s1);
                var rect = new Rect(Math.Min(s1.X, s2.X), Math.Min(s1.Y, s2.Y), Math.Abs(s2.X - s1.X), Math.Abs(s2.Y - s1.Y));
                context.DrawRectangle(null, PreviewPen, rect);
                DrawBadge(context, rect.Center, $"{Math.Abs(p2.X - p1.X):0} × {Math.Abs(p2.Y - p1.Y):0} мм",
                    ActiveBadgeBgBrush, ActiveBadgeBorderPen, new SolidColorBrush(Color.Parse("#FFE082")));
            }

            // Круг (сразу показываем центр даже до движения мыши!)
            if (_owner.ActiveTool == SketchTool.Circle && _owner._shapeCenterOrStartMm.HasValue)
            {
                Point c = _owner._shapeCenterOrStartMm.Value;
                Point sc = _owner.MmToScreen(c);
                DrawCrosshair(context, sc);

                double diam = Distance(c, _owner._currentMouseMm) * 2.0;
                if (double.TryParse(_owner._lengthBuffer, NumberStyles.Any, CultureInfo.InvariantCulture, out double td) && td > 0)
                    diam = td;
                double rPx = Math.Max(4, diam * 0.5 * _owner._scale);
                context.DrawEllipse(null, PreviewPen, sc, rPx, rPx);
                context.DrawLine(AxisPen, sc, _owner._currentMouseScreen);
                string txt = string.IsNullOrEmpty(_owner._lengthBuffer)
                    ? $"Ø {diam:0} мм (или введите диаметр + Enter)"
                    : $"⌨ Ø {_owner._lengthBuffer} мм (Enter)";
                DrawBadge(context, new Point(sc.X, sc.Y - rPx - 20), txt,
                    ActiveBadgeBgBrush, ActiveBadgeBorderPen, new SolidColorBrush(Color.Parse("#FFE082")));
            }

            // Эллипс (шаг 2 — вертикальная ось, шаг 3 — горизонтальная ось)
            if (_owner.ActiveTool == SketchTool.Ellipse && _owner._ellipseStep is 1 or 2)
            {
                Point c = _owner._ellipseCenterMm;
                Point sc = _owner.MmToScreen(c);
                DrawCrosshair(context, sc);

                if (_owner._ellipseStep == 1)
                {
                    double fullV = Math.Abs(_owner._currentMouseMm.Y - c.Y) * 2.0;
                    if (double.TryParse(_owner._lengthBuffer, NumberStyles.Any, CultureInfo.InvariantCulture, out double tv) && tv > 0)
                        fullV = tv;
                    double ryPx = Math.Max(6, fullV * 0.5 * _owner._scale);
                    context.DrawLine(PreviewPen, new Point(sc.X, sc.Y - ryPx), new Point(sc.X, sc.Y + ryPx));
                    context.DrawEllipse(null, AxisPen, sc, Math.Max(12, ryPx * 0.5), ryPx);
                    DrawBadge(context, new Point(sc.X, sc.Y - ryPx - 20),
                        $"Вертикальная ось: {(string.IsNullOrEmpty(_owner._lengthBuffer) ? $"{fullV:0}" : _owner._lengthBuffer)} мм",
                        ActiveBadgeBgBrush, ActiveBadgeBorderPen, new SolidColorBrush(Color.Parse("#FFE082")));
                }
                else
                {
                    double fullH = Math.Abs(_owner._currentMouseMm.X - c.X) * 2.0;
                    if (double.TryParse(_owner._lengthBuffer, NumberStyles.Any, CultureInfo.InvariantCulture, out double th) && th > 0)
                        fullH = th;
                    double rxPx = Math.Max(6, fullH * 0.5 * _owner._scale);
                    double ryPx = Math.Max(6, _owner._ellipseRyMm * _owner._scale);
                    context.DrawLine(AxisPen, new Point(sc.X - rxPx, sc.Y), new Point(sc.X + rxPx, sc.Y));
                    context.DrawLine(AxisPen, new Point(sc.X, sc.Y - ryPx), new Point(sc.X, sc.Y + ryPx));
                    context.DrawEllipse(null, PreviewPen, sc, rxPx, ryPx);
                    DrawBadge(context, new Point(sc.X, sc.Y - ryPx - 20),
                        $"Горизонтальная ось: {(string.IsNullOrEmpty(_owner._lengthBuffer) ? $"{fullH:0}" : _owner._lengthBuffer)} мм · Верт: {_owner._ellipseRyMm * 2:0} мм",
                        ActiveBadgeBgBrush, ActiveBadgeBorderPen, new SolidColorBrush(Color.Parse("#FFE082")));
                }
            }
        }

        private static void DrawCrosshair(DrawingContext context, Point scr)
        {
            var fill = new SolidColorBrush(Color.Parse("#FFD54F"));
            context.DrawLine(AxisPen, new Point(scr.X - 18, scr.Y), new Point(scr.X + 18, scr.Y));
            context.DrawLine(AxisPen, new Point(scr.X, scr.Y - 18), new Point(scr.X, scr.Y + 18));
            context.DrawEllipse(fill, NodeBorder, scr, 5, 5);
        }

        private void DrawSegmentOrArc(DrawingContext context, Point p1Mm, Point p2Mm, double bulge, Pen pen)
        {
            if (Math.Abs(bulge) < 1e-5)
            {
                context.DrawLine(pen, _owner.MmToScreen(p1Mm), _owner.MmToScreen(p2Mm));
                return;
            }
            var geo = new StreamGeometry();
            using (var gctx = geo.Open())
            {
                gctx.BeginFigure(_owner.MmToScreen(p1Mm), isFilled: false);
                foreach (var mp in SampleArcIntermediatePoints(p1Mm, p2Mm, bulge, 32))
                    gctx.LineTo(_owner.MmToScreen(mp));
                gctx.LineTo(_owner.MmToScreen(p2Mm));
                gctx.EndFigure(isClosed: false);
            }
            context.DrawGeometry(null, pen, geo);
        }

        private static Rect DrawBadge(DrawingContext context, Point center, string text, IBrush bg, Pen border, IBrush fg)
        {
            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Inter", FontStyle.Normal, FontWeight.SemiBold), 12, fg);
            double px = 8, py = 4;
            var rect = new Rect(center.X - (ft.Width + px * 2) * 0.5, center.Y - (ft.Height + py * 2) * 0.5,
                ft.Width + px * 2, ft.Height + py * 2);
            context.DrawRectangle(bg, border, rect, 6, 6);
            context.DrawText(ft, new Point(rect.X + px, rect.Y + py));
            return rect;
        }

        private void DrawGrid(DrawingContext context, Rect bounds)
        {
            double stepMm = _owner._scale < 0.08 ? 500 : (_owner._scale < 0.18 ? 250 : (_owner._scale > 0.7 ? 50 : 100));
            Point tl = _owner.ScreenToMm(new Point(0, 0));
            Point br = _owner.ScreenToMm(new Point(bounds.Width, bounds.Height));
            double sx0 = Math.Floor(tl.X / stepMm) * stepMm, sx1 = Math.Ceiling(br.X / stepMm) * stepMm;
            double sy0 = Math.Floor(tl.Y / stepMm) * stepMm, sy1 = Math.Ceiling(br.Y / stepMm) * stepMm;
            int max = 250, c = 0;
            for (double x = sx0; x <= sx1 && c++ < max; x += stepMm)
            {
                double px = x * _owner._scale + _owner._panOffset.X;
                context.DrawLine(Math.Abs(x % (stepMm * 5)) < 0.1 ? MajorGridPen : MinorGridPen, new Point(px, 0), new Point(px, bounds.Height));
            }
            c = 0;
            for (double y = sy0; y <= sy1 && c++ < max; y += stepMm)
            {
                double py = y * _owner._scale + _owner._panOffset.Y;
                context.DrawLine(Math.Abs(y % (stepMm * 5)) < 0.1 ? MajorGridPen : MinorGridPen, new Point(0, py), new Point(bounds.Width, py));
            }
        }
    }
}
