using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using BKMsystem.Models;
using BKMsystem.Services;
using CommunityToolkit.Mvvm.Input;

namespace BKMsystem.ViewModels;

public sealed class RoleChoice
{
    public string Code { get; init; } = "";
    public string Title { get; init; } = "";
    public override string ToString() => Title;
}

public sealed class UserTabPermissionItem : ViewModelBase
{
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";

    private bool _isAllowed;
    public bool IsAllowed
    {
        get => _isAllowed;
        set
        {
            if (_isAllowed == value) return;
            _isAllowed = value;
            OnPropertyChanged();
            Changed?.Invoke();
        }
    }

    public Action? Changed { get; set; }
}

public sealed class UserPermissionRowViewModel : ViewModelBase
{
    private readonly Action<UserPermissionRowViewModel> _onSave;
    private readonly Action<UserPermissionRowViewModel> _onResetToRole;
    private bool _isInitializing;

    public int Id { get; }
    public string Login { get; }
    public string FullName { get; }
    public string CreatedAt { get; }
    public bool IsApproved { get; private set; }
    public bool IsPending => !IsApproved;
    public bool IsCurrentUser { get; }

    public ObservableCollection<RoleChoice> Roles { get; }
    public ObservableCollection<UserTabPermissionItem> Tabs { get; } = new();

    private RoleChoice _selectedRole;
    public RoleChoice SelectedRole
    {
        get => _selectedRole;
        set
        {
            if (value == null || ReferenceEquals(_selectedRole, value)) return;
            _selectedRole = value;
            OnPropertyChanged();
            if (!_isInitializing)
            {
                HasUnsavedChanges = true;
                // Если у пользователя нет индивидуального переопределения — подстраиваем чекбоксы под новую роль
                if (!HasCustomOverride)
                {
                    ApplyRoleDefaultsToCheckboxes(value.Code);
                }
            }
        }
    }

    private bool _hasCustomOverride;
    public bool HasCustomOverride
    {
        get => _hasCustomOverride;
        private set
        {
            if (_hasCustomOverride == value) return;
            _hasCustomOverride = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PermissionsBadgeText));
        }
    }

    private bool _hasUnsavedChanges;
    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        private set
        {
            if (_hasUnsavedChanges == value) return;
            _hasUnsavedChanges = value;
            OnPropertyChanged();
        }
    }

    public string StatusText => IsApproved ? "Активен" : "Ожидает подтверждения";
    public string PermissionsBadgeText => HasCustomOverride ? "Индив. права" : "По роли";

    public IRelayCommand SaveCommand { get; }
    public IRelayCommand ResetToRoleCommand { get; }

    public UserPermissionRowViewModel(
        UserAccount account,
        IReadOnlyList<RoleChoice> allRoles,
        Action<UserPermissionRowViewModel> onSave,
        Action<UserPermissionRowViewModel> onResetToRole)
    {
        _onSave = onSave;
        _onResetToRole = onResetToRole;
        _isInitializing = true;

        Id = account.Id;
        Login = account.Login;
        FullName = account.FullName;
        CreatedAt = account.CreatedAt;
        IsApproved = account.IsApproved;
        IsCurrentUser = string.Equals(account.Login, UserService.CurrentUser?.Login, StringComparison.OrdinalIgnoreCase);

        Roles = new ObservableCollection<RoleChoice>(allRoles);
        string initialRoleCode = string.IsNullOrWhiteSpace(account.Role) ? "Operator" : account.Role;
        _selectedRole = Roles.FirstOrDefault(r => r.Code.Equals(initialRoleCode, StringComparison.OrdinalIgnoreCase))
                        ?? Roles.First();

        _hasCustomOverride = account.AllowedTabs != null;
        var effectiveTabs = UserService.GetEffectiveTabs(account);

        foreach (var tab in UserService.AllTabs)
        {
            var item = new UserTabPermissionItem
            {
                Key = tab.Key,
                Title = tab.Title,
                IsAllowed = effectiveTabs.Contains(tab.Key)
            };
            item.Changed = () =>
            {
                if (_isInitializing) return;
                HasCustomOverride = true;
                HasUnsavedChanges = true;
            };
            Tabs.Add(item);
        }

        SaveCommand = new RelayCommand(() => _onSave(this));
        ResetToRoleCommand = new RelayCommand(() => _onResetToRole(this));

        _isInitializing = false;
    }

    public void ApplyRoleDefaultsToCheckboxes(string roleCode)
    {
        bool prev = _isInitializing;
        _isInitializing = true;
        try
        {
            var defaults = UserService.GetDefaultTabsForRole(UserService.ParseRole(roleCode));
            foreach (var t in Tabs)
                t.IsAllowed = defaults.Contains(t.Key);
        }
        finally
        {
            _isInitializing = prev;
        }
    }

    public void MarkSaved(bool approved, bool customOverride)
    {
        IsApproved = approved;
        HasCustomOverride = customOverride;
        HasUnsavedChanges = false;
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(PermissionsBadgeText));
    }

    public string? GetSerializedAllowedTabsOrNull()
    {
        if (!HasCustomOverride) return null;
        return UserService.SerializeAllowedTabs(Tabs.Where(t => t.IsAllowed).Select(t => t.Key));
    }
}

public sealed partial class UsersViewModel : ViewModelBase
{
    private readonly UserRepository _repo = new();
    private readonly List<UserPermissionRowViewModel> _allUsers = new();
    private readonly List<RoleChoice> _roles = new()
    {
        new RoleChoice { Code = "Pdo", Title = "ПДО" },
        new RoleChoice { Code = "Technologist", Title = "Технолог" },
        new RoleChoice { Code = "Accountant", Title = "Учетник" },
        new RoleChoice { Code = "Operator", Title = "Оператор плазмы" },
        new RoleChoice { Code = "Master", Title = "Мастер" },
        new RoleChoice { Code = "Director", Title = "Директор" },
        new RoleChoice { Code = "Admin", Title = "Администратор" }
    };

    public ObservableCollection<UserPermissionRowViewModel> FilteredUsers { get; } = new();

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText == value) return;
            _searchText = value;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
    }

    // --- Блок обновлений ---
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

    private bool _needsRefreshOnActivate;

    public UsersViewModel()
    {
        SubscribeWeakToUpdates(this);
        _ = LoadUsersAsync();
        _ = RefreshUpdateInfoAsync();
    }

    private static string SuggestNextVersion(string current)
    {
        if (Version.TryParse(current, out var v))
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build) + 1}";
        return "1.0.1";
    }

    private static void SubscribeWeakToUpdates(UsersViewModel instance)
    {
        var weak = new WeakReference<UsersViewModel>(instance);
        Action<string>? handler = null;
        handler = tableName =>
        {
            if (!weak.TryGetTarget(out var vm))
            {
                if (handler != null) DatabaseService.OnDatabaseUpdated -= handler;
                return;
            }
            if (tableName.Equals("users", StringComparison.OrdinalIgnoreCase))
            {
                if (!vm.IsActiveTab)
                {
                    vm._needsRefreshOnActivate = true;
                    return;
                }
                _ = vm.LoadUsersAsync();
            }
            else if (tableName.Equals("app_updates", StringComparison.OrdinalIgnoreCase))
            {
                _ = vm.RefreshUpdateInfoAsync();
            }
        };
        DatabaseService.OnDatabaseUpdated += handler;
    }

    public override void OnTabActivated()
    {
        if (_needsRefreshOnActivate)
        {
            _needsRefreshOnActivate = false;
            _ = LoadUsersAsync();
        }
        _ = RefreshUpdateInfoAsync();
    }

    [RelayCommand]
    public async Task LoadUsersAsync()
    {
        var users = await Task.Run(() => _repo.GetAll());
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _allUsers.Clear();
            foreach (var u in users)
                _allUsers.Add(new UserPermissionRowViewModel(u, _roles, SaveUser, ResetUserToRole));
            ApplyFilter();
            int pending = users.Count(u => !u.IsApproved);
            StatusText = pending > 0
                ? $"Всего пользователей: {users.Count} (ожидают подтверждения: {pending})"
                : $"Всего пользователей: {users.Count}";
        });
    }

    private void ApplyFilter()
    {
        FilteredUsers.Clear();
        string q = (_searchText ?? "").Trim();
        var src = string.IsNullOrEmpty(q)
            ? _allUsers
            : _allUsers.Where(u =>
                u.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || u.Login.Contains(q, StringComparison.OrdinalIgnoreCase)
                || u.SelectedRole.Title.Contains(q, StringComparison.OrdinalIgnoreCase));

        foreach (var item in src)
            FilteredUsers.Add(item);
    }

    private void SaveUser(UserPermissionRowViewModel row)
    {
        string roleCode = row.SelectedRole.Code;
        string? allowedTabs = row.GetSerializedAllowedTabsOrNull();

        _ = Task.Run(() =>
        {
            bool ok = _repo.UpdatePermissions(row.Id, roleCode, allowedTabs);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ok)
                {
                    StatusText = $"Не удалось сохранить права для {row.FullName} (нет связи с сервером?).";
                    return;
                }

                row.MarkSaved(approved: true, customOverride: allowedTabs != null);
                AuditLogService.Log(
                    "Пользователи",
                    "Изменение прав доступа",
                    $"{row.FullName} ({row.Login}): роль {UserService.RoleDisplay(roleCode)}, вкладки: {allowedTabs ?? "по роли"}");
                StatusText = $"✔ Сохранены права для {row.FullName} ({UserService.RoleDisplay(roleCode)}).";
            });
        });
    }

    private void ResetUserToRole(UserPermissionRowViewModel row)
    {
        row.ApplyRoleDefaultsToCheckboxes(row.SelectedRole.Code);
        string roleCode = row.SelectedRole.Code;

        _ = Task.Run(() =>
        {
            bool ok = _repo.UpdatePermissions(row.Id, roleCode, null);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ok)
                {
                    StatusText = $"Не удалось сбросить права для {row.FullName}.";
                    return;
                }

                row.MarkSaved(approved: true, customOverride: false);
                AuditLogService.Log(
                    "Пользователи",
                    "Сброс прав по роли",
                    $"{row.FullName} ({row.Login}): сброшено к роли {UserService.RoleDisplay(roleCode)}");
                StatusText = $"↺ Права для {row.FullName} сброшены к стандарту роли «{UserService.RoleDisplay(roleCode)}».";
            });
        });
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
}
