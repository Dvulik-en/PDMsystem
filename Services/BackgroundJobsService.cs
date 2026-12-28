using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using BKMsystem.Models;
using BKMsystem.ViewModels;

namespace BKMsystem.Services;

/// <summary>
/// Глобальный менеджер длительных фоновых задач (синхронизация DXF, парсинг ведомостей),
/// живущий всё время работы приложения независимо от переключения вкладок.
/// </summary>
public sealed class BackgroundJobsService : ViewModelBase
{
    public static BackgroundJobsService Instance { get; } = new();

    private readonly ExcelParserService _parserService = new();
    private readonly DatabaseService _dbService = new();
    private CancellationTokenSource? _dxfSyncCts;

    // --- DXF Sync ---
    private bool _isDxfSyncRunning;
    public bool IsDxfSyncRunning
    {
        get => _isDxfSyncRunning;
        private set
        {
            if (_isDxfSyncRunning == value) return;
            _isDxfSyncRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotDxfSyncRunning));
            RaiseActiveJobChanged();
        }
    }
    public bool IsNotDxfSyncRunning => !_isDxfSyncRunning;

    private double _dxfSyncProgress;
    public double DxfSyncProgress
    {
        get => _dxfSyncProgress;
        private set
        {
            if (Math.Abs(_dxfSyncProgress - value) < 0.05) return;
            _dxfSyncProgress = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveJobProgress));
        }
    }

    private string _dxfSyncStatusText = "";
    public string DxfSyncStatusText
    {
        get => _dxfSyncStatusText;
        private set
        {
            if (_dxfSyncStatusText == value) return;
            _dxfSyncStatusText = value;
            OnPropertyChanged();
            RaiseActiveJobChanged();
        }
    }

    private string _dxfStatsText = "Загрузка статистики...";
    public string DxfStatsText
    {
        get => _dxfStatsText;
        private set
        {
            if (_dxfStatsText == value) return;
            _dxfStatsText = value;
            OnPropertyChanged();
        }
    }

    private bool _isDxfClearing;
    public bool IsDxfClearing
    {
        get => _isDxfClearing;
        private set
        {
            if (_isDxfClearing == value) return;
            _isDxfClearing = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotDxfClearing));
        }
    }
    public bool IsNotDxfClearing => !_isDxfClearing;

    // --- BOM Folder Parsing ---
    private bool _isBomParseRunning;
    public bool IsBomParseRunning
    {
        get => _isBomParseRunning;
        private set
        {
            if (_isBomParseRunning == value) return;
            _isBomParseRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotBomParseRunning));
            RaiseActiveJobChanged();
        }
    }
    public bool IsNotBomParseRunning => !_isBomParseRunning;

    private double _bomParseProgress;
    public double BomParseProgress
    {
        get => _bomParseProgress;
        private set
        {
            if (Math.Abs(_bomParseProgress - value) < 0.05) return;
            _bomParseProgress = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveJobProgress));
        }
    }

    private string _bomParseStatusText = "";
    public string BomParseStatusText
    {
        get => _bomParseStatusText;
        set
        {
            if (_bomParseStatusText == value) return;
            _bomParseStatusText = value;
            OnPropertyChanged();
            RaiseActiveJobChanged();
        }
    }

    // --- Резервное копирование и ротация БД ---
    private bool _isBackupRunning;
    public bool IsBackupRunning
    {
        get => _isBackupRunning;
        private set
        {
            if (_isBackupRunning == value) return;
            _isBackupRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotBackupRunning));
            RaiseActiveJobChanged();
        }
    }
    public bool IsNotBackupRunning => !_isBackupRunning;

    private string _backupStatusText = "";
    public string BackupStatusText
    {
        get => _backupStatusText;
        private set
        {
            if (_backupStatusText == value) return;
            _backupStatusText = value;
            OnPropertyChanged();
            RaiseActiveJobChanged();
        }
    }

    private string _backupLastSummary = "Загрузка...";
    public string BackupLastSummary
    {
        get => _backupLastSummary;
        private set
        {
            if (_backupLastSummary == value) return;
            _backupLastSummary = value;
            OnPropertyChanged();
        }
    }

    // --- Глобальная строка в шапке окна ---
    public bool HasActiveJob => IsDxfSyncRunning || IsBomParseRunning || IsBackupRunning;

    public double ActiveJobProgress => IsDxfSyncRunning
        ? DxfSyncProgress
        : (IsBomParseRunning ? BomParseProgress : (IsBackupRunning ? 50 : 0));

    public string ActiveJobText
    {
        get
        {
            if (IsDxfSyncRunning && IsBomParseRunning)
                return $"🔄 DXF {DxfSyncProgress:0}% · 📄 Ведомости {BomParseProgress:0}%";
            if (IsDxfSyncRunning)
                return string.IsNullOrWhiteSpace(DxfSyncStatusText) ? "🔄 Синхронизация DXF..." : $"🔄 {DxfSyncStatusText}";
            if (IsBomParseRunning)
                return string.IsNullOrWhiteSpace(BomParseStatusText) ? "📄 Импорт ведомостей..." : $"📄 {BomParseStatusText}";
            if (IsBackupRunning)
                return "💾 Резервное копирование БД...";
            return "";
        }
    }

    private BackgroundJobsService()
    {
        OfflineSyncService.OnSyncMessage += msg =>
        {
            Dispatcher.UIThread.Post(() => BomParseStatusText = msg);
        };
    }

    private void RaiseActiveJobChanged()
    {
        OnPropertyChanged(nameof(HasActiveJob));
        OnPropertyChanged(nameof(ActiveJobText));
        OnPropertyChanged(nameof(ActiveJobProgress));
    }

    public void RefreshDxfStatsAsync()
    {
        _ = Task.Run(() =>
        {
            var (count, bytes, lastUtc) = DxfLibraryService.GetStats();
            double mb = bytes / (1024.0 * 1024.0);
            string lastText = lastUtc.HasValue
                ? lastUtc.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
                : "ещё не синхронизировано";
            Dispatcher.UIThread.Post(() =>
            {
                DxfStatsText = $"В базе DXF: {count} файлов ({mb:F1} МБ) · Последнее обновление: {lastText}";
            });
        });
    }

    public void RefreshBackupInfoAsync()
    {
        _ = Task.Run(() =>
        {
            string summary = DatabaseMaintenanceService.GetLastBackupSummary();
            Dispatcher.UIThread.Post(() => BackupLastSummary = $"Последний бэкап: {summary}");
        });
    }

    public void StartBackup(string folder)
    {
        if (IsBackupRunning) return;
        IsBackupRunning = true;
        BackupStatusText = "Создание резервной копии PostgreSQL...";

        _ = Task.Run(async () =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(folder))
                    DatabaseMaintenanceService.SetConfiguredBackupFolder(folder);
                var (ok, msg, _) = await DatabaseMaintenanceService.RunBackupAsync(folder);
                Dispatcher.UIThread.Post(() =>
                {
                    BackupStatusText = ok ? msg : "⛔ " + msg;
                    RefreshBackupInfoAsync();
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => BackupStatusText = "⛔ Ошибка бэкапа: " + ex.Message);
            }
            finally
            {
                Dispatcher.UIThread.Post(() => IsBackupRunning = false);
            }
        });
    }

    public void StartRetentionCleanup(int keepDays = 90)
    {
        if (IsBackupRunning) return;
        IsBackupRunning = true;
        BackupStatusText = $"Удаление уведомлений и логов старше {keepDays} дн...";

        _ = Task.Run(async () =>
        {
            try
            {
                var (delNotif, delLogs) = await DatabaseMaintenanceService.RunRetentionCleanupAsync(keepDays);
                Dispatcher.UIThread.Post(() =>
                {
                    BackupStatusText = $"✔ Очистка завершена (старше {keepDays} дн.): удалено уведомлений — {delNotif}, записей журнала — {delLogs}.";
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => BackupStatusText = "⛔ Ошибка очистки: " + ex.Message);
            }
            finally
            {
                Dispatcher.UIThread.Post(() => IsBackupRunning = false);
            }
        });
    }

    public void StartDxfSync(string folder, bool removeDeleted)
    {
        if (IsDxfSyncRunning) return;
        if (string.IsNullOrWhiteSpace(folder))
        {
            DxfSyncStatusText = "Укажите корневую папку с DXF.";
            return;
        }

        _dxfSyncCts?.Cancel();
        _dxfSyncCts = new CancellationTokenSource();
        var ct = _dxfSyncCts.Token;

        IsDxfSyncRunning = true;
        DxfSyncProgress = 0;
        DxfSyncStatusText = $"Сканирование DXF в {folder}...";

        var progress = new Progress<DxfSyncProgress>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (p.Total > 0)
                    DxfSyncProgress = (double)p.Scanned / p.Total * 100.0;
                DxfSyncStatusText = $"DXF {p.Scanned}/{p.Total} · +{p.Added} новых, ↻{p.Updated} обн., ={p.Unchanged} без изм. · {p.CurrentFile}";
            });
        });

        _ = Task.Run(async () =>
        {
            try
            {
                var res = await DxfLibraryService.SyncFolderAsync(folder, removeDeleted, progress, ct);
                Dispatcher.UIThread.Post(() =>
                {
                    DxfSyncProgress = 100;
                    DxfSyncStatusText = $"✔ Готово! Добавлено: {res.Added}, обновлено: {res.Updated}, без изменений: {res.Unchanged}, удалено: {res.Removed}, ошибок: {res.Errors}. Всего в базе: {res.TotalInDb}.";
                    RefreshDxfStatsAsync();
                });
            }
            catch (OperationCanceledException)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    DxfSyncStatusText = "Синхронизация остановлена пользователем (уже загруженные файлы сохранены).";
                    RefreshDxfStatsAsync();
                });
            }
            catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
                Dispatcher.UIThread.Post(() =>
                {
                    DxfSyncStatusText = $"⚠ Сервер ({DatabaseService.ServerHostName}) недоступен — синхронизация прервана. Повторите позже или сообщите {DatabaseService.AdminContactInfo}.";
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    DxfSyncStatusText = "⛔ Ошибка синхронизации DXF: " + ex.Message;
                });
            }
            finally
            {
                Dispatcher.UIThread.Post(() => IsDxfSyncRunning = false);
            }
        });
    }

    public void CancelDxfSync() => _dxfSyncCts?.Cancel();

    public void StartClearDxfLibrary()
    {
        if (IsDxfClearing || IsDxfSyncRunning) return;
        IsDxfClearing = true;
        DxfSyncStatusText = "Очистка базы DXF...";
        _ = Task.Run(() =>
        {
            try
            {
                DxfLibraryService.ClearLibrary();
                Dispatcher.UIThread.Post(() =>
                {
                    DxfSyncStatusText = "✔ База DXF очищена.";
                    RefreshDxfStatsAsync();
                });
            }
            catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
                Dispatcher.UIThread.Post(() =>
                {
                    DxfSyncStatusText = $"⚠ Сервер ({DatabaseService.ServerHostName}) недоступен — очистка не выполнена.";
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    DxfSyncStatusText = "⛔ Ошибка очистки базы DXF: " + ex.Message;
                });
            }
            finally
            {
                Dispatcher.UIThread.Post(() => IsDxfClearing = false);
            }
        });
    }

    public void StartBomParse(string folderPath)
    {
        if (IsBomParseRunning || string.IsNullOrWhiteSpace(folderPath)) return;
        BomWatchService.RegisterWatchedFolder(folderPath);

        IsBomParseRunning = true;
        BomParseProgress = 0;
        BomParseStatusText = "Сканирование файлов ведомостей...";

        var progress = new Progress<ProgressReport>(report =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (report.Total > 0)
                    BomParseProgress = (double)report.Current / report.Total * 100.0;
                BomParseStatusText = $"Обработка: {report.CurrentFileName} ({report.Current}/{report.Total})";
            });
        });

        _ = Task.Run(() =>
        {
            try
            {
                _dbService.InitializeDatabase();
                var treeData = _parserService.BuildStatementTree(folderPath, progress);

                Dispatcher.UIThread.Post(() => BomParseStatusText = "Сохранение ведомостей в базу данных...");

                var ordersToClear = new List<string>();
                var rows = new List<DetailRowDto>();
                var laborNorms = new List<UnitLaborNormDto>();
                CollectRows(treeData, "", "", "", ordersToClear, rows, laborNorms);

                if (rows.Count == 0)
                {
                    Dispatcher.UIThread.Post(() => BomParseStatusText = "В выбранной папке не найдено деталей плазменной резки.");
                    return;
                }

                bool savedOnline = _dbService.ReplaceStatement(ordersToClear, rows, laborNorms);
                AuditLogService.Log("Настройки", "Импорт ведомостей",
                    $"Папок: {ordersToClear.Count}, сборочных единиц: {laborNorms.Count}, позиций: {rows.Count}");
                NotificationService.Publish(
                    new[] { "Pdo", "Technologist", "Admin" },
                    "Ведомость",
                    "Загружена новая ведомость",
                    $"Заказов: {ordersToClear.Count} ({string.Join(", ", ordersToClear.Take(3))}{(ordersToClear.Count > 3 ? "…" : "")}), сборочных единиц: {laborNorms.Count}, деталей: {rows.Count}",
                    navigatePage: "Plan",
                    severity: "Info");

                Dispatcher.UIThread.Post(() =>
                {
                    BomParseProgress = 100;
                    BomParseStatusText = savedOnline
                        ? $"✔ Загружено: папок {ordersToClear.Count}, сборочных единиц {laborNorms.Count}, позиций деталей {rows.Count}."
                        : "Нет связи с сервером. Данные сохранены локально и будут автоматически отправлены при появлении сети.";
                });
            }
            catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
                Dispatcher.UIThread.Post(() =>
                {
                    BomParseStatusText = $"⚠ Сервер ({DatabaseService.ServerHostName}) недоступен — не удалось загрузить ведомости.";
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    BomParseStatusText = "⛔ Ошибка парсинга ведомостей: " + ex.Message;
                });
            }
            finally
            {
                Dispatcher.UIThread.Post(() => IsBomParseRunning = false);
            }
        });
    }

    private static void CollectRows(
        IEnumerable<StatementItem> items,
        string currentOrder, string currentProduct, string currentUnit,
        List<string> ordersToClear, List<DetailRowDto> rows, List<UnitLaborNormDto> laborNorms)
    {
        foreach (var item in items)
        {
            string order = !string.IsNullOrWhiteSpace(item.OrderName)
                ? BomCodeNormalizer.CleanHierarchyKey(item.OrderName)
                : currentOrder;
            string product = !string.IsNullOrWhiteSpace(item.ProductName)
                ? BomCodeNormalizer.CleanHierarchyKey(item.ProductName)
                : currentProduct;
            string unit = !string.IsNullOrWhiteSpace(item.UnitName)
                ? BomCodeNormalizer.CleanHierarchyKey(item.UnitName)
                : currentUnit;

            if (item.IsGroup)
            {
                if (!string.IsNullOrWhiteSpace(order) &&
                    string.IsNullOrWhiteSpace(item.ProductName) &&
                    string.IsNullOrWhiteSpace(item.UnitName))
                {
                    if (!ordersToClear.Contains(order))
                        ordersToClear.Add(order);
                }
                else if (!string.IsNullOrWhiteSpace(unit) && item.PlasmaCuttingTime.HasValue)
                {
                    laborNorms.Add(new UnitLaborNormDto
                    {
                        OrderName = order,
                        ProductName = product,
                        UnitName = unit,
                        PlasmaCuttingSeconds = item.PlasmaCuttingTime.Value.TotalSeconds
                    });
                }
            }

            if (!item.IsGroup && item.DetailData != null)
            {
                rows.Add(new DetailRowDto
                {
                    Detail = item.DetailData,
                    OrderName = order,
                    ProductName = product,
                    UnitName = unit
                });
            }

            if (item.Children.Count > 0)
            {
                CollectRows(item.Children, order, product, unit, ordersToClear, rows, laborNorms);
            }
        }
    }
}
