using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BKMsystem.Models;
using Npgsql;

namespace BKMsystem.Services;

public sealed class ActivityLogEntry
{
    public long Id { get; set; }
    public DateTime CreatedAt { get; set; }
    public string UserLogin { get; set; } = "";
    public string UserFullName { get; set; } = "";
    public string UserRole { get; set; } = "";
    public string Category { get; set; } = "";
    public string Action { get; set; } = "";
    public string Details { get; set; } = "";

    public string TimeText => CreatedAt.ToString("dd.MM.yyyy HH:mm:ss");
    public string RoleDisplay => UserService.RoleDisplay(UserRole);
}

/// <summary>
/// Минимальный журнал действий пользователей по ролям.
/// Неблокирующий: при обрыве связи с БД тихо пропускает запись, не мешая работе интерфейса.
/// </summary>
public static class AuditLogService
{
    private static bool _tableReady;
    private static readonly object _initLock = new();

    public static void EnsureTable()
    {
        if (_tableReady) return;
        lock (_initLock)
        {
            if (_tableReady) return;
            try
            {
                using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS activity_logs (
                        Id BIGSERIAL PRIMARY KEY,
                        CreatedAt TIMESTAMP NOT NULL DEFAULT now(),
                        UserLogin TEXT NOT NULL,
                        UserFullName TEXT NOT NULL,
                        UserRole TEXT NOT NULL,
                        Category TEXT NOT NULL,
                        Action TEXT NOT NULL,
                        Details TEXT NOT NULL DEFAULT ''
                    );
                    CREATE INDEX IF NOT EXISTS idx_activity_logs_created ON activity_logs (CreatedAt DESC);
                    CREATE INDEX IF NOT EXISTS idx_activity_logs_role ON activity_logs (UserRole, CreatedAt DESC);";
                cmd.ExecuteNonQuery();
                _tableReady = true;
            }
            catch
            {
                // Оффлайн — повторим при следующем обращении
            }
        }
    }

    public static void Log(string category, string action, string details = "")
    {
        var user = UserService.CurrentUser;
        string login = !string.IsNullOrWhiteSpace(user?.Login) ? user.Login : Environment.UserName;
        string fullName = !string.IsNullOrWhiteSpace(user?.FullName) ? user.FullName : login;
        string role = !string.IsNullOrWhiteSpace(user?.Role) ? user.Role : "Technologist";

        _ = Task.Run(() => LogSync(login, fullName, role, category, action, details));
    }

    public static void LogForRole(string role, string category, string action, string details = "")
    {
        var user = UserService.CurrentUser;
        string login = !string.IsNullOrWhiteSpace(user?.Login) ? user.Login : Environment.UserName;
        string fullName = !string.IsNullOrWhiteSpace(user?.FullName) ? user.FullName : login;
        string finalRole = string.IsNullOrWhiteSpace(role) ? "Technologist" : role;

        LogSync(login, fullName, finalRole, category, action, details);
    }

    public static bool LogSync(
        string userLogin,
        string userFullName,
        string userRole,
        string category,
        string action,
        string details = "")
    {
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO activity_logs (UserLogin, UserFullName, UserRole, Category, Action, Details)
                VALUES (@login, @name, @role, @cat, @act, @det);";
            cmd.Parameters.AddWithValue("@login", userLogin ?? "");
            cmd.Parameters.AddWithValue("@name", userFullName ?? "");
            cmd.Parameters.AddWithValue("@role", userRole ?? "");
            cmd.Parameters.AddWithValue("@cat", category ?? "");
            cmd.Parameters.AddWithValue("@act", action ?? "");
            cmd.Parameters.AddWithValue("@det", details ?? "");
            cmd.ExecuteNonQuery();

            DatabaseService.NotifyDatabaseUpdated("activity_logs");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static List<ActivityLogEntry> GetLogs(
        string? roleFilter = null,
        DateTime? fromDate = null,
        string? search = null,
        int limit = 300)
    {
        var list = new List<ActivityLogEntry>();
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();

            bool filterRole = !string.IsNullOrWhiteSpace(roleFilter)
                              && !string.Equals(roleFilter, "All", StringComparison.OrdinalIgnoreCase);
            bool hasFrom = fromDate.HasValue;
            string q = (search ?? "").Trim();
            bool hasSearch = q.Length > 0;

            cmd.CommandText = @"
                SELECT Id, CreatedAt, UserLogin, UserFullName, UserRole, Category, Action, Details
                FROM activity_logs
                WHERE (@filterRole = FALSE OR UserRole = @role)
                  AND (@hasFrom = FALSE OR CreatedAt >= @fromDt)
                  AND (@hasSearch = FALSE
                       OR UserFullName ILIKE '%' || @q || '%'
                       OR UserLogin ILIKE '%' || @q || '%'
                       OR Category ILIKE '%' || @q || '%'
                       OR Action ILIKE '%' || @q || '%'
                       OR Details ILIKE '%' || @q || '%')
                ORDER BY CreatedAt DESC, Id DESC
                LIMIT @lim;";

            cmd.Parameters.AddWithValue("@filterRole", filterRole);
            cmd.Parameters.AddWithValue("@role", filterRole ? roleFilter! : "");
            cmd.Parameters.AddWithValue("@hasFrom", hasFrom);
            cmd.Parameters.AddWithValue("@fromDt", hasFrom ? fromDate!.Value : DateTime.MinValue);
            cmd.Parameters.AddWithValue("@hasSearch", hasSearch);
            cmd.Parameters.AddWithValue("@q", q);
            cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 10, 2000));

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ActivityLogEntry
                {
                    Id = r.GetInt64(0),
                    CreatedAt = r.GetDateTime(1),
                    UserLogin = r.IsDBNull(2) ? "" : r.GetString(2),
                    UserFullName = r.IsDBNull(3) ? "" : r.GetString(3),
                    UserRole = r.IsDBNull(4) ? "" : r.GetString(4),
                    Category = r.IsDBNull(5) ? "" : r.GetString(5),
                    Action = r.IsDBNull(6) ? "" : r.GetString(6),
                    Details = r.IsDBNull(7) ? "" : r.GetString(7)
                });
            }
        }
        catch
        {
            // Оффлайн — возвращаем пустой список
        }
        return list;
    }
}
