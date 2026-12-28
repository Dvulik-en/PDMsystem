using System;
using System.Collections.Generic;
using System.Linq;
using BKMsystem.Models;

namespace BKMsystem.Services;

public sealed record TabPermissionDescriptor(string Key, string Title);

public class UserService
{
    /// <summary>Все вкладки приложения для гибкой настройки прав администратором.</summary>
    public static readonly IReadOnlyList<TabPermissionDescriptor> AllTabs = new[]
    {
        new TabPermissionDescriptor("Dashboard", "Панель"),
        new TabPermissionDescriptor("Statement", "Ведомость"),
        new TabPermissionDescriptor("Plan", "План"),
        new TabPermissionDescriptor("NestingManage", "Учет УП"),
        new TabPermissionDescriptor("Stock", "Склад"),
        new TabPermissionDescriptor("Nesting", "Раскрои"),
        new TabPermissionDescriptor("Settings", "Настройки"),
        new TabPermissionDescriptor("Base", "База"),
        new TabPermissionDescriptor("Master", "Мастер"),
        new TabPermissionDescriptor("Metrics", "Метрики"),
        new TabPermissionDescriptor("Logs", "Журнал"),
        new TabPermissionDescriptor("Users", "Пользователи")
    };

    /// <summary>Текущий вошедший пользователь (заполняется окном входа).</summary>
    public static UserAccount? CurrentUser { get; set; }

    public static UserRole ParseRole(string? role) =>
        Enum.TryParse<UserRole>(role, out var r) ? r : UserRole.Technologist;

    public static string RoleDisplay(string? role) => role switch
    {
        "Pdo" => "ПДО",
        "Technologist" => "Технолог",
        "Accountant" => "Учетник",
        "Operator" => "Оператор плазмы",
        "Master" => "Мастер",
        "Director" => "Директор",
        "Admin" => "Администратор",
        _ => "Без роли"
    };

    public static HashSet<string> GetDefaultTabsForRole(UserRole role)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Logs" };
        if (role is UserRole.Accountant or UserRole.Admin or UserRole.Operator or UserRole.Pdo or UserRole.Technologist)
            set.Add("Dashboard");
        if (role is UserRole.Pdo or UserRole.Admin)
            set.Add("Plan");
        if (role is UserRole.Technologist or UserRole.Admin)
        {
            set.Add("NestingManage");
            set.Add("Base");
            set.Add("Statement");
            set.Add("Settings");
        }
        if (role is UserRole.Accountant or UserRole.Admin)
            set.Add("Stock");
        if (role is UserRole.Operator or UserRole.Technologist or UserRole.Admin)
            set.Add("Nesting");
        if (role is UserRole.Master or UserRole.Admin)
            set.Add("Master");
        if (role is UserRole.Director or UserRole.Admin)
            set.Add("Metrics");
        if (role is UserRole.Admin)
            set.Add("Users");
        return set;
    }

    public static HashSet<string> ParseAllowedTabs(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(part);
        return set;
    }

    public static string SerializeAllowedTabs(IEnumerable<string> keys) =>
        string.Join(",", keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase));

    public static HashSet<string> GetEffectiveTabs(UserAccount user)
    {
        var role = ParseRole(user.Role);
        if (user.AllowedTabs == null)
            return GetDefaultTabsForRole(role);
        return ParseAllowedTabs(user.AllowedTabs);
    }

    //пока поставили роль технолога для удобства разработки
    public UserRole CurrentRole { get; set; } = UserRole.Technologist;

    /// <summary>Активное переопределение вкладок для текущего пользователя (null = права роли по умолчанию).</summary>
    public HashSet<string>? AllowedTabsOverride { get; set; }

    public void ApplyUser(UserAccount user)
    {
        CurrentUser = user;
        CurrentRole = ParseRole(user.Role);
        AllowedTabsOverride = user.AllowedTabs == null ? null : ParseAllowedTabs(user.AllowedTabs);
    }

    private bool HasTab(string key, bool roleDefault)
    {
        if (AllowedTabsOverride != null)
            return AllowedTabsOverride.Contains(key);
        return roleDefault;
    }

    //кто может планировать заказы (ПДО и Админ)
    public bool CanManagePlan => HasTab("Plan", CurrentRole is UserRole.Pdo or UserRole.Admin);
    //кто может загружать раскрои и работать с файлами (Технолог, Админ)
    public bool CanManageNesting => HasTab("NestingManage", CurrentRole is UserRole.Technologist or UserRole.Admin);
    //кто может управлять отходами и складом (учетник, админ)
    public bool CanManageStock => HasTab("Stock", CurrentRole is UserRole.Accountant or UserRole.Admin);
    //кто может отправлять раскрой на плазму и запускать резку (плазменщик, технолог, админ)
    public bool CanOperatePlasma => HasTab("Nesting", CurrentRole is UserRole.Operator or UserRole.Technologist or UserRole.Admin);
    //кто может просматривать панель (ПДО, оператор, технолог, учетник, админ)
    public bool CanSeeDashBoard => HasTab("Dashboard", CurrentRole is UserRole.Accountant or UserRole.Admin or UserRole.Operator or UserRole.Pdo or UserRole.Technologist);
    //кто вписывает причины недореза (мастер, админ) — отдельная вкладка "Мастер"
    public bool CanSeeMasterPage => HasTab("Master", CurrentRole is UserRole.Master or UserRole.Admin);
    //кто видит сводную статистику по срокам/причинам (директор, админ) — вкладка "Метрики", только чтение
    public bool CanSeeMetrics => HasTab("Metrics", CurrentRole is UserRole.Director or UserRole.Admin);
    //кто может просматривать базу с dxf для аджан (технолог, админ)
    public bool CanSeeBaseForAjan => HasTab("Base", CurrentRole is UserRole.Technologist or UserRole.Admin);
    //кто может составлять и редактировать ведомости (технолог, админ)
    public bool CanManageStatement => HasTab("Statement", CurrentRole is UserRole.Technologist or UserRole.Admin);
    //настройки + заявки на регистрацию (технолог — парсинг ведомостей, админ — ещё и пользователи)
    public bool CanSeeSettings => HasTab("Settings", CurrentRole is UserRole.Technologist or UserRole.Admin);
    //журнал действий
    public bool CanSeeLogs => HasTab("Logs", true);
    //управление пользователями и обновлениями (по умолчанию только админ)
    public bool CanManageUsers => HasTab("Users", CurrentRole is UserRole.Admin);
    // кто может удалять планы и карты раскроя (только админ — необратимая операция)
    public bool CanDeleteData => CurrentRole is UserRole.Admin;
}
