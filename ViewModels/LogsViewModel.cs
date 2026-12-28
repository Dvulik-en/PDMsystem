using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using BKMsystem.Models;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

public sealed class LogRoleOption
{
    public string Code { get; set; } = "All";
    public string Title { get; set; } = "Все роли";
    public override string ToString() => Title;
}

public sealed class LogPeriodOption
{
    public string Title { get; set; } = "7 дней";
    public int? Days { get; set; }
    public override string ToString() => Title;
}

public partial class LogsViewModel : ViewModelBase
{
    private readonly UserRole _currentRole;
    private readonly string _currentRoleCode;
    private CancellationTokenSource? _reloadDebounceCts;

    public ObservableCollection<ActivityLogEntry> Entries { get; } = new();
    public ObservableCollection<LogRoleOption> RoleOptions { get; } = new();
    public ObservableCollection<LogPeriodOption> PeriodOptions { get; } = new();

    public bool CanChooseRoleFilter => _currentRole is UserRole.Admin or UserRole.Director;

    public string HeaderTitle => CanChooseRoleFilter
        ? "Журнал действий (все роли)"
        : $"Журнал действий — {UserService.RoleDisplay(_currentRoleCode)}";

    private LogRoleOption? _selectedRoleOption;
    public LogRoleOption? SelectedRoleOption
    {
        get => _selectedRoleOption;
        set
        {
            if (_selectedRoleOption == value) return;
            _selectedRoleOption = value;
            OnPropertyChanged();
            ScheduleReload();
        }
    }

    private LogPeriodOption? _selectedPeriodOption;
    public LogPeriodOption? SelectedPeriodOption
    {
        get => _selectedPeriodOption;
        set
        {
            if (_selectedPeriodOption == value) return;
            _selectedPeriodOption = value;
            OnPropertyChanged();
            ScheduleReload();
        }
    }

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText == value) return;
            _searchText = value;
            OnPropertyChanged();
            ScheduleReload(250);
        }
    }

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); }
    }

    public LogsViewModel()
    {
        _currentRoleCode = !string.IsNullOrWhiteSpace(UserService.CurrentUser?.Role)
            ? UserService.CurrentUser.Role
            : "Technologist";
        _currentRole = UserService.ParseRole(_currentRoleCode);

        RoleOptions.Add(new LogRoleOption { Code = "All", Title = "Все роли" });
        RoleOptions.Add(new LogRoleOption { Code = "Pdo", Title = "ПДО" });
        RoleOptions.Add(new LogRoleOption { Code = "Technologist", Title = "Технолог" });
        RoleOptions.Add(new LogRoleOption { Code = "Accountant", Title = "Учетник" });
        RoleOptions.Add(new LogRoleOption { Code = "Operator", Title = "Оператор плазмы" });
        RoleOptions.Add(new LogRoleOption { Code = "Master", Title = "Мастер" });
        RoleOptions.Add(new LogRoleOption { Code = "Director", Title = "Директор" });
        RoleOptions.Add(new LogRoleOption { Code = "Admin", Title = "Администратор" });

        _selectedRoleOption = CanChooseRoleFilter
            ? RoleOptions[0]
            : RoleOptions.FirstOrDefault(r => string.Equals(r.Code, _currentRoleCode, StringComparison.OrdinalIgnoreCase)) ?? RoleOptions[0];

        PeriodOptions.Add(new LogPeriodOption { Title = "Сегодня", Days = 0 });
        PeriodOptions.Add(new LogPeriodOption { Title = "7 дней", Days = 7 });
        PeriodOptions.Add(new LogPeriodOption { Title = "30 дней", Days = 30 });
        PeriodOptions.Add(new LogPeriodOption { Title = "Все", Days = null });
        _selectedPeriodOption = PeriodOptions[1];

        SubscribeWeakToUpdates(this);
        _ = LoadLogsAsync();
    }

    private static void SubscribeWeakToUpdates(LogsViewModel instance)
    {
        var weak = new WeakReference<LogsViewModel>(instance);
        Action<string>? handler = null;
        handler = tableName =>
        {
            if (!weak.TryGetTarget(out var vm))
            {
                if (handler != null) DatabaseService.OnDatabaseUpdated -= handler;
                return;
            }
            if (tableName.Equals("activity_logs", StringComparison.OrdinalIgnoreCase))
            {
                if (!vm.IsActiveTab)
                {
                    vm._needsRefreshOnActivate = true;
                    return;
                }
                vm.ScheduleReload(200);
            }
        };
        DatabaseService.OnDatabaseUpdated += handler;
    }

    private bool _needsRefreshOnActivate;

    public override void OnTabActivated()
    {
        if (_needsRefreshOnActivate)
        {
            _needsRefreshOnActivate = false;
            ScheduleReload(20);
        }
    }

    private void ScheduleReload(int delayMs = 80)
    {
        _reloadDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _reloadDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, cts.Token);
                if (cts.IsCancellationRequested) return;
                await LoadLogsAsync();
            }
            catch (OperationCanceledException) { }
        });
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadLogsAsync();

    public async Task LoadLogsAsync()
    {
        string? roleFilter = CanChooseRoleFilter
            ? (_selectedRoleOption?.Code == "All" ? null : _selectedRoleOption?.Code)
            : _currentRoleCode;

        DateTime? fromDate = _selectedPeriodOption?.Days switch
        {
            0 => DateTime.Today,
            int d when d > 0 => DateTime.Today.AddDays(-d),
            _ => null
        };

        string q = (SearchText ?? "").Trim();

        var items = await Task.Run(() => AuditLogService.GetLogs(roleFilter, fromDate, q, limit: 400));

        if (Avalonia.Application.Current != null)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Entries.Clear();
                foreach (var e in items) Entries.Add(e);
                StatusText = $"Показано записей: {Entries.Count}";
            });
        }
        else
        {
            Entries.Clear();
            foreach (var e in items) Entries.Add(e);
            StatusText = $"Показано записей: {Entries.Count}";
        }
    }
}
