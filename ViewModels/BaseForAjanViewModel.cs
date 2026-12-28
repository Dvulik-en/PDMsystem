using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using BKMsystem.Models;
using BKMsystem.Services;
using BKMsystem.Views;

namespace BKMsystem.ViewModels;

/// <summary>
/// Вкладка "База": архив выполненных карт раскроя.
/// Технолог может вернуть карту во вкладку "Раскрои" (повторный рез) —
/// кнопка "Вернуть в работу" меняет статус обратно на "Новый".
/// </summary>
public partial class BaseForAjanViewModel : ViewModelBase, IDisposable
{
    private readonly NestingRepository _repo = new();
    private readonly UserService _userService = new();
    public bool CanDelete => _userService.CanDeleteData;

    public ObservableCollection<NestingTreeNode> Tree { get; } = new();

    private NestingTreeNode? _selectedNode;
    public NestingTreeNode? SelectedNode
    {
        get => _selectedNode;
        set { _selectedNode = value; OnPropertyChanged(); }
    }

    private string _statusMessage = "";
    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    private readonly Action<string> _dbUpdateHandler;
    private System.Threading.CancellationTokenSource? _refreshDebounceCts;
    private int _refreshVersion;
    private bool _disposed;

    public BaseForAjanViewModel()
    {
        _repo.EnsureTables();
        _ = RefreshAsync();

        _dbUpdateHandler = tableName =>
        {
            if (_disposed) return;
            if (tableName.Equals("cutting_sheets", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleDebouncedRefresh(300);
            }
        };
        DatabaseService.OnDatabaseUpdated += _dbUpdateHandler;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshDebounceCts?.Cancel();
        DatabaseService.OnDatabaseUpdated -= _dbUpdateHandler;
    }

    private void ScheduleDebouncedRefresh(int delayMs)
    {
        _refreshDebounceCts?.Cancel();
        var cts = new System.Threading.CancellationTokenSource();
        _refreshDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, cts.Token);
                if (cts.IsCancellationRequested || _disposed) return;
                await RefreshAsync();
            }
            catch (OperationCanceledException) { }
        });
    }

    [RelayCommand]
    private void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_disposed) return;
        int version = System.Threading.Interlocked.Increment(ref _refreshVersion);
        var fresh = await Task.Run(() => _repo.GetSheetsTree("done", includeExcel: true));

        if (_disposed || version != System.Threading.Volatile.Read(ref _refreshVersion))
            return;

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed || version != System.Threading.Volatile.Read(ref _refreshVersion))
                return;

            var expandedKeys = CaptureExpandedKeys(Tree);
            Tree.Clear();
            foreach (var node in fresh)
                Tree.Add(node);
            RestoreExpandedKeys(Tree, expandedKeys);
        });
    }

    /// <summary>Собирает ключи развёрнутых узлов дерева — чтобы восстановить их после
    /// перестроения (Tree.Clear()/Add() создаёт новые объекты, и без этого дерево
    /// каждый раз сворачивалось бы обратно).</summary>
    private static HashSet<string> CaptureExpandedKeys(IEnumerable<NestingTreeNode> nodes)
    {
        var keys = new HashSet<string>();
        void Walk(IEnumerable<NestingTreeNode> level, string parentPath)
        {
            foreach (var n in level)
            {
                string path = parentPath + "/" + n.NodeType + ":" + n.Title;
                if (n.IsExpanded) keys.Add(path);
                if (n.Children.Count > 0) Walk(n.Children, path);
            }
        }
        Walk(nodes, "");
        return keys;
    }

    private static void RestoreExpandedKeys(IEnumerable<NestingTreeNode> nodes, HashSet<string> expandedKeys)
    {
        void Walk(IEnumerable<NestingTreeNode> level, string parentPath)
        {
            foreach (var n in level)
            {
                string path = parentPath + "/" + n.NodeType + ":" + n.Title;
                if (expandedKeys.Contains(path)) n.IsExpanded = true;
                if (n.Children.Count > 0) Walk(n.Children, path);
            }
        }
        Walk(nodes, "");
    }

    /// <summary>Вернуть карту из архива во вкладку "Раскрои" для повторного реза.</summary>
    [RelayCommand]
    private void ReturnToWork()
    {
        int sheetId = SelectedNode?.SheetId ?? 0;
        if (sheetId <= 0)
        {
            StatusMessage = "Сначала выберите карту раскроя в дереве.";
            return;
        }

        bool online = _repo.SetStatusSafe(sheetId, "Новый");
        AuditLogService.Log("База", "Возврат карты в работу", $"Карта: {SelectedNode?.SheetName} (ID {sheetId})");
        StatusMessage = online
            ? $"Карта {SelectedNode?.SheetName} возвращена во вкладку «Раскрои»."
            : "Нет связи: статус сохранён локально и отправится при появлении сети.";
        Refresh();
    }

    /// <summary>Выгрузить файлы карты из архива (канонические имена AJAN).</summary>
    [RelayCommand]
    private async Task ExportAsync()
    {
        int sheetId = SelectedNode?.SheetId ?? 0;
        if (sheetId <= 0)
        {
            StatusMessage = "Сначала выберите карту раскроя в дереве.";
            return;
        }

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow == null)
            return;

        var folders = await desktop.MainWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите папку / флешку для выгрузки"
        });
        if (folders.Count == 0) return;

        try
        {
            int files = await Task.Run(() => _repo.ExportSheet(sheetId, folders[0].Path.LocalPath));
            StatusMessage = $"Выгружено файлов: {files} (имена канонические, напр. {SelectedNode?.SheetName}.MPG).";
        }
        catch (Exception ex)
        {
            StatusMessage = "Ошибка выгрузки: " + ex.Message;
        }
    }
    [RelayCommand]
    private async Task DeleteSheetAsync()
    {
        int sheetId = SelectedNode?.SheetId ?? 0;
        if (sheetId <= 0)
        {
            StatusMessage = "Сначала выберите карту раскроя в дереве.";
            return;
        }

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow == null)
            return;

        bool confirmed = await ConfirmDialog.Show(desktop.MainWindow,
            $"Удалить карту «{SelectedNode?.SheetName}» безвозвратно? Это действие нельзя отменить.");
        if (!confirmed) return;

        bool ok = _repo.DeleteSheetSafe(sheetId);
        if (ok) AuditLogService.Log("База", "Удаление карты", $"Карта: {SelectedNode?.SheetName} (ID {sheetId})");
        StatusMessage = ok
            ? $"Карта {SelectedNode?.SheetName} удалена."
            : "Нет связи с сервером — удаление невозможно офлайн.";
        Refresh();
    }

    [RelayCommand]
    private async Task PrintSheetsAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow == null)
            return;

        var pdfEntries = new List<(NestingTreeNode Node, string ContextPath)>();
        void CollectPdfs(IEnumerable<NestingTreeNode> nodes, string ctx)
        {
            foreach (var n in nodes)
            {
                string nextCtx = string.IsNullOrEmpty(ctx) ? n.Title : (n.NodeType is "Order" or "Product" or "MaterialFolder" ? $"{ctx} / {n.Title}" : ctx);
                if (n.NodeType == "Pdf" && n.FileId > 0)
                    pdfEntries.Add((n, ctx));
                else if (n.Children.Count > 0)
                    CollectPdfs(n.Children, nextCtx);
            }
        }
        CollectPdfs(Tree, "");

        if (pdfEntries.Count == 0)
        {
            StatusMessage = "В архиве нет PDF-отчётов для печати.";
            return;
        }

        var preferredIds = new HashSet<int>();
        if (SelectedNode != null)
        {
            void CollectSelected(NestingTreeNode node)
            {
                if (node.NodeType == "Pdf" && node.FileId > 0) preferredIds.Add(node.FileId);
                foreach (var c in node.Children) CollectSelected(c);
            }
            CollectSelected(SelectedNode);
        }

        StatusMessage = "Подготовка листов PDF к печати...";
        var printItems = await Task.Run(() =>
        {
            var list = new List<PrintableSheetItem>();
            foreach (var (node, ctx) in pdfEntries)
            {
                var file = _repo.GetFile(node.FileId);
                if (file == null || file.Value.Data.Length == 0) continue;
                int pages = Math.Max(1, PdfPrintService.GetPdfPageCount(file.Value.Data));
                for (int p = 0; p < pages; p++)
                {
                    list.Add(new PrintableSheetItem
                    {
                        FileId = node.FileId,
                        DocumentName = $"{node.SheetName} ({file.Value.FileName})",
                        Title = pages > 1 ? $"{node.SheetName} — лист {p + 1} из {pages}" : $"{node.SheetName} — {file.Value.FileName}",
                        Subtitle = ctx,
                        PageIndex = p,
                        PdfBytes = file.Value.Data,
                        IsSelected = preferredIds.Contains(node.FileId)
                    });
                }
            }
            return list;
        });

        if (printItems.Count == 0)
        {
            StatusMessage = "Не удалось загрузить PDF-файлы из базы.";
            return;
        }

        if (!printItems.Any(i => i.IsSelected))
            printItems[0].IsSelected = true;

        var dialog = new PrintSheetsDialog(printItems);
        var result = await dialog.ShowDialog<PrintSheetsDialogResult?>(desktop.MainWindow);
        if (result == null) return;

        var jobs = result.SelectedItems
            .GroupBy(i => i.FileId)
            .Select(g => new PdfPrintJob(
                g.First().DocumentName,
                g.First().PdfBytes,
                g.Select(x => x.PageIndex).Distinct().OrderBy(x => x).ToList()))
            .ToList();

        try
        {
            int totalPrinted = await Task.Run(() => PdfPrintService.PrintBatch(jobs, result.PrinterName, result.Copies));
            AuditLogService.Log("База", "Печать PDF", $"Принтер: {result.PrinterName}, страниц: {totalPrinted}, копий: {result.Copies}");
            StatusMessage = $"✔ Отправлено на печать: {totalPrinted} стр. (принтер «{result.PrinterName}»).";
        }
        catch (Exception ex)
        {
            StatusMessage = "⛔ Ошибка печати: " + ex.Message;
        }
    }

}
