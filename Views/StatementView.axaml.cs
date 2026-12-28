using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using BKMsystem.Models;
using BKMsystem.Services;

namespace BKMsystem.Views;

public partial class StatementView : UserControl
{
    private readonly DatabaseService _dbService = new();
    private readonly DxfStorageService _dxfStorageService = new();

    public List<StatementItem> RootNodes { get; private set; } = new();

    private readonly Action<string> _dbUpdateHandler;
    private System.Threading.CancellationTokenSource? _reloadDebounceCts;
    private int _loadVersion;

    public StatementView()
    {
        InitializeComponent();
        DataContext = this;
        _dbUpdateHandler = OnDbUpdated;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnAttachedToVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        DatabaseService.OnDatabaseUpdated -= _dbUpdateHandler;
        DatabaseService.OnDatabaseUpdated += _dbUpdateHandler;
        LoadDataFromDatabase();
    }

    private void OnDetachedFromVisualTree(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        _reloadDebounceCts?.Cancel();
        DatabaseService.OnDatabaseUpdated -= _dbUpdateHandler;
    }

    private void OnDbUpdated(string tableName)
    {
        if (tableName.Equals("details", StringComparison.OrdinalIgnoreCase) ||
            tableName.Equals("unitlabornorms", StringComparison.OrdinalIgnoreCase))
        {
            _reloadDebounceCts?.Cancel();
            var cts = new System.Threading.CancellationTokenSource();
            _reloadDebounceCts = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(300, cts.Token);
                    if (cts.IsCancellationRequested) return;
                    Avalonia.Threading.Dispatcher.UIThread.Post(LoadDataFromDatabase);
                }
                catch (OperationCanceledException) { }
            });
        }
    }

    private async void LoadDataFromDatabase()
    {
        int version = System.Threading.Interlocked.Increment(ref _loadVersion);
        try
        {
            var treeData = await Task.Run(() =>
            {
                _dbService.InitializeDatabase();
                return _dbService.GetStatementTreeFromDb();
            });

            if (version != System.Threading.Volatile.Read(ref _loadVersion))
                return;

            RootNodes = treeData;
            Tree.ItemsSource = RootNodes;
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
        catch
        {
            // не роняем UI при фоновой ошибке загрузки ведомости
        }
    }

    private async void OnTreeVievDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is TreeView treeView && treeView.SelectedItem is StatementItem selectedItem)
        {
            if (selectedItem.IsGroup || selectedItem.DetailData == null)
                return;

            Cursor = new Cursor(StandardCursorType.Wait);

            try
            {
                // Поиск DXF в фоновом потоке
                string? dxfPath = await Task.Run(() =>
                    _dxfStorageService.FindDxfPath(selectedItem.DetailData, selectedItem.ProductGroupName ?? "")
                );

                if (!string.IsNullOrEmpty(dxfPath) && File.Exists(dxfPath))
                {
                    var parentWindow = TopLevel.GetTopLevel(this) as Window;
                    var viewerWindow = new DxfViewerWindow(dxfPath);

                    if (parentWindow != null)
                    {
                        viewerWindow.Show(parentWindow);
                    }
                    else
                    {
                        viewerWindow.Show();
                    }
                }
            }
            finally
            {
                Cursor = Cursor.Default;
            }
        }
    }
}
