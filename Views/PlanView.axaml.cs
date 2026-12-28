using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BKMsystem.Models;
using BKMsystem.Services;
using BKMsystem.ViewModels;

namespace BKMsystem.Views;

public partial class PlanView : UserControl
{
    private const double DragStartThresholdPx = 6.0;

    private Control? _pendingDragControl;
    private object? _pendingDragTag;
    private Point _pendingDragStartPoint;
    private bool _isDraggingPoolTile;

    public PlanView()
    {
        InitializeComponent();

        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        // При каждом входе на вкладку "План" обновляем иерархию и таймлайн в фоне без блокировки UI,
        // чтобы изменения после очистки БД или загрузки новых ведомостей отображались гарантированно.
        if (DataContext is PlanViewModel vm)
        {
            _ = vm.RefreshAllAsync(reloadHierarchy: true);
        }
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        ClearPendingPoolDrag();
    }

    private async void OnRefreshBomsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlanViewModel vm) return;
        vm.ManualCutStatusText = "Проверка отслеживаемых папок ведомостей...";
        var res = await BomWatchService.CheckForUpdatesAsync(triggerReparse: true);
        vm.ManualCutStatusText = res.Summary;
    }

    private void OnAddClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm)
        {
            vm.AddToPlan();
        }
    }

    /// <summary>ПКМ на узле дерева → "Резать также на следующий день". DataContext пункта
    /// меню наследуется от TextBlock строки — это тот же PlanTreeNode, что стоит в дереве.</summary>
    private void OnAddDayClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: PlanTreeNode node } && DataContext is PlanViewModel vm)
        {
            vm.AddNextDayToSplit(node.TaskId);
        }
    }

    private void OnRemoveDayClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: PlanTreeNode node } && DataContext is PlanViewModel vm)
        {
            vm.RemoveLastDayFromSplit(node.TaskId);
        }
    }

    private async void OnRequestManualCutTreeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: PlanTreeNode node } && DataContext is PlanViewModel vm && node.TaskId > 0)
        {
            var (confirmed, _) = await ShowManualCutConfirmDialogAsync(node.Title, showComment: false);
            if (confirmed)
                vm.SubmitManualCutRequestForTask(node.TaskId);
        }
    }

    private async void OnRequestManualCutUnitClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: PlanPoolUnitItem unit } && DataContext is PlanViewModel vm)
        {
            string label = $"{unit.OrderName} / {unit.ProductName} / {unit.UnitName}";
            var (confirmed, comment) = await ShowManualCutConfirmDialogAsync(label, showComment: true);
            if (confirmed)
            {
                vm.SubmitManualCutRequestForPoolItem(unit.OrderName, unit.ProductName, unit.UnitName, null, null, comment);
            }
        }
    }

    private async void OnRequestManualCutSheetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: PlanPoolSheetItem sheet } && DataContext is PlanViewModel vm)
        {
            string label = $"{sheet.OrderName} / {sheet.ProductName} / {sheet.UnitName} ({sheet.DisplayLabel})";
            var (confirmed, comment) = await ShowManualCutConfirmDialogAsync(label, showComment: true);
            if (confirmed)
            {
                vm.SubmitManualCutRequestForPoolItem(
                    sheet.OrderName,
                    sheet.ProductName,
                    sheet.UnitName,
                    sheet.Thickness > 0 ? sheet.Thickness : null,
                    sheet.SteelGrade,
                    comment);
            }
        }
    }

    private async System.Threading.Tasks.Task<(bool Confirmed, string Comment)> ShowManualCutConfirmDialogAsync(string itemLabel, bool showComment)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return (true, "");

        bool confirmed = false;
        var commentBox = new TextBox
        {
            Watermark = "Комментарий (напр. вырезано по старой УП со склада)",
            IsVisible = showComment
        };

        var dlg = new Window
        {
            Title = "Подтверждение отправки мастеру",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1B1D22"))
        };

        var cancelBtn = new Button
        {
            Content = "Отмена",
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#2D323A")),
            Foreground = Avalonia.Media.Brushes.White,
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(6)
        };
        cancelBtn.Click += (_, _) => dlg.Close();

        var confirmBtn = new Button
        {
            Content = "Отправить мастеру",
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#2E5A44")),
            Foreground = Avalonia.Media.Brushes.White,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(6)
        };
        confirmBtn.Click += (_, _) =>
        {
            confirmed = true;
            dlg.Close();
        };

        dlg.Content = new Border
        {
            Padding = new Thickness(18),
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Отправить заявку «Вырезано без УП» мастеру?",
                        FontSize = 15,
                        FontWeight = Avalonia.Media.FontWeight.SemiBold,
                        Foreground = Avalonia.Media.Brushes.White,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = itemLabel,
                        FontSize = 12.5,
                        Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#CFD6DF")),
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = "После подтверждения мастером позиция будет убрана из плана.",
                        FontSize = 11.5,
                        Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#8B949E")),
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    commentBox,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelBtn, confirmBtn }
                    }
                }
            }
        };

        await dlg.ShowDialog(owner);
        return (confirmed, commentBox.Text ?? "");
    }

    private void OnToggleManualCutClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.ToggleManualCutForm();
    }

    private void OnSubmitManualCutClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.SubmitManualCutRequestFromSelection();
    }

    private void OnOpenSingleDayClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.OpenSingleDayForCurrentPlannedDate();
    }

    private void OnExitSingleDayClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.ExitSingleDayMode();
    }

    private void OnSingleDayZoom90Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.SetSingleDayZoom(90);
    }

    private void OnSingleDayZoom120Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.SetSingleDayZoom(120);
    }

    private void OnSingleDayZoom160Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.SetSingleDayZoom(160);
    }

    // ------------------------------------------------------------------
    // Правая панель "плиток" (Заказ/Изделие/Узел) — плавный старт перетаскивания
    // только после сдвига мыши на DragStartThresholdPx (6px), чтобы обычный клик/скролл
    // не блокировал OLE-цикл сообщений Windows. Клик без перетаскивания по заголовку
    // ведомости удобно сворачивает/разворачивает её сборочные единицы.
    // ------------------------------------------------------------------
    private void OnPoolTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (sender is Control control && control.Tag != null)
        {
            _pendingDragControl = control;
            _pendingDragTag = control.Tag;
            _pendingDragStartPoint = e.GetPosition(this);
            _isDraggingPoolTile = false;
        }
    }

    private async void OnPoolTilePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pendingDragControl == null || _pendingDragTag == null || _isDraggingPoolTile)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ClearPendingPoolDrag();
            return;
        }

        var currentPos = e.GetPosition(this);
        double dx = currentPos.X - _pendingDragStartPoint.X;
        double dy = currentPos.Y - _pendingDragStartPoint.Y;
        if ((dx * dx + dy * dy) < (DragStartThresholdPx * DragStartThresholdPx))
            return;

        var tagToDrag = _pendingDragTag;
        _isDraggingPoolTile = true;
        ClearPendingPoolDrag();

        var data = new DataObject();
        data.Set(DayColumnView.PoolDragFormat, tagToDrag);
        await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
    }

    private void OnPoolTilePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var clickedTag = _pendingDragTag;
        bool wasDragging = _isDraggingPoolTile;
        ClearPendingPoolDrag();

        // Короткий клик без перетаскивания по ведомости или сборочной единице — разворачивает/сворачивает вложенные элементы
        if (!wasDragging)
        {
            if (clickedTag is PlanPoolProductGroup pg)
            {
                pg.IsExpanded = !pg.IsExpanded;
            }
            else if (clickedTag is PlanPoolUnitItem unit && unit.HasSheets)
            {
                unit.IsExpanded = !unit.IsExpanded;
            }
        }
    }

    private void ClearPendingPoolDrag()
    {
        _pendingDragControl = null;
        _pendingDragTag = null;
        _isDraggingPoolTile = false;
    }

    // ------------------------------------------------------------------
    // Листание видимого окна дат календаря — не привязано к "сегодня", чтобы
    // можно было вернуться к прошедшим дням (напр. незакрытая вовремя задача ПДО).
    // ------------------------------------------------------------------
    private void OnTimelineBackClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.TimelineShiftBack();
    }

    private void OnTimelineForwardClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.TimelineShiftForward();
    }

    private void OnTimelineTodayClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.TimelineJumpToToday();
    }

    // ------------------------------------------------------------------
    // Срочная дорезка: выбор найденной детали из списка результатов поиска.
    // ------------------------------------------------------------------
    private void OnUrgentPartPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { Tag: DetailSearchResult part } && DataContext is PlanViewModel vm)
        {
            vm.SelectedUrgentPart = part;
        }
    }

    private void OnUrgentPartClearClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.SelectedUrgentPart = null;
    }

    private void OnAddUrgentRecutClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.AddUrgentRecut();
    }

    private void OnToggleOrderInspectorClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlanViewModel vm) vm.ToggleOrderInspector();
    }

    private void OnOrderInspectorSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is TreeView { SelectedItem: StatementItem item } && DataContext is PlanViewModel vm)
        {
            vm.SelectNodeFromOrderBrowser(item);
        }
    }
}

public sealed class PlanDateConverter : IValueConverter
{
    public static readonly PlanDateConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is DateTimeOffset dto) return dto.Date;
        if (value is DateTime dt) return dt.Date;
        return DateTime.Today;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is DateTime dt) return new DateTimeOffset(dt.Date);
        if (value is DateTimeOffset dto) return dto;
        return DateTimeOffset.Now;
    }
}
