using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BKMsystem.Models;
using BKMsystem.Services;
using BKMsystem.ViewModels;

namespace BKMsystem.Views;

public partial class StockView : UserControl
{
    public StockView()
    {
        InitializeComponent();

        SketchCanvas.GeometryChanged += SyncMetricsFromCanvas;
        SketchCanvas.ToolHintChanged += hint =>
        {
            if (ToolHintText != null) ToolHintText.Text = hint;
        };
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is StockViewModel vm)
        {
            SketchCanvas.ThicknessMm = vm.ThicknessMm;
            vm.ThicknessChanged -= OnVmThicknessChanged;
            vm.ThicknessChanged += OnVmThicknessChanged;
            SyncMetricsFromCanvas();
        }
    }

    private void OnVmThicknessChanged(double newThickness)
    {
        SketchCanvas.ThicknessMm = newThickness;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DatabaseService.OnDatabaseUpdated -= HandleDatabaseUpdated;
        DatabaseService.OnDatabaseUpdated += HandleDatabaseUpdated;
        if (DataContext is StockViewModel vm)
            _ = vm.ReloadCatalogAsync();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DatabaseService.OnDatabaseUpdated -= HandleDatabaseUpdated;
    }

    private void HandleDatabaseUpdated(string tableName)
    {
        if (tableName.Equals("stock_remnants", StringComparison.OrdinalIgnoreCase))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (DataContext is StockViewModel vm)
                    _ = vm.ReloadCatalogAsync();
            });
        }
    }

    private void SyncMetricsFromCanvas()
    {
        if (DataContext is not StockViewModel vm) return;
        var (w, h, area, weight, closed) = SketchCanvas.ComputeMetrics();
        vm.UpdateLiveMetrics(w, h, area, weight, closed, SketchCanvas.HasSelfIntersection);
    }

    private void OnCadToolChanged(object? sender, RoutedEventArgs e)
    {
        if (SketchCanvas == null) return;

        if (ToolLineRadio?.IsChecked == true)
            SketchCanvas.ActiveTool = SketchTool.Line;
        else if (ToolArcRadio?.IsChecked == true)
            SketchCanvas.ActiveTool = SketchTool.Arc;
        else if (ToolRectRadio?.IsChecked == true)
            SketchCanvas.ActiveTool = SketchTool.Rectangle;
        else if (ToolCircleRadio?.IsChecked == true)
            SketchCanvas.ActiveTool = SketchTool.Circle;
        else if (ToolEllipseRadio?.IsChecked == true)
            SketchCanvas.ActiveTool = SketchTool.Ellipse;
        else if (ToolSelectRadio?.IsChecked == true)
            SketchCanvas.ActiveTool = SketchTool.Select;

        SketchCanvas.Focus();
    }

    private void OnFlipArcClick(object? sender, RoutedEventArgs e) => SketchCanvas.FlipArcDirection();

    private void OnInsertRectangleClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is StockViewModel vm)
        {
            SketchCanvas.LoadRectangleTemplate(vm.QuickRectWidth, vm.QuickRectHeight);
            SketchCanvas.Focus();
        }
    }

    private void OnInsertLShapeClick(object? sender, RoutedEventArgs e)
    {
        SketchCanvas.LoadLShapeTemplate(2000, 1500, 900, 700);
        SketchCanvas.Focus();
    }

    private void OnInsertUShapeClick(object? sender, RoutedEventArgs e)
    {
        SketchCanvas.LoadUShapeTemplate(2000, 1200, 800, 600);
        SketchCanvas.Focus();
    }

    private void OnInsertTShapeClick(object? sender, RoutedEventArgs e)
    {
        SketchCanvas.LoadTShapeTemplate(2000, 500, 700, 900);
        SketchCanvas.Focus();
    }

    private void OnInsertChamferedClick(object? sender, RoutedEventArgs e)
    {
        SketchCanvas.LoadChamferedTemplate(1800, 1200, 500);
        SketchCanvas.Focus();
    }

    private void OnInsertStripClick(object? sender, RoutedEventArgs e)
    {
        SketchCanvas.LoadRectangleTemplate(2500, 300);
        SketchCanvas.Focus();
    }

    private void OnLoadFrequentPresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FrequentRemnantPreset preset } && DataContext is StockViewModel vm)
        {
            var payload = StockRepository.DeserializeGeometry(preset.GeometryJson);
            if (!string.IsNullOrWhiteSpace(preset.SteelGrade))
                vm.SteelGrade = preset.SteelGrade;
            if (preset.ThicknessMm > 0)
                vm.ThicknessMm = preset.ThicknessMm;
            SketchCanvas.LoadGeometry(payload, pushUndo: true, fitView: true);
            vm.StatusMessage = $"Загружен частый шаблон: {preset.Label}";
            SketchCanvas.Focus();
        }
    }

    private void OnToggleGuideClick(object? sender, RoutedEventArgs e)
    {
        if (GuidePanel != null)
            GuidePanel.IsVisible = !GuidePanel.IsVisible;
    }

    private void OnAutoCloseClick(object? sender, RoutedEventArgs e) => SketchCanvas.AutoCloseContour();
    private void OnUndoClick(object? sender, RoutedEventArgs e) => SketchCanvas.Undo();
    private void OnRedoClick(object? sender, RoutedEventArgs e) => SketchCanvas.Redo();
    private void OnFitViewClick(object? sender, RoutedEventArgs e) => SketchCanvas.FitToView();
    private void OnClearSketchClick(object? sender, RoutedEventArgs e)
    {
        SketchCanvas.ClearCanvas();
        SketchCanvas.Focus();
    }

    private void OnNewCleanCardClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is StockViewModel vm)
        {
            vm.PrepareNewCard();
            SketchCanvas.ClearCanvas();
        }
    }

    private async void OnSaveRemnantClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not StockViewModel vm) return;
        var geo = SketchCanvas.ExportGeometry();
        await vm.SaveCurrentRemnantAsync(geo);
    }

    private async void OnExportDxfClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not StockViewModel vm) return;
        var geo = SketchCanvas.ExportGeometry();
        if (geo.Points.Count < 2 || geo.Edges.Count == 0)
        {
            vm.StatusMessage = "⚠ На холсте ещё нет контура для выгрузки в DXF.";
            return;
        }
        await PromptAndExportDxfAsync(vm, geo, string.IsNullOrWhiteSpace(vm.Code) ? "Деловой_остаток" : vm.Code);
    }

    private void OnLoadRemnantCardClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: StockRemnantItem item } && DataContext is StockViewModel vm)
        {
            var payload = vm.LoadRemnantIntoEditor(item);
            SketchCanvas.LoadGeometry(payload, pushUndo: true, fitView: true);
        }
    }

    private async void OnExportCardDxfClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: StockRemnantItem item } && DataContext is StockViewModel vm)
        {
            var payload = StockRepository.DeserializeGeometry(item.GeometryJson);
            await PromptAndExportDxfAsync(vm, payload, item.Code);
        }
    }

    private async void OnReserveRemnantClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: StockRemnantItem item } && DataContext is StockViewModel vm)
        {
            string next = item.Status == "В резерве" ? "Доступен" : "В резерве";
            await vm.SetItemStatusAsync(item, next);
        }
    }

    private async void OnWriteOffRemnantClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: StockRemnantItem item } && DataContext is StockViewModel vm)
        {
            string next = item.Status == "Списан" ? "Доступен" : "Списан";
            await vm.SetItemStatusAsync(item, next);
        }
    }

    private async void OnDeleteRemnantClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: StockRemnantItem item } && DataContext is StockViewModel vm)
        {
            await vm.DeleteItemAsync(item);
        }
    }

    private async Task PromptAndExportDxfAsync(StockViewModel vm, RemnantGeometryPayload payload, string defaultName)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider == null) return;

        string safeFile = $"{defaultName.Trim()}.dxf";
        foreach (char c in Path.GetInvalidFileNameChars())
            safeFile = safeFile.Replace(c, '_');

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Сохранить контур делового остатка в DXF",
            SuggestedFileName = safeFile,
            DefaultExtension = "dxf",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Чертёж DXF (*.dxf)") { Patterns = new[] { "*.dxf" } }
            }
        });

        if (file == null) return;

        try
        {
            string outPath = file.Path.LocalPath;
            StockRepository.ExportToDxf(payload, outPath);
            vm.StatusMessage = $"✅ DXF делового остатка сохранён: {outPath}";
        }
        catch (Exception ex)
        {
            vm.StatusMessage = $"⛔ Ошибка сохранения DXF: {ex.Message}";
        }
    }
}
