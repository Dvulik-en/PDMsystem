using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

public class SettingsViewModel : ViewModelBase
{
    private readonly NestingRepository _nestingRepo = new();

    public BackgroundJobsService Jobs => BackgroundJobsService.Instance;

    private string _dxfSourceFolder;
    public string DxfSourceFolder
    {
        get => _dxfSourceFolder;
        set
        {
            if (_dxfSourceFolder == value) return;
            _dxfSourceFolder = value;
            OnPropertyChanged();
        }
    }

    private bool _removeDeletedDxf = true;
    public bool RemoveDeletedDxf
    {
        get => _removeDeletedDxf;
        set
        {
            if (_removeDeletedDxf == value) return;
            _removeDeletedDxf = value;
            OnPropertyChanged();
        }
    }

    private string _backupFolder;
    public string BackupFolder
    {
        get => _backupFolder;
        set
        {
            if (_backupFolder == value) return;
            _backupFolder = value;
            OnPropertyChanged();
        }
    }

    private bool _autoBackupEnabled;
    public bool AutoBackupEnabled
    {
        get => _autoBackupEnabled;
        set
        {
            if (_autoBackupEnabled == value) return;
            _autoBackupEnabled = value;
            OnPropertyChanged();
            DatabaseMaintenanceService.SetAutoBackupEnabled(value);
        }
    }

    private string _pgDumpInfoText = "";
    public string PgDumpInfoText
    {
        get => _pgDumpInfoText;
        private set
        {
            if (_pgDumpInfoText == value) return;
            _pgDumpInfoText = value;
            OnPropertyChanged();
        }
    }

    private string _slotsInfoText = "Загрузка...";
    public string SlotsInfoText
    {
        get => _slotsInfoText;
        private set
        {
            if (_slotsInfoText == value) return;
            _slotsInfoText = value;
            OnPropertyChanged();
        }
    }

    // --- Централизованное обновление программы (Admin) ---
    public string CurrentVersionText => $"Текущая версия: {AppUpdateService.CurrentVersion}";

    private string _latestVersionText = "Проверка...";
    public string LatestVersionText
    {
        get => _latestVersionText;
        private set { if (_latestVersionText != value) { _latestVersionText = value; OnPropertyChanged(); } }
    }

    private string _newVersionInput = SuggestNextVersion(AppUpdateService.CurrentVersion);
    public string NewVersionInput
    {
        get => _newVersionInput;
        set { if (_newVersionInput != value) { _newVersionInput = value; OnPropertyChanged(); } }
    }

    private string _releaseNotesInput = "";
    public string ReleaseNotesInput
    {
        get => _releaseNotesInput;
        set { if (_releaseNotesInput != value) { _releaseNotesInput = value; OnPropertyChanged(); } }
    }

    private string _updateStatusText = "";
    public string UpdateStatusText
    {
        get => _updateStatusText;
        set { if (_updateStatusText != value) { _updateStatusText = value; OnPropertyChanged(); } }
    }

    private bool _isPublishing;
    public bool IsPublishing
    {
        get => _isPublishing;
        private set
        {
            if (_isPublishing == value) return;
            _isPublishing = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotPublishing));
        }
    }
    public bool IsNotPublishing => !_isPublishing;

    private static string SuggestNextVersion(string current)
    {
        if (System.Version.TryParse(current, out var v))
            return $"{v.Major}.{v.Minor}.{System.Math.Max(0, v.Build) + 1}";
        return "1.0.2";
    }

    public SettingsViewModel()
    {
        _dxfSourceFolder = DxfLibraryService.GetConfiguredSourceFolder();
        _backupFolder = DatabaseMaintenanceService.GetConfiguredBackupFolder();
        _autoBackupEnabled = DatabaseMaintenanceService.GetAutoBackupEnabled();

        string? pgDump = DatabaseMaintenanceService.FindPgDumpPath();
        _pgDumpInfoText = pgDump != null
            ? $"pg_dump найден: {pgDump}"
            : "⚠ pg_dump.exe не найден на этом ПК (авто-бэкап запустится на ПК с установленным PostgreSQL).";

        Jobs.RefreshDxfStatsAsync();
        Jobs.RefreshBackupInfoAsync();
        RefreshSlotsAsync();
        _ = RefreshUpdateInfoAsync();
    }

    public async Task RefreshUpdateInfoAsync()
    {
        var latest = await Task.Run(AppUpdateService.GetLatestUpdate);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (latest == null)
            {
                LatestVersionText = "В базе пока нет опубликованных обновлений.";
            }
            else
            {
                LatestVersionText = $"Последняя в базе: v{latest.Version} ({latest.SizeText}, {latest.PublishedAt:dd.MM.yyyy HH:mm})";
                if (AppUpdateService.IsNewerAvailable(latest))
                    NewVersionInput = SuggestNextVersion(latest.Version);
            }
        });
    }

    public async Task PublishCurrentPatchAsync()
    {
        if (IsPublishing) return;
        IsPublishing = true;
        UpdateStatusText = "Упаковка и загрузка обновления в PostgreSQL...";
        try
        {
            var (ok, msg) = await Task.Run(() =>
                AppUpdateService.PublishCurrentAppPatch(NewVersionInput, ReleaseNotesInput));
            UpdateStatusText = msg;
            if (ok)
            {
                ReleaseNotesInput = "";
                await RefreshUpdateInfoAsync();
            }
        }
        finally
        {
            IsPublishing = false;
        }
    }

    public async Task PublishZipAsync(string zipPath)
    {
        if (IsPublishing) return;
        IsPublishing = true;
        UpdateStatusText = "Загрузка .zip обновления в PostgreSQL...";
        try
        {
            var (ok, msg) = await Task.Run(() =>
                AppUpdateService.PublishZipFile(NewVersionInput, ReleaseNotesInput, zipPath));
            UpdateStatusText = msg;
            if (ok)
            {
                ReleaseNotesInput = "";
                await RefreshUpdateInfoAsync();
            }
        }
        finally
        {
            IsPublishing = false;
        }
    }

    public void RefreshSlotsAsync()
    {
        _ = Task.Run(() =>
        {
            var slots = _nestingRepo.GetAllThicknessSlots();
            string text = slots.Count == 0
                ? "Слоты ещё не использовались — следующая загрузка начнётся с SL01."
                : string.Join("   |   ", slots.Select(s => $"{s.Prefix} → SL{s.NextSlot:D2}"));
            Dispatcher.UIThread.Post(() => SlotsInfoText = text);
        });
    }

    public void ResetSlots()
    {
        _nestingRepo.ResetAllThicknessSlotsToOne();
        AuditLogService.Log("Настройки", "Сброс слотов УП", "Все счётчики SL сброшены на SL01");
        RefreshSlotsAsync();
        Jobs.BomParseStatusText = "✔ Все счётчики слотов УП сброшены на SL01.";
    }
}
