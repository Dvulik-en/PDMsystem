using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Npgsql;

namespace BKMsystem.Services;

/// <summary>
/// Управление плановым отключением сервера (режим обслуживания) и ручным отключением клиента.
/// Если администратор предупредил о плановом отключении сервера, на клиентах сохраняется локальный
/// маркер planned_shutdown.json, чтобы баннер/окно «Сервер недоступен» не мешало пользователям.
/// </summary>
public static class ServerDisconnectService
{
    public const string MaintenanceModeKey = "ServerMaintenanceMode";
    public const string MaintenanceMessageKey = "ServerMaintenanceMessage";

    private static readonly string StateFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BKMsystem", "planned_shutdown.json");

    private static readonly object _lock = new();
    private static bool _isManualDisconnect;
    private static DateTime? _plannedShutdownUntilUtc;
    private static string _plannedShutdownMessage = "";
    private static bool _loadedFromDisk;

    private sealed class PlannedShutdownState
    {
        public DateTime ActiveUntilUtc { get; set; }
        public string Message { get; set; } = "";
    }

    public static event Action? OnStateChanged;

    public static bool IsManualDisconnect
    {
        get { lock (_lock) { return _isManualDisconnect; } }
    }

    public static bool IsPlannedShutdownActive
    {
        get
        {
            lock (_lock)
            {
                EnsureLoadedUnsafe();
                if (_plannedShutdownUntilUtc.HasValue && _plannedShutdownUntilUtc.Value > DateTime.UtcNow)
                    return true;
                if (_plannedShutdownUntilUtc.HasValue)
                {
                    _plannedShutdownUntilUtc = null;
                    _plannedShutdownMessage = "";
                    TryDeleteStateFile();
                }
                return false;
            }
        }
    }

    public static string PlannedShutdownMessage
    {
        get
        {
            lock (_lock)
            {
                EnsureLoadedUnsafe();
                return _plannedShutdownMessage;
            }
        }
    }

    private static void EnsureLoadedUnsafe()
    {
        if (_loadedFromDisk) return;
        _loadedFromDisk = true;
        try
        {
            if (!File.Exists(StateFilePath)) return;
            var state = JsonSerializer.Deserialize<PlannedShutdownState>(File.ReadAllText(StateFilePath));
            if (state != null && state.ActiveUntilUtc > DateTime.UtcNow)
            {
                _plannedShutdownUntilUtc = DateTime.SpecifyKind(state.ActiveUntilUtc, DateTimeKind.Utc);
                _plannedShutdownMessage = state.Message ?? "";
            }
            else
            {
                TryDeleteStateFile();
            }
        }
        catch { }
    }

    public static void MarkPlannedShutdownNoticed(string? message, TimeSpan? duration = null)
    {
        DateTime untilUtc = DateTime.UtcNow.Add(duration ?? TimeSpan.FromHours(2));
        string msg = (message ?? "").Trim();
        lock (_lock)
        {
            _loadedFromDisk = true;
            _plannedShutdownUntilUtc = untilUtc;
            _plannedShutdownMessage = msg;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StateFilePath)!);
                File.WriteAllText(StateFilePath, JsonSerializer.Serialize(new PlannedShutdownState
                {
                    ActiveUntilUtc = untilUtc,
                    Message = msg
                }));
            }
            catch { }
        }
        OnStateChanged?.Invoke();
    }

    public static void ClearLocalPlannedShutdown()
    {
        bool changed;
        lock (_lock)
        {
            _loadedFromDisk = true;
            changed = _plannedShutdownUntilUtc.HasValue || _plannedShutdownMessage.Length > 0;
            _plannedShutdownUntilUtc = null;
            _plannedShutdownMessage = "";
            TryDeleteStateFile();
        }
        if (changed) OnStateChanged?.Invoke();
    }

    public static void DisconnectManually()
    {
        lock (_lock)
        {
            _isManualDisconnect = true;
        }
        try { NpgsqlConnection.ClearAllPools(); } catch { }
        OfflineSyncService.MarkOffline();
        OnStateChanged?.Invoke();
    }

    public static async Task<(bool Ok, string? Error)> ReconnectManuallyAsync()
    {
        lock (_lock)
        {
            _isManualDisconnect = false;
        }
        OnStateChanged?.Invoke();

        var (isOnline, err) = await DatabaseService.CheckServerAvailabilityAsync(5);
        if (isOnline)
        {
            await Task.Run(SyncMaintenanceFlagFromServer);
        }
        OnStateChanged?.Invoke();
        return (isOnline, err);
    }

    public static Task<(bool Ok, string Message)> AnnouncePlannedShutdownAsync(string? note)
    {
        return Task.Run(() =>
        {
            try
            {
                string cleanNote = (note ?? "").Trim();
                var repo = new NestingRepository();
                repo.SetSetting(MaintenanceModeKey, "1");
                repo.SetSetting(MaintenanceMessageKey, cleanNote);

                string msg = string.IsNullOrWhiteSpace(cleanNote)
                    ? "Сервер будет отключён в ближайшее время."
                    : $"Сервер будет отключён в ближайшее время: {cleanNote}";

                NotificationService.PublishSync(
                    new[] { "All" },
                    "Сервер",
                    "Плановое отключение сервера",
                    msg,
                    navigatePage: "",
                    severity: "Action");

                DatabaseService.NotifyDatabaseUpdated("server_maintenance");
                MarkPlannedShutdownNoticed(cleanNote);
                return (true, "✔ Уведомление отправлено всем пользователям. Режим планового отключения включён.");
            }
            catch (Exception ex)
            {
                return (false, "Не удалось включить режим отключения: " + ex.Message);
            }
        });
    }

    public static Task<(bool Ok, string Message)> EndPlannedShutdownAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                lock (_lock) { _isManualDisconnect = false; }
                var repo = new NestingRepository();
                repo.SetSetting(MaintenanceModeKey, "0");
                repo.SetSetting(MaintenanceMessageKey, "");

                ClearLocalPlannedShutdown();

                NotificationService.Publish(
                    new[] { "All" },
                    "Сервер",
                    "Сервер снова в работе",
                    "Плановое обслуживание завершено.",
                    navigatePage: "",
                    severity: "Success");

                DatabaseService.NotifyDatabaseUpdated("server_maintenance");
                return (true, "✔ Режим обслуживания снят. Клиенты уведомлены.");
            }
            catch (Exception ex)
            {
                return (false, "Не удалось снять режим обслуживания: " + ex.Message);
            }
        });
    }

    public static void SyncMaintenanceFlagFromServer()
    {
        try
        {
            var repo = new NestingRepository();
            string? mode = repo.GetSetting(MaintenanceModeKey);
            if (mode == "1")
            {
                string? msg = repo.GetSetting(MaintenanceMessageKey);
                MarkPlannedShutdownNoticed(msg);
            }
            else if (mode == "0" && IsPlannedShutdownActive)
            {
                ClearLocalPlannedShutdown();
            }
        }
        catch { }
    }

    private static void TryDeleteStateFile()
    {
        try { if (File.Exists(StateFilePath)) File.Delete(StateFilePath); } catch { }
    }
}
