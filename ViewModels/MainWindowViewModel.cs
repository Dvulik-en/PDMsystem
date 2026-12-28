using Avalonia;
using BKMsystem.Models;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, System.IDisposable
{
    private string _currentPageTitle = "Панель";
    private string _userName = "";
    private string _userRole = "";
    private bool _isSidebarCollapsed;
    private double _sidebarWidth = 220;
    private Thickness _sidebarPadding = new Thickness(15);

    public string UserName
    {
        get => _userName;
        set { _userName = value; OnPropertyChanged(); }
    }
    public string UserRole
    {
        get => _userRole;
        set { _userRole = value; OnPropertyChanged(); }
    }
    public string CurrentPageTitle
    {
        get => _currentPageTitle;
        set { _currentPageTitle = value; OnPropertyChanged(); }
    }
    public bool IsSidebarCollapsed
    {
        get => _isSidebarCollapsed;
        set { _isSidebarCollapsed = value; OnPropertyChanged(); }
    }
    public double SidebarWidth
    {
        get => _sidebarWidth;
        set { _sidebarWidth = value; OnPropertyChanged(); }
    }
    public Thickness SidebarPadding
    {
        get => _sidebarPadding;
        set { _sidebarPadding = value; OnPropertyChanged(); }
    }

    // --- Видимость пунктов меню по роли вошедшего пользователя ---
    public bool ShowDashboard => _userService.CanSeeDashBoard;
    public bool ShowPlan => _userService.CanManagePlan;
    public bool ShowNesting => _userService.CanOperatePlasma;
    public bool ShowNestingManage => _userService.CanManageNesting;
    public bool ShowStatement => _userService.CanManageStatement;
    public bool ShowStock => _userService.CanManageStock;
    public bool ShowBaseForAjan => _userService.CanSeeBaseForAjan;
    public bool ShowSettings => _userService.CanSeeSettings;
    public bool ShowMaster => _userService.CanSeeMasterPage;
    public bool ShowMetrics => _userService.CanSeeMetrics;
    public bool ShowLogs => _userService.CanSeeLogs;
    public bool ShowUsers => _userService.CanManageUsers;

    // Ленивая инициализация вкладок — при старте создаётся только стартовая вкладка текущей роли,
    // а остальные загружаются при первом переходе на них (ускоряет старт и не шлёт десятки фоновых SQL-запросов).
    private ViewModelBase? _dashboardPage;
    private ViewModelBase? _masterPage;
    private ViewModelBase? _metricsPage;
    private ViewModelBase? _stockPage;
    private ViewModelBase? _nestingPage;
    private ViewModelBase? _planPage;
    private ViewModelBase? _settingsPage;
    private ViewModelBase? _baseForAjanPage;
    private ViewModelBase? _statementPage;
    private ViewModelBase? _nestingTehnologistManagePage;
    private ViewModelBase? _logsPage;
    private ViewModelBase? _usersPage;

    public ViewModelBase DashboardPage => _dashboardPage ??= new DashboardViewModel();
    public ViewModelBase MasterPage => _masterPage ??= new MasterViewModel();
    public ViewModelBase MetricsPage => _metricsPage ??= new MetricsViewModel();
    public ViewModelBase StockPage => _stockPage ??= new StockViewModel();
    public ViewModelBase NestingPage => _nestingPage ??= new NestingViewModel();
    public ViewModelBase PlanPage => _planPage ??= new PlanViewModel();
    public ViewModelBase SettingsPage => _settingsPage ??= new SettingsViewModel();
    public ViewModelBase BaseForAjanPage => _baseForAjanPage ??= new BaseForAjanViewModel();
    public ViewModelBase StatementPage => _statementPage ??= new StatementViewModel();
    public ViewModelBase NestingTehnologistManagePage => _nestingTehnologistManagePage ??= new NestingTehnologistManageViewModel();
    public ViewModelBase LogsPage => _logsPage ??= new LogsViewModel();
    public ViewModelBase UsersPage => _usersPage ??= new UsersViewModel();

    private readonly UserService _userService;
    private ViewModelBase _currentPage = null!;

    public ViewModelBase CurrentPage
    {
        get => _currentPage;
        set
        {
            if (ReferenceEquals(_currentPage, value)) return;
            var previous = _currentPage;
            if (previous != null)
            {
                previous.IsActiveTab = false;
                previous.OnTabDeactivated();
            }
            _currentPage = value;
            if (_currentPage != null)
            {
                _currentPage.IsActiveTab = true;
                _currentPage.OnTabActivated();
            }
            OnPropertyChanged();
        }
    }

    public BackgroundJobsService Jobs => BackgroundJobsService.Instance;
    public NotificationCenterViewModel Notifications { get; }

    private bool _isServerOffline;
    public bool IsServerOffline
    {
        get => _isServerOffline;
        private set
        {
            if (_isServerOffline == value) return;
            _isServerOffline = value;
            OnPropertyChanged();
        }
    }

    public bool ShowServerOfflineBanner =>
        IsServerOffline
        && !ServerDisconnectService.IsPlannedShutdownActive
        && !ServerDisconnectService.IsManualDisconnect;

    public bool ShowManualDisconnectBanner => ServerDisconnectService.IsManualDisconnect;

    public string ServerOfflineText => DatabaseService.ServerUnavailableMessage;

    // --- Автообновление приложения ---
    private AppUpdateInfo? _availableUpdate;
    public bool ShowUpdateBanner => _availableUpdate != null;
    public string UpdateBannerText => _availableUpdate == null
        ? ""
        : $"Доступна новая версия CutFlow MES v{_availableUpdate.Version} ({_availableUpdate.SizeText})" +
          (string.IsNullOrWhiteSpace(_availableUpdate.ReleaseNotes) ? "" : $" — {_availableUpdate.ReleaseNotes}");

    private bool _isUpdatingApp;
    public bool IsNotUpdatingApp => !_isUpdatingApp;

    public async System.Threading.Tasks.Task CheckForAppUpdateAsync()
    {
        var latest = await System.Threading.Tasks.Task.Run(AppUpdateService.GetLatestUpdate);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            _availableUpdate = AppUpdateService.IsNewerAvailable(latest) ? latest : null;
            OnPropertyChanged(nameof(ShowUpdateBanner));
            OnPropertyChanged(nameof(UpdateBannerText));
        });
    }

    public async System.Threading.Tasks.Task<(bool Ok, string Message)> InstallAvailableUpdateAsync()
    {
        if (_availableUpdate == null || _isUpdatingApp) return (false, "Нет доступного обновления.");
        _isUpdatingApp = true;
        OnPropertyChanged(nameof(IsNotUpdatingApp));
        try
        {
            var upd = _availableUpdate;
            return await System.Threading.Tasks.Task.Run(() => AppUpdateService.DownloadAndLaunchUpdater(upd));
        }
        finally
        {
            _isUpdatingApp = false;
            OnPropertyChanged(nameof(IsNotUpdatingApp));
        }
    }

    private void RaisePermissionFlags()
    {
        OnPropertyChanged(nameof(ShowDashboard));
        OnPropertyChanged(nameof(ShowPlan));
        OnPropertyChanged(nameof(ShowNesting));
        OnPropertyChanged(nameof(ShowNestingManage));
        OnPropertyChanged(nameof(ShowStatement));
        OnPropertyChanged(nameof(ShowStock));
        OnPropertyChanged(nameof(ShowBaseForAjan));
        OnPropertyChanged(nameof(ShowSettings));
        OnPropertyChanged(nameof(ShowMaster));
        OnPropertyChanged(nameof(ShowMetrics));
        OnPropertyChanged(nameof(ShowLogs));
        OnPropertyChanged(nameof(ShowUsers));
    }

    private void RefreshCurrentUserPermissionsAsync()
    {
        string? login = UserService.CurrentUser?.Login;
        if (string.IsNullOrWhiteSpace(login)) return;

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            var repo = new UserRepository();
            var fresh = repo.GetByLogin(login);
            if (fresh == null || _disposed) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                _userService.ApplyUser(fresh);
                UserName = fresh.FullName;
                UserRole = UserService.RoleDisplay(fresh.Role);
                RaisePermissionFlags();
            });
        });
    }

    private bool _isRetryingConnection;
    public bool IsRetryingConnection
    {
        get => _isRetryingConnection;
        private set
        {
            if (_isRetryingConnection == value) return;
            _isRetryingConnection = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotRetryingConnection));
        }
    }
    public bool IsNotRetryingConnection => !_isRetryingConnection;

    public async System.Threading.Tasks.Task RetryConnectionAsync()
    {
        if (IsRetryingConnection) return;
        IsRetryingConnection = true;
        try
        {
            var (isOnline, _) = await ServerDisconnectService.ReconnectManuallyAsync();
            IsServerOffline = !isOnline;
            RaiseBannerFlags();
        }
        finally
        {
            IsRetryingConnection = false;
        }
    }

    private void RaiseBannerFlags()
    {
        OnPropertyChanged(nameof(ShowServerOfflineBanner));
        OnPropertyChanged(nameof(ShowManualDisconnectBanner));
    }

    private readonly System.Action<bool> _connStateHandler;
    private readonly System.Action _serverStateHandler;
    private readonly System.Action<string> _dbUpdateHandler;
    private bool _disposed;

    public MainWindowViewModel() : this(null) { }

    /// <summary>Создание окна под конкретного вошедшего пользователя с выбором доступной стартовой вкладки.</summary>
    public MainWindowViewModel(UserAccount? user)
    {
        _userService = new UserService();
        _isServerOffline = !OfflineSyncService.IsOnline;
        _connStateHandler = online =>
        {
            if (!_disposed)
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    IsServerOffline = !online;
                    RaiseBannerFlags();
                });
        };
        _serverStateHandler = () =>
        {
            if (!_disposed)
                Avalonia.Threading.Dispatcher.UIThread.Post(RaiseBannerFlags);
        };
        _dbUpdateHandler = tableName =>
        {
            if (_disposed) return;
            if (tableName.Equals("users", System.StringComparison.OrdinalIgnoreCase))
                RefreshCurrentUserPermissionsAsync();
            else if (tableName.Equals("app_updates", System.StringComparison.OrdinalIgnoreCase))
                _ = CheckForAppUpdateAsync();
        };
        OfflineSyncService.OnConnectionStateChanged += _connStateHandler;
        ServerDisconnectService.OnStateChanged += _serverStateHandler;
        DatabaseService.OnDatabaseUpdated += _dbUpdateHandler;
        DatabaseMaintenanceService.EnsureDailySchedulerStarted();
        BomWatchService.EnsureBackgroundWatcherStarted();
        _ = System.Threading.Tasks.Task.Run(ServerDisconnectService.SyncMaintenanceFlagFromServer);
        _ = CheckForAppUpdateAsync();

        if (user != null)
        {
            _userService.ApplyUser(user);
            UserName = user.FullName;
            UserRole = UserService.RoleDisplay(user.Role);
        }
        else
        {
            UserName = "Погорельский В. А.";
            UserRole = "Технолог";
        }

        Notifications = new NotificationCenterViewModel(
            user?.Login ?? System.Environment.UserName,
            user?.Role ?? _userService.CurrentRole.ToString(),
            NavigateByKey);

        // Открываем первую вкладку, к которой у роли пользователя есть доступ
        if (_userService.CanSeeDashBoard)
        {
            _currentPage = DashboardPage;
            _currentPageTitle = "Панель";
        }
        else if (_userService.CanManagePlan)
        {
            _currentPage = PlanPage;
            _currentPageTitle = "План";
        }
        else if (_userService.CanOperatePlasma)
        {
            _currentPage = NestingPage;
            _currentPageTitle = "Раскрои";
        }
        else if (_userService.CanSeeMasterPage)
        {
            _currentPage = MasterPage;
            _currentPageTitle = "Мастер";
        }
        else if (_userService.CanSeeMetrics)
        {
            _currentPage = MetricsPage;
            _currentPageTitle = "Метрики";
        }
        else if (_userService.CanManageStatement)
        {
            _currentPage = StatementPage;
            _currentPageTitle = "Ведомость";
        }
        else
        {
            _currentPage = SettingsPage;
            _currentPageTitle = "Настройки";
        }
        _currentPage.IsActiveTab = true;
    }

    public void TestSwichUser()
    {
        UserName = "Иванов И.";
        UserRole = "Оператор плазмы";
    }

    public void OpenDashboard()
    {
        if (!_userService.CanSeeDashBoard) return;
        CurrentPage = DashboardPage;
        CurrentPageTitle = "Панель";
    }
    public void OpenStock()
    {
        if (!_userService.CanManageStock) return;
        CurrentPage = StockPage;
        CurrentPageTitle = "Склад";
    }
    public void OpenNesting()
    {
        if (!_userService.CanOperatePlasma) return;
        CurrentPage = NestingPage;
        CurrentPageTitle = "Раскрои";
    }
    public void OpenPlan()
    {
        if (!_userService.CanManagePlan) return;
        CurrentPage = PlanPage;
        CurrentPageTitle = "План";
    }
    public void OpenSettings()
    {
        if (!_userService.CanSeeSettings) return;
        CurrentPage = SettingsPage;
        CurrentPageTitle = "Настройки";
    }
    public void OpenBaseForAjan()
    {
        if (!_userService.CanSeeBaseForAjan) return;
        CurrentPage = BaseForAjanPage;
        CurrentPageTitle = "База";
    }
    public void OpenStatement()
    {
        if (!_userService.CanManageStatement) return;
        CurrentPage = StatementPage;
        CurrentPageTitle = "Ведомость";
    }
    public void OpenNestingTehnologistManage()
    {
        if (!_userService.CanManageNesting) return;
        CurrentPage = NestingTehnologistManagePage;
        CurrentPageTitle = "Учет УП";
    }
    public void OpenMaster()
    {
        if (!_userService.CanSeeMasterPage) return;
        CurrentPage = MasterPage;
        CurrentPageTitle = "Мастер";
    }
    public void OpenMetrics()
    {
        if (!_userService.CanSeeMetrics) return;
        CurrentPage = MetricsPage;
        CurrentPageTitle = "Метрики";
    }
    public void OpenLogs()
    {
        if (!_userService.CanSeeLogs) return;
        CurrentPage = LogsPage;
        CurrentPageTitle = "Журнал действий";
    }
    public void OpenUsers()
    {
        if (!_userService.CanManageUsers) return;
        CurrentPage = UsersPage;
        CurrentPageTitle = "Пользователи";
    }

    public void NavigateByKey(string pageKey)
    {
        switch (pageKey)
        {
            case "Master": OpenMaster(); break;
            case "Plan": OpenPlan(); break;
            case "NestingManage": OpenNestingTehnologistManage(); break;
            case "Nesting": OpenNesting(); break;
            case "Dashboard": OpenDashboard(); break;
            case "Statement": OpenStatement(); break;
            case "Settings": OpenSettings(); break;
            case "Logs": OpenLogs(); break;
            case "Base": OpenBaseForAjan(); break;
            case "Metrics": OpenMetrics(); break;
            case "Stock": OpenStock(); break;
            case "Users": OpenUsers(); break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OfflineSyncService.OnConnectionStateChanged -= _connStateHandler;
        ServerDisconnectService.OnStateChanged -= _serverStateHandler;
        DatabaseService.OnDatabaseUpdated -= _dbUpdateHandler;
        Notifications.Dispose();

        foreach (var vm in new object?[]
                 {
                     _dashboardPage,
                     _masterPage,
                     _metricsPage,
                     _nestingPage,
                     _baseForAjanPage,
                     _nestingTehnologistManagePage,
                     _logsPage,
                     _usersPage,
                     _stockPage
                 })
        {
            if (vm is System.IDisposable d) d.Dispose();
        }
    }
    public void ToggleSidebar()
    {
        IsSidebarCollapsed = !IsSidebarCollapsed;
        SidebarWidth = IsSidebarCollapsed ? 60 : 220;
        SidebarPadding = IsSidebarCollapsed ? new Thickness(8, 15, 8, 15) : new Thickness(15);
    }
}

// Заглушка для страницы с собственной логикой во View
public class StatementViewModel : ViewModelBase { }
