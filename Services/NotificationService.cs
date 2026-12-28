using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using BKMsystem.ViewModels;
using Npgsql;

namespace BKMsystem.Services;

public sealed class NotificationCommentItem
{
    public long Id { get; set; }
    public long NotificationId { get; set; }
    public string AuthorLogin { get; set; } = "";
    public string AuthorName { get; set; } = "";
    public string AuthorRole { get; set; } = "";
    public string CommentText { get; set; } = "";
    public DateTime CreatedAt { get; set; }

    public string RoleDisplay => UserService.RoleDisplay(AuthorRole);
    public string TimeText => CreatedAt.Date == DateTime.Today
        ? CreatedAt.ToString("HH:mm")
        : CreatedAt.ToString("dd.MM HH:mm");
    public string HeaderText => string.IsNullOrWhiteSpace(AuthorRole)
        ? $"{AuthorName} · {TimeText}"
        : $"{AuthorName} ({RoleDisplay}) · {TimeText}";
}

public sealed class AppNotificationItem : ViewModelBase
{
    public long Id { get; set; }
    public DateTime CreatedAt { get; set; }
    public string TargetRoles { get; set; } = "";
    public string Severity { get; set; } = "Info"; // Info, Action, Warning, Success
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public string NavigatePage { get; set; } = "";
    public string CreatedByLogin { get; set; } = "";
    public string CreatedByName { get; set; } = "";

    public ObservableCollection<NotificationCommentItem> Comments { get; } = new();

    // --- Спокойная палитра в цвет CutFlow MES (без кричащего голубого) ---
    private static readonly IBrush BrushAction = new SolidColorBrush(Color.Parse("#D49B54"));
    private static readonly IBrush BrushWarning = new SolidColorBrush(Color.Parse("#C96862"));
    private static readonly IBrush BrushSuccess = new SolidColorBrush(Color.Parse("#6CA682"));
    private static readonly IBrush BrushInfo = new SolidColorBrush(Color.Parse("#9AA4B2"));

    // Мягкие фоновые градиенты плиток (тёмный центр, лёгкое свечение к краям — в стиле референса)
    private static readonly IBrush CardUnreadInfo = BuildGlassBackground("#252A32", "#15171B", "#22272F");
    private static readonly IBrush CardUnreadAction = BuildGlassBackground("#3A2A1A", "#171411", "#2C2015");
    private static readonly IBrush CardUnreadWarning = BuildGlassBackground("#3B2020", "#171212", "#2D1919");
    private static readonly IBrush CardUnreadSuccess = BuildGlassBackground("#1E3126", "#131715", "#192820");
    private static readonly IBrush CardReadDefault = BuildGlassBackground("#1D1F23", "#141518", "#1A1C20");

    // Мягкое радиальное свечение по периметру (эффект «liquid glass» со скриншота)
    private static readonly IBrush GlowUnreadInfo = BuildEdgeGlow("#2E98A6BA");
    private static readonly IBrush GlowUnreadAction = BuildEdgeGlow("#3CD49B54");
    private static readonly IBrush GlowUnreadWarning = BuildEdgeGlow("#40C96862");
    private static readonly IBrush GlowUnreadSuccess = BuildEdgeGlow("#346CA682");
    private static readonly IBrush GlowReadDefault = BuildEdgeGlow("#14FFFFFF");

    // Тонкая «стеклянная» рамка (светлее сверху/слева, мягче снизу/справа)
    private static readonly IBrush BorderUnreadInfo = BuildGlassBorder("#5A8E99A8", "#24303A46");
    private static readonly IBrush BorderUnreadAction = BuildGlassBorder("#7AD49B54", "#305A4024");
    private static readonly IBrush BorderUnreadWarning = BuildGlassBorder("#7EC96862", "#305A2B29");
    private static readonly IBrush BorderUnreadSuccess = BuildGlassBorder("#686CA682", "#2E2E4A39");
    private static readonly IBrush BorderReadDefault = BuildGlassBorder("#2EFFFFFF", "#12FFFFFF");

    private static readonly Geometry GeomAction = Geometry.Parse("M12,22A2,2 0 0,0 14,20H10A2,2 0 0,0 12,22M18,16V11C18,7.93 16.36,5.36 13.5,4.68V4A1.5,1.5 0 0,0 12,2.5A1.5,1.5 0 0,0 10.5,4V4.68C7.63,5.36 6,7.92 6,11V16L4,18V19H20V18L18,16Z");
    private static readonly Geometry GeomWarning = Geometry.Parse("M12,2L1,21H23M12,6L19.53,19H4.47M11,10V14H13V10M11,16V18H13V16");
    private static readonly Geometry GeomSuccess = Geometry.Parse("M12,2A10,10 0 0,1 22,12A10,10 0 0,1 12,22A10,10 0 0,1 2,12A10,10 0 0,1 12,2M12,4A8,8 0 0,0 4,12A8,8 0 0,0 12,20A8,8 0 0,0 20,12A8,8 0 0,0 12,4M11,16.5L6.5,12L7.91,10.59L11,13.67L16.59,8.09L18,9.5L11,16.5Z");
    private static readonly Geometry GeomInfo = Geometry.Parse("M11,9H13V7H11M12,20C7.59,20 4,16.41 4,12C4,7.59 7.59,4 12,4C16.41,4 20,7.59 20,12C20,16.41 16.41,20 12,20M12,2A10,10 0 0,0 2,12A10,10 0 0,0 12,22A10,10 0 0,0 22,12A10,10 0 0,0 12,2M11,17H13V11H11V17Z");

    private static IBrush BuildGlassBackground(string edgeTop, string center, string edgeBottom)
    {
        return new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.Parse(edgeTop), 0.0),
                new GradientStop(Color.Parse(center), 0.52),
                new GradientStop(Color.Parse(edgeBottom), 1.0)
            }
        };
    }

    private static IBrush BuildEdgeGlow(string edgeHex)
    {
        return new RadialGradientBrush
        {
            Center = new Avalonia.RelativePoint(0.5, 0.5, Avalonia.RelativeUnit.Relative),
            GradientOrigin = new Avalonia.RelativePoint(0.5, 0.5, Avalonia.RelativeUnit.Relative),
            Radius = 0.72,
            GradientStops = new GradientStops
            {
                new GradientStop(Color.Parse("#00000000"), 0.0),
                new GradientStop(Color.Parse("#00000000"), 0.56),
                new GradientStop(Color.Parse(edgeHex), 1.0)
            }
        };
    }

    private static IBrush BuildGlassBorder(string topHex, string bottomHex)
    {
        return new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.Parse(topHex), 0.0),
                new GradientStop(Color.Parse("#14FFFFFF"), 0.45),
                new GradientStop(Color.Parse(bottomHex), 1.0)
            }
        };
    }

    private bool _isRead;
    public bool IsRead
    {
        get => _isRead;
        set
        {
            if (_isRead == value) return;
            _isRead = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsUnread));
            OnPropertyChanged(nameof(CardBackground));
            OnPropertyChanged(nameof(CardBackgroundBrush));
            OnPropertyChanged(nameof(CardGlowBrush));
            OnPropertyChanged(nameof(CardBorderBrush));
        }
    }

    private bool _isCommentBoxOpen;
    public bool IsCommentBoxOpen
    {
        get => _isCommentBoxOpen;
        set
        {
            if (_isCommentBoxOpen == value) return;
            _isCommentBoxOpen = value;
            OnPropertyChanged();
        }
    }

    private string _commentDraft = "";
    public string CommentDraft
    {
        get => _commentDraft;
        set
        {
            if (_commentDraft == value) return;
            _commentDraft = value;
            OnPropertyChanged();
        }
    }

    public bool IsUnread => !_isRead;
    public bool HasComments => Comments.Count > 0;
    public string CommentsButtonText => Comments.Count > 0 ? $"{Comments.Count}" : "Коммент.";

    public void RefreshCommentMeta()
    {
        OnPropertyChanged(nameof(HasComments));
        OnPropertyChanged(nameof(CommentsButtonText));
    }

    public string TimeText => CreatedAt.Date == DateTime.Today
        ? CreatedAt.ToString("HH:mm")
        : CreatedAt.ToString("dd.MM HH:mm");

    public string MetaText => string.IsNullOrWhiteSpace(CreatedByName)
        ? $"{Category} · {TimeText}"
        : $"{Category} · {CreatedByName} · {TimeText}";

    public string AccentColor => Severity switch
    {
        "Action" => "#D49B54",
        "Warning" => "#C96862",
        "Success" => "#6CA682",
        _ => "#9AA4B2"
    };

    public IBrush AccentBrush => Severity switch
    {
        "Action" => BrushAction,
        "Warning" => BrushWarning,
        "Success" => BrushSuccess,
        _ => BrushInfo
    };

    public string CardBackground => IsRead ? "#1A1C20" : "#22262C";

    public IBrush CardBackgroundBrush => IsRead
        ? CardReadDefault
        : Severity switch
        {
            "Action" => CardUnreadAction,
            "Warning" => CardUnreadWarning,
            "Success" => CardUnreadSuccess,
            _ => CardUnreadInfo
        };

    public IBrush CardGlowBrush => IsRead
        ? GlowReadDefault
        : Severity switch
        {
            "Action" => GlowUnreadAction,
            "Warning" => GlowUnreadWarning,
            "Success" => GlowUnreadSuccess,
            _ => GlowUnreadInfo
        };

    public IBrush CardBorderBrush => IsRead
        ? BorderReadDefault
        : Severity switch
        {
            "Action" => BorderUnreadAction,
            "Warning" => BorderUnreadWarning,
            "Success" => BorderUnreadSuccess,
            _ => BorderUnreadInfo
        };

    public Geometry IconGeometry => Severity switch
    {
        "Action" => GeomAction,
        "Warning" => GeomWarning,
        "Success" => GeomSuccess,
        _ => GeomInfo
    };

    public string IconText => Severity switch
    {
        "Action" => "!",
        "Warning" => "!",
        "Success" => "✓",
        _ => "i"
    };

    public bool HasNavigatePage => !string.IsNullOrWhiteSpace(NavigatePage);
}

/// <summary>
/// Межпользовательская система уведомлений (PostgreSQL + LISTEN/NOTIFY).
/// Поддерживает:
/// - адресную отправку по ролям и исключение собственных действий автора;
/// - индивидуальный статус прочтения и скрытия/удаления для каждого логина;
/// - комментарии к любому уведомлению (видны всем получателям в реальном времени);
/// - автоматическое критичное предупреждение о недорезе к концу смены (1 раз в день).
/// </summary>
public static class NotificationService
{
    private static bool _tablesReady;
    private static readonly object _initLock = new();

    public static void EnsureTables()
    {
        if (_tablesReady) return;
        lock (_initLock)
        {
            if (_tablesReady) return;
            try
            {
                using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS app_notifications (
                        Id BIGSERIAL PRIMARY KEY,
                        CreatedAt TIMESTAMP NOT NULL DEFAULT now(),
                        TargetRoles TEXT NOT NULL,
                        Severity TEXT NOT NULL DEFAULT 'Info',
                        Category TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        Message TEXT NOT NULL,
                        NavigatePage TEXT NOT NULL DEFAULT '',
                        CreatedByLogin TEXT NOT NULL DEFAULT '',
                        CreatedByName TEXT NOT NULL DEFAULT ''
                    );
                    CREATE INDEX IF NOT EXISTS idx_app_notif_created ON app_notifications (CreatedAt DESC, Id DESC);

                    CREATE TABLE IF NOT EXISTS app_notification_reads (
                        NotificationId BIGINT NOT NULL REFERENCES app_notifications(Id) ON DELETE CASCADE,
                        UserLogin TEXT NOT NULL,
                        ReadAt TIMESTAMP NOT NULL DEFAULT now(),
                        PRIMARY KEY (NotificationId, UserLogin)
                    );

                    CREATE TABLE IF NOT EXISTS app_notification_dismissals (
                        NotificationId BIGINT NOT NULL REFERENCES app_notifications(Id) ON DELETE CASCADE,
                        UserLogin TEXT NOT NULL,
                        DismissedAt TIMESTAMP NOT NULL DEFAULT now(),
                        PRIMARY KEY (NotificationId, UserLogin)
                    );

                    CREATE TABLE IF NOT EXISTS app_notification_comments (
                        Id BIGSERIAL PRIMARY KEY,
                        NotificationId BIGINT NOT NULL REFERENCES app_notifications(Id) ON DELETE CASCADE,
                        AuthorLogin TEXT NOT NULL,
                        AuthorName TEXT NOT NULL,
                        AuthorRole TEXT NOT NULL DEFAULT '',
                        CommentText TEXT NOT NULL,
                        CreatedAt TIMESTAMP NOT NULL DEFAULT now()
                    );
                    CREATE INDEX IF NOT EXISTS idx_app_notif_comments_nid ON app_notification_comments (NotificationId, CreatedAt ASC);

                    CREATE OR REPLACE FUNCTION notify_table_update() RETURNS trigger AS $func$
                    BEGIN
                        PERFORM pg_notify('table_updated', lower(TG_TABLE_NAME));
                        RETURN NULL;
                    END;
                    $func$ LANGUAGE plpgsql;

                    DO $$
                    BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_app_notifications') THEN
                            CREATE TRIGGER trg_notify_app_notifications AFTER INSERT ON app_notifications
                                FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                        END IF;
                        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_app_notification_comments') THEN
                            CREATE TRIGGER trg_notify_app_notification_comments AFTER INSERT ON app_notification_comments
                                FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                        END IF;
                    END $$;";
                cmd.ExecuteNonQuery();
                _tablesReady = true;
            }
            catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
            }
            catch { }
        }
    }

    public static void Publish(
        string[] targetRoles,
        string category,
        string title,
        string message,
        string navigatePage = "",
        string severity = "Info")
    {
        var user = UserService.CurrentUser;
        string login = !string.IsNullOrWhiteSpace(user?.Login) ? user.Login : Environment.UserName;
        string fullName = !string.IsNullOrWhiteSpace(user?.FullName) ? user.FullName : login;

        _ = Task.Run(() => PublishSync(targetRoles, category, title, message, navigatePage, severity, login, fullName));
    }

    public static long PublishSync(
        string[] targetRoles,
        string category,
        string title,
        string message,
        string navigatePage = "",
        string severity = "Info",
        string? createdByLoginOverride = null,
        string? createdByNameOverride = null)
    {
        try
        {
            if (targetRoles == null || targetRoles.Length == 0) return -1;
            EnsureTables();

            var user = UserService.CurrentUser;
            string login = createdByLoginOverride
                           ?? (!string.IsNullOrWhiteSpace(user?.Login) ? user.Login : Environment.UserName);
            string fullName = createdByNameOverride
                              ?? (!string.IsNullOrWhiteSpace(user?.FullName) ? user.FullName : login);
            string rolesCsv = string.Join(",", targetRoles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(rolesCsv)) return -1;

            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO app_notifications
                    (TargetRoles, Severity, Category, Title, Message, NavigatePage, CreatedByLogin, CreatedByName)
                VALUES
                    (@roles, @sev, @cat, @title, @msg, @nav, @login, @name)
                RETURNING Id;";
            cmd.Parameters.AddWithValue("@roles", rolesCsv);
            cmd.Parameters.AddWithValue("@sev", string.IsNullOrWhiteSpace(severity) ? "Info" : severity);
            cmd.Parameters.AddWithValue("@cat", category ?? "");
            cmd.Parameters.AddWithValue("@title", title ?? "");
            cmd.Parameters.AddWithValue("@msg", message ?? "");
            cmd.Parameters.AddWithValue("@nav", navigatePage ?? "");
            cmd.Parameters.AddWithValue("@login", login);
            cmd.Parameters.AddWithValue("@name", fullName);
            long id = Convert.ToInt64(cmd.ExecuteScalar()!);

            DatabaseService.NotifyDatabaseUpdated("app_notifications");
            return id;
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            return -1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Однократно в день атомарно отправляет критичное уведомление о риске недореза к концу смены.
    /// </summary>
    public static bool TryPublishShiftOverdueAlertIfNeeded(DateTime? nowOverride = null)
    {
        try
        {
            DateTime now = nowOverride ?? DateTime.Now;
            var repo = new NestingRepository();
            var budget = repo.GetDayTimeBudget(now.Date, now);
            if (!budget.HasTasks || budget.AllDone || !budget.IsOverdue)
                return false;

            repo.EnsureTables();
            string dedupKey = $"ShiftOverdueNotified_{now:yyyy-MM-dd}";
            using (var conn = new NpgsqlConnection(DatabaseService.ConnectionString))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO app_kv_settings (Key, Value)
                    VALUES (@k, @v)
                    ON CONFLICT (Key) DO NOTHING
                    RETURNING Key;";
                cmd.Parameters.AddWithValue("@k", dedupKey);
                cmd.Parameters.AddWithValue("@v", now.ToString("yyyy-MM-dd HH:mm:ss"));
                if (cmd.ExecuteScalar() == null)
                    return false; // уже отправляли сегодня
            }

            string remWork = PlanScheduleService.FormatHours(budget.RemainingWorkHours);
            string remShift = PlanScheduleService.FormatHours(budget.RemainingShiftHours);
            string msg = budget.RemainingShiftHours <= 0.001
                ? $"Смена завершена, осталось вырезать: {remWork} (из {PlanScheduleService.FormatHours(budget.TotalPlannedHours)})"
                : $"Осталось резать {remWork}, до конца смены {remShift}";

            return PublishSync(
                new[] { "Master", "Pdo", "Director", "Admin" },
                "Панель",
                "⚠ Не успеваем вырезать в текущую смену",
                msg,
                navigatePage: "Dashboard",
                severity: "Warning",
                createdByLoginOverride: "__system__",
                createdByNameOverride: "Контроль смены") > 0;
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static List<AppNotificationItem> GetForUser(string userLogin, string userRole, int limit = 50)
    {
        var list = new List<AppNotificationItem>();
        if (string.IsNullOrWhiteSpace(userRole)) return list;

        try
        {
            EnsureTables();
            string cleanLogin = (userLogin ?? "").Trim();
            string cleanRole = userRole.Trim();

            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT n.Id, n.CreatedAt, n.TargetRoles, n.Severity, n.Category, n.Title, n.Message,
                           n.NavigatePage, n.CreatedByLogin, n.CreatedByName,
                           (r.NotificationId IS NOT NULL) AS IsRead
                    FROM app_notifications n
                    LEFT JOIN app_notification_reads r
                           ON r.NotificationId = n.Id
                          AND LOWER(TRIM(r.UserLogin)) = LOWER(TRIM(@login))
                    WHERE (
                        LOWER(TRIM(n.TargetRoles)) = 'all'
                        OR (',' || LOWER(n.TargetRoles) || ',') LIKE ('%,' || LOWER(@role) || ',%')
                    )
                      AND LOWER(TRIM(n.CreatedByLogin)) <> LOWER(TRIM(@login))
                      AND NOT EXISTS (
                          SELECT 1 FROM app_notification_dismissals d
                          WHERE d.NotificationId = n.Id
                            AND LOWER(TRIM(d.UserLogin)) = LOWER(TRIM(@login))
                      )
                    ORDER BY n.CreatedAt DESC, n.Id DESC
                    LIMIT @lim;";
                cmd.Parameters.AddWithValue("@login", cleanLogin);
                cmd.Parameters.AddWithValue("@role", cleanRole);
                cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 5, 200));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new AppNotificationItem
                    {
                        Id = reader.GetInt64(0),
                        CreatedAt = reader.GetDateTime(1),
                        TargetRoles = reader.IsDBNull(2) ? "" : reader.GetString(2),
                        Severity = reader.IsDBNull(3) ? "Info" : reader.GetString(3),
                        Category = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        Title = reader.IsDBNull(5) ? "" : reader.GetString(5),
                        Message = reader.IsDBNull(6) ? "" : reader.GetString(6),
                        NavigatePage = reader.IsDBNull(7) ? "" : reader.GetString(7),
                        CreatedByLogin = reader.IsDBNull(8) ? "" : reader.GetString(8),
                        CreatedByName = reader.IsDBNull(9) ? "" : reader.GetString(9),
                        IsRead = !reader.IsDBNull(10) && reader.GetBoolean(10)
                    });
                }
            }

            // Подгружаем комментарии одним батч-запросом
            if (list.Count > 0)
            {
                var map = list.ToDictionary(x => x.Id);
                var ids = map.Keys.ToArray();
                using var cCmd = conn.CreateCommand();
                cCmd.CommandText = @"
                    SELECT Id, NotificationId, AuthorLogin, AuthorName, AuthorRole, CommentText, CreatedAt
                    FROM app_notification_comments
                    WHERE NotificationId = ANY(@ids)
                    ORDER BY CreatedAt ASC, Id ASC;";
                cCmd.Parameters.AddWithValue("@ids", ids);
                using var cr = cCmd.ExecuteReader();
                while (cr.Read())
                {
                    long nid = cr.GetInt64(1);
                    if (!map.TryGetValue(nid, out var target)) continue;
                    target.Comments.Add(new NotificationCommentItem
                    {
                        Id = cr.GetInt64(0),
                        NotificationId = nid,
                        AuthorLogin = cr.IsDBNull(2) ? "" : cr.GetString(2),
                        AuthorName = cr.IsDBNull(3) ? "" : cr.GetString(3),
                        AuthorRole = cr.IsDBNull(4) ? "" : cr.GetString(4),
                        CommentText = cr.IsDBNull(5) ? "" : cr.GetString(5),
                        CreatedAt = cr.GetDateTime(6)
                    });
                }
                foreach (var item in list)
                    item.RefreshCommentMeta();
            }
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
        catch { }

        return list;
    }

    public static void MarkAsRead(long notificationId, string userLogin)
    {
        if (notificationId <= 0 || string.IsNullOrWhiteSpace(userLogin)) return;
        try
        {
            EnsureTables();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO app_notification_reads (NotificationId, UserLogin)
                VALUES (@id, @login)
                ON CONFLICT (NotificationId, UserLogin) DO NOTHING;";
            cmd.Parameters.AddWithValue("@id", notificationId);
            cmd.Parameters.AddWithValue("@login", userLogin.Trim());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
        catch { }
    }

    public static void DismissForUser(long notificationId, string userLogin)
    {
        if (notificationId <= 0 || string.IsNullOrWhiteSpace(userLogin)) return;
        try
        {
            EnsureTables();
            string cleanLogin = userLogin.Trim();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO app_notification_reads (NotificationId, UserLogin)
                VALUES (@id, @login)
                ON CONFLICT (NotificationId, UserLogin) DO NOTHING;

                INSERT INTO app_notification_dismissals (NotificationId, UserLogin)
                VALUES (@id, @login)
                ON CONFLICT (NotificationId, UserLogin) DO NOTHING;";
            cmd.Parameters.AddWithValue("@id", notificationId);
            cmd.Parameters.AddWithValue("@login", cleanLogin);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
        catch { }
    }

    public static NotificationCommentItem? AddComment(
        long notificationId,
        string commentText,
        string? authorLoginOverride = null,
        string? authorNameOverride = null,
        string? authorRoleOverride = null)
    {
        string text = (commentText ?? "").Trim();
        if (notificationId <= 0 || text.Length == 0) return null;

        try
        {
            EnsureTables();
            var user = UserService.CurrentUser;
            string login = authorLoginOverride ?? (!string.IsNullOrWhiteSpace(user?.Login) ? user.Login : Environment.UserName);
            string fullName = authorNameOverride ?? (!string.IsNullOrWhiteSpace(user?.FullName) ? user.FullName : login);
            string role = authorRoleOverride ?? (user?.Role ?? "");

            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO app_notification_comments (NotificationId, AuthorLogin, AuthorName, AuthorRole, CommentText)
                VALUES (@nid, @login, @name, @role, @txt)
                RETURNING Id, CreatedAt;";
            cmd.Parameters.AddWithValue("@nid", notificationId);
            cmd.Parameters.AddWithValue("@login", login);
            cmd.Parameters.AddWithValue("@name", fullName);
            cmd.Parameters.AddWithValue("@role", role);
            cmd.Parameters.AddWithValue("@txt", text);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            var created = new NotificationCommentItem
            {
                Id = r.GetInt64(0),
                NotificationId = notificationId,
                AuthorLogin = login,
                AuthorName = fullName,
                AuthorRole = role,
                CommentText = text,
                CreatedAt = r.GetDateTime(1)
            };

            DatabaseService.NotifyDatabaseUpdated("app_notification_comments");
            AuditLogService.Log("Уведомления", "Комментарий к уведомлению", $"ID {notificationId}: {text}");
            return created;
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static void MarkAllAsRead(string userLogin, string userRole)
    {
        if (string.IsNullOrWhiteSpace(userLogin) || string.IsNullOrWhiteSpace(userRole)) return;
        try
        {
            EnsureTables();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO app_notification_reads (NotificationId, UserLogin)
                SELECT n.Id, @login
                FROM app_notifications n
                WHERE (
                    LOWER(TRIM(n.TargetRoles)) = 'all'
                    OR (',' || LOWER(n.TargetRoles) || ',') LIKE ('%,' || LOWER(@role) || ',%')
                )
                  AND LOWER(TRIM(n.CreatedByLogin)) <> LOWER(TRIM(@login))
                ON CONFLICT (NotificationId, UserLogin) DO NOTHING;";
            cmd.Parameters.AddWithValue("@login", userLogin.Trim());
            cmd.Parameters.AddWithValue("@role", userRole.Trim());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
        catch { }
    }
}
