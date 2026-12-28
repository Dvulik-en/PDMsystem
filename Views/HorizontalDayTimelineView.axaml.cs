using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using BKMsystem.Services;
using BKMsystem.ViewModels;

namespace BKMsystem.Views;

/// <summary>
/// Горизонтальный таймлайн одного дня в стиле видеоредактора (NLE):
/// - линейка времени 08:00–22:00 сверху с адаптивными делениями (1ч / 30м / 15м / 5м);
/// - колесо мыши: горизонтальная прокрутка;
/// - Ctrl или Shift + колесо мыши: плавное масштабирование относительно позиции курсора (без запросов в БД);
/// - drag блока по горизонтали: смена порядка резки;
/// - drag правого края блока: изменение длительности с учётом обеда, смены и нормы трудоёмкости;
/// - drop из правой панели «Не запланировано».
/// </summary>
public partial class HorizontalDayTimelineView : UserControl
{
    private const double MinPph = 60.0;
    private const double MaxPph = 600.0;
    private const double RulerHeight = 34.0;
    private const double TrackTop = 42.0;
    private const double ClipHeight = 158.0;
    private const double CanvasHeightPx = 218.0;
    private const double LeftPad = 14.0;
    private const double RightPad = 24.0;
    private const double TotalHours = PlanScheduleService.Shift2EndHour - PlanScheduleService.DayStartHour; // 14ч

    private static readonly object LunchOverlayTag = new();
    private static readonly object PlayheadTag = new();
    private static readonly object DropIndicatorTag = new();

    private static readonly IBrush RulerBgBrush = new SolidColorBrush(Color.Parse("#191C21"));
    private static readonly IBrush RulerBorderBrush = new SolidColorBrush(Color.Parse("#303640"));
    private static readonly IBrush Shift2BandBrush = new SolidColorBrush(Color.Parse("#1E1A0F"));
    private static readonly IBrush Shift1DividerBrush = new SolidColorBrush(Color.Parse("#FFC107"));
    private static readonly IBrush HourGridLineBrush = new SolidColorBrush(Color.Parse("#2B3038"));
    private static readonly IBrush SubGridLineBrush = new SolidColorBrush(Color.Parse("#1E2228"));
    private static readonly IBrush LunchBgBrush = new SolidColorBrush(Color.Parse("#C826282C"));
    private static readonly IBrush LunchBorderBrush = new SolidColorBrush(Color.Parse("#545B66"));
    private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.Parse("#FF5252"));
    private static readonly IBrush DropIndicatorBrush = new SolidColorBrush(Color.Parse("#00E5FF"));
    private static readonly Cursor ResizeEwCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor MoveCursor = new(StandardCursorType.SizeAll);
    private static readonly Dictionary<string, IBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    private static IBrush GetCachedBrush(string hex)
    {
        if (!BrushCache.TryGetValue(hex, out var b))
        {
            b = new SolidColorBrush(Color.Parse(hex));
            BrushCache[hex] = b;
        }
        return b;
    }

    private DayColumnViewModel? _boundVm;
    private readonly HashSet<int> _selectedTaskIds = new();
    private readonly Dictionary<int, Border> _clipBordersByTaskId = new();

    private double Pph => Math.Clamp(_boundVm?.PixelsPerHour ?? 160.0, MinPph, MaxPph);
    private double HourToX(double hour) => LeftPad + (hour - PlanScheduleService.DayStartHour) * Pph;
    private double TimelineWidthPx => LeftPad + TotalHours * Pph + RightPad;

    // Drag (смена порядка по горизонтали)
    private Border? _dragClip;
    private DayTileViewModel? _dragClipVm;
    private double _dragStartPointerX;
    private double _dragStartLeft;
    private bool _dragMoved;
    private Rectangle? _dropIndicator;

    // Resize (правый край)
    private Border? _resizeClip;
    private DayTileViewModel? _resizeClipVm;
    private TextBlock? _resizeTimeText;
    private double _resizeStartPointerX;
    private double _resizeStartWidth;
    private double? _pendingResizeWorkHours;

    public HorizontalDayTimelineView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Rebuild();

        TimelineScroll.AddHandler(PointerWheelChangedEvent, OnTimelinePointerWheelChanged, RoutingStrategies.Tunnel);

        DragDrop.SetAllowDrop(CardRoot, true);
        CardRoot.AddHandler(DragDrop.DragOverEvent, OnPoolDragOver);
        CardRoot.AddHandler(DragDrop.DropEvent, OnPoolDrop);
    }

    private void OnShift2ToggleClick(object? sender, RoutedEventArgs e)
    {
        _boundVm?.ToggleShift2Requested?.Invoke();
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e) => ApplyZoom(Pph * 1.25, anchorCenter: true);
    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => ApplyZoom(Pph / 1.25, anchorCenter: true);

    private void OnFitClick(object? sender, RoutedEventArgs e)
    {
        double viewportW = TimelineScroll.Bounds.Width;
        if (viewportW < 100) viewportW = 800;
        double fitPph = Math.Clamp((viewportW - LeftPad - RightPad - 10) / TotalHours, MinPph, MaxPph);
        if (_boundVm != null)
        {
            _boundVm.PixelsPerHour = fitPph;
            _boundVm.ZoomChangedRequested?.Invoke(fitPph);
            TimelineScroll.Offset = new Vector(0, 0);
            UpdateZoomLabel();
        }
    }

    private void OnTimelinePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_boundVm == null) return;

        bool isZoom = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (isZoom)
        {
            double delta = Math.Abs(e.Delta.Y) >= Math.Abs(e.Delta.X) ? e.Delta.Y : e.Delta.X;
            if (Math.Abs(delta) < 0.001) return;

            double oldPph = Pph;
            double factor = delta > 0 ? 1.18 : (1.0 / 1.18);
            double newPph = Math.Clamp(oldPph * factor, MinPph, MaxPph);
            if (Math.Abs(newPph - oldPph) < 0.1)
            {
                e.Handled = true;
                return;
            }

            double mouseX = e.GetPosition(TimelineScroll).X;
            double hourAtCursor = (TimelineScroll.Offset.X + mouseX - LeftPad) / oldPph;

            _boundVm.PixelsPerHour = newPph;
            _boundVm.ZoomChangedRequested?.Invoke(newPph);
            UpdateZoomLabel();

            double newOffsetX = Math.Max(0, LeftPad + hourAtCursor * newPph - mouseX);
            TimelineScroll.Offset = new Vector(newOffsetX, 0);
            e.Handled = true;
            return;
        }

        // Обычное колесо мыши — плавный горизонтальный скролл
        double scrollDelta = Math.Abs(e.Delta.Y) >= Math.Abs(e.Delta.X) ? e.Delta.Y : e.Delta.X;
        if (Math.Abs(scrollDelta) > 0.001)
        {
            double maxOffset = Math.Max(0, RootCanvas.Width - TimelineScroll.Bounds.Width);
            double targetX = Math.Clamp(TimelineScroll.Offset.X - scrollDelta * 75.0, 0, maxOffset);
            TimelineScroll.Offset = new Vector(targetX, 0);
            e.Handled = true;
        }
    }

    private void ApplyZoom(double targetPph, bool anchorCenter)
    {
        if (_boundVm == null) return;
        double oldPph = Pph;
        double newPph = Math.Clamp(targetPph, MinPph, MaxPph);
        if (Math.Abs(newPph - oldPph) < 0.1) return;

        double anchorX = anchorCenter ? TimelineScroll.Bounds.Width / 2.0 : 0;
        double hourAtAnchor = (TimelineScroll.Offset.X + anchorX - LeftPad) / oldPph;

        _boundVm.PixelsPerHour = newPph;
        _boundVm.ZoomChangedRequested?.Invoke(newPph);
        UpdateZoomLabel();

        double newOffsetX = Math.Max(0, LeftPad + hourAtAnchor * newPph - anchorX);
        TimelineScroll.Offset = new Vector(newOffsetX, 0);
    }

    private void UpdateZoomLabel()
    {
        ZoomLabel.Text = $"{Math.Round(Pph):0} px/ч";
    }

    private void OnPoolDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DayColumnView.PoolDragFormat) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnPoolDrop(object? sender, DragEventArgs e)
    {
        if (_boundVm == null || !e.Data.Contains(DayColumnView.PoolDragFormat)) return;
        var tag = e.Data.Get(DayColumnView.PoolDragFormat);

        if (tag is PlanPoolLeftoverItem leftover)
        {
            _boundVm.LeftoverDropped?.Invoke(leftover.TaskId);
            e.Handled = true;
            return;
        }

        string orderName = "", productName = "", unitName = "";
        double? targetThickness = null;
        string? targetSteelGrade = null;

        if (tag is PlanPoolSheetItem sheet)
        {
            orderName = sheet.OrderName;
            productName = sheet.ProductName;
            unitName = sheet.UnitName;
            targetThickness = sheet.Thickness;
            targetSteelGrade = sheet.SteelGrade;
        }
        else if (tag is PlanPoolUnitItem unit)
        {
            orderName = unit.OrderName;
            productName = unit.ProductName;
            unitName = unit.UnitName;
        }
        else if (tag is PlanPoolProductGroup product)
        {
            orderName = product.OrderName;
            productName = product.ProductName;
        }

        if (!string.IsNullOrEmpty(orderName))
            _boundVm.PoolItemDropped?.Invoke(orderName, productName, unitName, targetThickness, targetSteelGrade);

        e.Handled = true;
    }

    private void Rebuild()
    {
        RootCanvas.Children.Clear();
        _clipBordersByTaskId.Clear();
        _dropIndicator = null;

        if (_boundVm != null)
        {
            _boundVm.TilesBatchUpdated -= DrawClips;
            _boundVm.LayoutScaleChanged -= Rebuild;
        }

        _boundVm = DataContext as DayColumnViewModel;
        if (_boundVm == null) return;

        _boundVm.TilesBatchUpdated += DrawClips;
        _boundVm.LayoutScaleChanged += Rebuild;

        UpdateZoomLabel();

        RootCanvas.Width = TimelineWidthPx;
        RootCanvas.Height = CanvasHeightPx;

        DrawStaticRulerAndGrid();
        DrawClips();
    }

    private void DrawStaticRulerAndGrid()
    {
        double totalW = TimelineWidthPx;
        double shift2X = HourToX(PlanScheduleService.Shift1EndHour);

        // Фон зоны 2-й смены (17:00–22:00)
        var shift2Band = new Rectangle
        {
            Width = Math.Max(0, totalW - shift2X),
            Height = CanvasHeightPx - RulerHeight,
            Fill = Shift2BandBrush
        };
        Canvas.SetLeft(shift2Band, shift2X);
        Canvas.SetTop(shift2Band, RulerHeight);
        RootCanvas.Children.Add(shift2Band);

        // Подложка линейки времени сверху
        var rulerBg = new Rectangle
        {
            Width = totalW,
            Height = RulerHeight,
            Fill = RulerBgBrush
        };
        Canvas.SetLeft(rulerBg, 0);
        Canvas.SetTop(rulerBg, 0);
        RootCanvas.Children.Add(rulerBg);

        var rulerLine = new Rectangle
        {
            Width = totalW,
            Height = 1,
            Fill = RulerBorderBrush
        };
        Canvas.SetLeft(rulerLine, 0);
        Canvas.SetTop(rulerLine, RulerHeight);
        RootCanvas.Children.Add(rulerLine);

        // Вертикальные деления и подписи
        double pph = Pph;
        for (int hour = (int)PlanScheduleService.DayStartHour; hour <= (int)PlanScheduleService.Shift2EndHour; hour++)
        {
            double x = HourToX(hour);
            bool isShift1End = hour == (int)PlanScheduleService.Shift1EndHour;

            var vLine = new Rectangle
            {
                Width = isShift1End ? 2 : 1,
                Height = CanvasHeightPx - RulerHeight,
                Fill = isShift1End ? Shift1DividerBrush : HourGridLineBrush
            };
            Canvas.SetLeft(vLine, x);
            Canvas.SetTop(vLine, RulerHeight);
            RootCanvas.Children.Add(vLine);

            var tick = new Rectangle
            {
                Width = 1,
                Height = 12,
                Fill = isShift1End ? Shift1DividerBrush : Brushes.Gray
            };
            Canvas.SetLeft(tick, x);
            Canvas.SetTop(tick, RulerHeight - 12);
            RootCanvas.Children.Add(tick);

            var label = new TextBlock
            {
                Text = isShift1End ? $"{hour:00}:00  (2-я смена)" : $"{hour:00}:00",
                FontSize = 11,
                FontWeight = isShift1End ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = isShift1End ? Shift1DividerBrush : GetCachedBrush("#B0BEC5")
            };
            Canvas.SetLeft(label, x + 4);
            Canvas.SetTop(label, 6);
            RootCanvas.Children.Add(label);

            if (hour >= (int)PlanScheduleService.Shift2EndHour) continue;

            // Получасовые деления
            if (pph >= 100)
            {
                double xHalf = HourToX(hour + 0.5);
                var subLine = new Rectangle
                {
                    Width = 1,
                    Height = CanvasHeightPx - RulerHeight,
                    Fill = SubGridLineBrush
                };
                Canvas.SetLeft(subLine, xHalf);
                Canvas.SetTop(subLine, RulerHeight);
                RootCanvas.Children.Add(subLine);

                var halfTick = new Rectangle { Width = 1, Height = 8, Fill = GetCachedBrush("#606773") };
                Canvas.SetLeft(halfTick, xHalf);
                Canvas.SetTop(halfTick, RulerHeight - 8);
                RootCanvas.Children.Add(halfTick);

                var halfLbl = new TextBlock
                {
                    Text = $"{hour:00}:30",
                    FontSize = 9.5,
                    Foreground = GetCachedBrush("#78808C")
                };
                Canvas.SetLeft(halfLbl, xHalf + 3);
                Canvas.SetTop(halfLbl, 10);
                RootCanvas.Children.Add(halfLbl);
            }

            // 15-минутные деления при большом зуме
            if (pph >= 200)
            {
                foreach (var q in new[] { 0.25, 0.75 })
                {
                    double xq = HourToX(hour + q);
                    var qLine = new Rectangle
                    {
                        Width = 1,
                        Height = CanvasHeightPx - RulerHeight,
                        Fill = GetCachedBrush("#171A1F")
                    };
                    Canvas.SetLeft(qLine, xq);
                    Canvas.SetTop(qLine, RulerHeight);
                    RootCanvas.Children.Add(qLine);

                    var qTick = new Rectangle { Width = 1, Height = 6, Fill = GetCachedBrush("#4B525C") };
                    Canvas.SetLeft(qTick, xq);
                    Canvas.SetTop(qTick, RulerHeight - 6);
                    RootCanvas.Children.Add(qTick);

                    if (pph >= 280)
                    {
                        int mins = (int)(q * 60);
                        var qLbl = new TextBlock
                        {
                            Text = $"{hour:00}:{mins:00}",
                            FontSize = 8.5,
                            Foreground = GetCachedBrush("#5F6773")
                        };
                        Canvas.SetLeft(qLbl, xq + 2);
                        Canvas.SetTop(qLbl, 12);
                        RootCanvas.Children.Add(qLbl);
                    }
                }
            }

            // 5-минутные риски на линейке при максимальном зуме
            if (pph >= 380)
            {
                for (int m = 5; m < 60; m += 5)
                {
                    if (m % 15 == 0) continue;
                    double xm = HourToX(hour + m / 60.0);
                    var mTick = new Rectangle { Width = 1, Height = 4, Fill = GetCachedBrush("#3C424B") };
                    Canvas.SetLeft(mTick, xm);
                    Canvas.SetTop(mTick, RulerHeight - 4);
                    RootCanvas.Children.Add(mTick);
                }
            }
        }
    }

    private void DrawClips()
    {
        if (_boundVm == null) return;

        var toRemove = RootCanvas.Children
            .Where(c => c is Control ctrl && (
                ctrl.Tag is DayTileViewModel
                || ReferenceEquals(ctrl.Tag, LunchOverlayTag)
                || ReferenceEquals(ctrl.Tag, PlayheadTag)
                || ReferenceEquals(ctrl.Tag, DropIndicatorTag)))
            .ToList();
        foreach (var c in toRemove) RootCanvas.Children.Remove(c);

        double maxRight = TimelineWidthPx;
        foreach (var tile in _boundVm.Tiles)
        {
            var clip = BuildClipBorder(tile);
            RootCanvas.Children.Add(clip);
            maxRight = Math.Max(maxRight, Canvas.GetLeft(clip) + clip.Width + RightPad);
        }

        // Индикатор вставки при перетаскивании
        _dropIndicator = new Rectangle
        {
            Width = 3,
            Height = ClipHeight + 10,
            Fill = DropIndicatorBrush,
            IsVisible = false,
            IsHitTestVisible = false,
            Tag = DropIndicatorTag,
            ZIndex = 90
        };
        Canvas.SetTop(_dropIndicator, TrackTop - 5);
        RootCanvas.Children.Add(_dropIndicator);

        // Обеденный перерыв поверх клипов
        DrawLunchOverlay();

        // Красная линия текущего времени, если открыт сегодняшний день
        DrawTodayPlayhead();

        RootCanvas.Width = maxRight;
    }

    private void DrawLunchOverlay()
    {
        double lunchX = HourToX(PlanScheduleService.LunchStartHour);
        double lunchW = (PlanScheduleService.LunchEndHour - PlanScheduleService.LunchStartHour) * Pph;

        var lunchBand = new Border
        {
            Width = lunchW,
            Height = CanvasHeightPx - RulerHeight - 2,
            Background = LunchBgBrush,
            BorderBrush = LunchBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Tag = LunchOverlayTag,
            IsHitTestVisible = false,
            ZIndex = 50
        };
        Canvas.SetLeft(lunchBand, lunchX);
        Canvas.SetTop(lunchBand, RulerHeight + 1);
        RootCanvas.Children.Add(lunchBand);

        var lunchLabel = new TextBlock
        {
            Text = Pph >= 95 ? "🍽 ОБЕД\n12:00–13:00" : "ОБЕД",
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = GetCachedBrush("#B0BEC5"),
            Width = lunchW,
            TextAlignment = TextAlignment.Center,
            Tag = LunchOverlayTag,
            IsHitTestVisible = false,
            ZIndex = 51
        };
        Canvas.SetLeft(lunchLabel, lunchX);
        Canvas.SetTop(lunchLabel, TrackTop + ClipHeight / 2.0 - 16);
        RootCanvas.Children.Add(lunchLabel);
    }

    private void DrawTodayPlayhead()
    {
        if (_boundVm == null || _boundVm.Date.Date != DateTime.Today) return;
        double nowHour = DateTime.Now.TimeOfDay.TotalHours;
        if (nowHour < PlanScheduleService.DayStartHour || nowHour > PlanScheduleService.Shift2EndHour) return;

        double px = HourToX(nowHour);
        var line = new Rectangle
        {
            Width = 2,
            Height = CanvasHeightPx,
            Fill = PlayheadBrush,
            IsHitTestVisible = false,
            Tag = PlayheadTag,
            ZIndex = 70
        };
        Canvas.SetLeft(line, px);
        Canvas.SetTop(line, 0);
        RootCanvas.Children.Add(line);

        var pill = new Border
        {
            Background = PlayheadBrush,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 1),
            IsHitTestVisible = false,
            Tag = PlayheadTag,
            ZIndex = 71,
            Child = new TextBlock
            {
                Text = DateTime.Now.ToString("HH:mm"),
                FontSize = 9.5,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White
            }
        };
        Canvas.SetLeft(pill, Math.Max(2, px - 18));
        Canvas.SetTop(pill, 2);
        RootCanvas.Children.Add(pill);
    }

    private Border BuildClipBorder(DayTileViewModel tile)
    {
        double left = HourToX(tile.Start.TimeOfDay.TotalHours);
        double width = Math.Max(28.0, (tile.End - tile.Start).TotalHours * Pph);

        var accentStrip = new Rectangle
        {
            Height = 4,
            Fill = GetCachedBrush(tile.TileBorderColor),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };

        var titleText = new TextBlock
        {
            Text = tile.Title,
            FontSize = width < 85 ? 10 : 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = width < 110 ? 4 : 5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var timeText = new TextBlock
        {
            Text = $"{tile.TimeRangeText} · {tile.DurationText}",
            FontSize = width < 85 ? 9.5 : 11,
            Foreground = GetCachedBrush("#ECEFF1"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var badge = new Border
        {
            Background = GetCachedBrush("#44000000"),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 2),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            IsVisible = width >= 62,
            Child = timeText
        };

        var body = new Grid
        {
            RowDefinitions = new RowDefinitions("*, Auto"),
            Margin = new Thickness(width < 60 ? 4 : 9, 10, 12, 8)
        };
        Grid.SetRow(titleText, 0);
        Grid.SetRow(badge, 1);
        body.Children.Add(titleText);
        body.Children.Add(badge);

        // Правый край — ручка изменения длительности (горизонтальный resize)
        var gripIndicator = new Rectangle
        {
            Width = 2,
            Height = 32,
            Fill = GetCachedBrush("#66FFFFFF"),
            RadiusX = 1,
            RadiusY = 1,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var grip = new Border
        {
            Width = 10,
            Background = GetCachedBrush("#22FFFFFF"),
            Cursor = ResizeEwCursor,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            Child = gripIndicator
        };

        var root = new Grid();
        root.Children.Add(accentStrip);
        root.Children.Add(body);
        root.Children.Add(grip);

        var manualCutItem = new MenuItem { Header = "✂ Вырезано без УП (на согласование мастеру)" };
        manualCutItem.Click += (_, _) => _boundVm?.RequestManualCutRequested?.Invoke(tile.TaskId);
        var removeItem = new MenuItem { Header = "🗑 Убрать с этого дня (вернуть в план)" };
        removeItem.Click += (_, _) => _boundVm?.RemoveFromDayRequested?.Invoke(tile.TaskId);
        var removeSelectedItem = new MenuItem();
        removeSelectedItem.Click += (_, _) =>
        {
            if (_boundVm == null) return;
            var ids = _selectedTaskIds.Count > 0 ? _selectedTaskIds.ToList() : new List<int> { tile.TaskId };
            _selectedTaskIds.Clear();
            _boundVm.RemoveManyFromDayRequested?.Invoke(ids);
        };

        var contextMenu = new ContextMenu();
        contextMenu.Opening += (_, _) =>
        {
            bool showBatch = _selectedTaskIds.Count > 1 && _selectedTaskIds.Contains(tile.TaskId);
            if (showBatch)
            {
                removeSelectedItem.Header = $"🗑 Убрать выбранные ({_selectedTaskIds.Count} шт.) с этого дня";
                contextMenu.ItemsSource = new[] { removeSelectedItem, manualCutItem, removeItem };
            }
            else
            {
                contextMenu.ItemsSource = new[] { manualCutItem, removeItem };
            }
        };

        bool isSelected = _selectedTaskIds.Contains(tile.TaskId);
        var border = new Border
        {
            Width = width,
            Height = ClipHeight,
            Background = isSelected ? GetCachedBrush("#5A4100") : GetCachedBrush(tile.TileBackground),
            BorderBrush = isSelected ? GetCachedBrush("#FFEA00") : GetCachedBrush(tile.TileBorderColor),
            BorderThickness = new Thickness(isSelected ? 3 : 1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Tag = tile,
            Child = root,
            Cursor = MoveCursor,
            ContextMenu = contextMenu,
            ZIndex = 10
        };
        _clipBordersByTaskId[tile.TaskId] = border;
        Canvas.SetLeft(border, left);
        Canvas.SetTop(border, TrackTop);

        ToolTip.SetTip(border, $"{tile.Title}\n{tile.TimeRangeText} · {tile.DurationText}");

        grip.PointerPressed += (_, e) => Grip_PointerPressed(e, border, tile, grip, timeText);
        grip.PointerMoved += Grip_PointerMoved;
        grip.PointerReleased += Grip_PointerReleased;

        border.PointerPressed += (_, e) => Clip_PointerPressed(e, border, tile);
        border.PointerMoved += Clip_PointerMoved;
        border.PointerReleased += Clip_PointerReleased;

        return border;
    }

    // ------------------------------------------------------------------
    // Горизонтальный drag-перенос (смена порядка резки)
    // ------------------------------------------------------------------
    private void UpdateSelectionVisuals()
    {
        foreach (var kv in _clipBordersByTaskId)
        {
            if (kv.Value.Tag is not DayTileViewModel t) continue;
            bool sel = _selectedTaskIds.Contains(kv.Key);
            kv.Value.Background = sel ? GetCachedBrush("#5A4100") : GetCachedBrush(t.TileBackground);
            kv.Value.BorderBrush = sel ? GetCachedBrush("#FFEA00") : GetCachedBrush(t.TileBorderColor);
            kv.Value.BorderThickness = new Thickness(sel ? 3 : 1);
        }
    }

    private void Clip_PointerPressed(PointerPressedEventArgs e, Border border, DayTileViewModel tile)
    {
        if (e.GetCurrentPoint(border).Properties.IsRightButtonPressed)
        {
            if (!_selectedTaskIds.Contains(tile.TaskId))
            {
                _selectedTaskIds.Clear();
                _selectedTaskIds.Add(tile.TaskId);
                UpdateSelectionVisuals();
            }
            return;
        }
        if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;

        // Ctrl+ЛКМ — множественный выбор плиток в развёрнутом дне
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (!_selectedTaskIds.Remove(tile.TaskId))
                _selectedTaskIds.Add(tile.TaskId);
            UpdateSelectionVisuals();
            e.Handled = true;
            return;
        }

        if (_selectedTaskIds.Count > 0 && !_selectedTaskIds.Contains(tile.TaskId))
        {
            _selectedTaskIds.Clear();
            UpdateSelectionVisuals();
        }

        _dragClip = border;
        _dragClipVm = tile;
        _dragStartPointerX = e.GetPosition(RootCanvas).X;
        _dragStartLeft = Canvas.GetLeft(border);
        _dragMoved = false;
        border.ZIndex = 100;
        border.Opacity = 0.9;
        e.Pointer.Capture(border);
        e.Handled = true;
    }

    private void Clip_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragClip == null) return;
        double x = e.GetPosition(RootCanvas).X;
        double dx = x - _dragStartPointerX;
        if (!_dragMoved && Math.Abs(dx) > 4) _dragMoved = true;

        double newLeft = Math.Max(LeftPad, Math.Min(_dragStartLeft + dx, RootCanvas.Width - _dragClip.Width));
        Canvas.SetLeft(_dragClip, newLeft);

        if (_dragMoved && _dropIndicator != null)
        {
            double center = newLeft + _dragClip.Width / 2.0;
            var otherClips = RootCanvas.Children.OfType<Border>()
                .Where(b => b.Tag is DayTileViewModel && b != _dragClip)
                .OrderBy(Canvas.GetLeft)
                .ToList();

            double indicatorX = LeftPad;
            if (otherClips.Count > 0)
            {
                var before = otherClips.LastOrDefault(b => Canvas.GetLeft(b) + b.Width / 2.0 < center);
                indicatorX = before == null
                    ? Canvas.GetLeft(otherClips[0]) - 2
                    : Canvas.GetLeft(before) + before.Width + 1;
            }
            Canvas.SetLeft(_dropIndicator, Math.Max(2, indicatorX));
            _dropIndicator.IsVisible = true;
        }
    }

    private void Clip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragClip == null || _boundVm == null) { _dragClip = null; return; }
        bool moved = _dragMoved;
        _dragClip.ZIndex = 10;
        _dragClip.Opacity = 1.0;
        if (_dropIndicator != null) _dropIndicator.IsVisible = false;
        e.Pointer.Capture(null);

        if (!moved)
        {
            Canvas.SetLeft(_dragClip, _dragStartLeft);
            _dragClip = null;
            _dragClipVm = null;
            return;
        }

        var orderedIds = RootCanvas.Children.OfType<Border>()
            .Where(b => b.Tag is DayTileViewModel)
            .OrderBy(b => Canvas.GetLeft(b) + b.Width / 2.0)
            .Select(b => ((DayTileViewModel)b.Tag!).TaskId)
            .ToList();

        _dragClip = null;
        _dragClipVm = null;
        _dragMoved = false;

        _boundVm.ReorderRequested?.Invoke(orderedIds);
    }

    // ------------------------------------------------------------------
    // Горизонтальный resize за правый край
    // ------------------------------------------------------------------
    private void Grip_PointerPressed(PointerPressedEventArgs e, Border clip, DayTileViewModel tile, Border grip, TextBlock timeText)
    {
        if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
        _resizeClip = clip;
        _resizeClipVm = tile;
        _resizeTimeText = timeText;
        _resizeStartPointerX = e.GetPosition(RootCanvas).X;
        _resizeStartWidth = clip.Width;
        _pendingResizeWorkHours = null;
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void Grip_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_resizeClip == null || _resizeClipVm == null || _boundVm == null) return;
        double dx = e.GetPosition(RootCanvas).X - _resizeStartPointerX;
        double candidateWidthPx = Math.Max(20.0, _resizeStartWidth + dx);

        var candidateEnd = _resizeClipVm.Start.AddHours(candidateWidthPx / Pph);
        double candidateWorkHours = PlanScheduleService.WallClockSpanToWorkHours(_resizeClipVm.Start, candidateEnd);

        double capacityHours = _boundVm.Shift2Enabled
            ? PlanScheduleService.TotalCapacityHours
            : PlanScheduleService.Shift1CapacityHours;
        double occupiedOtherHours = _boundVm.Tiles
            .Where(t => t.TaskId != _resizeClipVm.TaskId)
            .Sum(t => t.Duration.TotalHours);
        double maxByDay = Math.Max(0, capacityHours - occupiedOtherHours);
        double maxAllowed = Math.Min(maxByDay, _resizeClipVm.MaxTotalNormHours);

        double finalWorkHours = Math.Max(0.05, Math.Min(candidateWorkHours, maxAllowed));
        _pendingResizeWorkHours = finalWorkHours;

        var finalEnd = PlanScheduleService.AddWorkTime(_resizeClipVm.Start, TimeSpan.FromHours(finalWorkHours));
        double finalWidthPx = Math.Max(28.0, (finalEnd - _resizeClipVm.Start).TotalHours * Pph);

        _resizeClip.Width = finalWidthPx;
        if (_resizeTimeText != null)
            _resizeTimeText.Text = $"{_resizeClipVm.Start:HH:mm}–{finalEnd:HH:mm} · {PlanScheduleService.FormatHours(finalWorkHours)}";
    }

    private void Grip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizeClip == null || _resizeClipVm == null || _boundVm == null)
        {
            _resizeClip = null;
            _resizeClipVm = null;
            return;
        }

        e.Pointer.Capture(null);
        double newHours = _pendingResizeWorkHours ?? (_resizeClip.Width / Pph);
        var newDuration = TimeSpan.FromHours(Math.Max(0.05, newHours));
        int taskId = _resizeClipVm.TaskId;

        _resizeClip = null;
        _resizeClipVm = null;
        _resizeTimeText = null;
        _pendingResizeWorkHours = null;

        _boundVm.ResizeRequested?.Invoke(taskId, newDuration);
    }
}
