using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;

namespace BKMsystem.Services;

/// <summary>
/// Автоматическое обслуживание базы данных PostgreSQL:
/// 1) Ежедневное резервное копирование (pg_dump -F c -Z 9) с ротацией старых архивов.
/// 2) Ежедневная очистка старых записей app_notifications и activity_logs старше 90 дней.
/// </summary>
public static class DatabaseMaintenanceService
{
    public const string BackupFolderKey = "BackupFolder";
    public const string BackupAutoEnabledKey = "BackupAutoEnabled";
    public const string BackupRetentionDaysKey = "BackupRetentionDays";
    public const string BackupLastSuccessDateKey = "BackupLastSuccessDate";
    public const string BackupLastSummaryKey = "BackupLastSummary";
    public const string MaintenanceLastCleanupDateKey = "MaintenanceLastCleanupDate";

    private static bool _schedulerStarted;
    private static readonly object _schedulerLock = new();

    public static string GetDefaultBackupFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CutFlowMES", "Backups");

    public static string GetConfiguredBackupFolder()
    {
        string? saved = new NestingRepository().GetSetting(BackupFolderKey);
        return !string.IsNullOrWhiteSpace(saved) ? saved.Trim() : GetDefaultBackupFolder();
    }

    public static void SetConfiguredBackupFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        new NestingRepository().SetSetting(BackupFolderKey, folderPath.Trim());
    }

    public static bool GetAutoBackupEnabled()
    {
        string? raw = new NestingRepository().GetSetting(BackupAutoEnabledKey);
        return string.IsNullOrWhiteSpace(raw) || raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    public static void SetAutoBackupEnabled(bool enabled)
    {
        new NestingRepository().SetSetting(BackupAutoEnabledKey, enabled ? "1" : "0");
    }

    public static int GetBackupRetentionDays()
    {
        string? raw = new NestingRepository().GetSetting(BackupRetentionDaysKey);
        return int.TryParse(raw, out int d) && d >= 1 ? Math.Clamp(d, 1, 365) : 30;
    }

    public static string GetLastBackupSummary()
    {
        string? s = new NestingRepository().GetSetting(BackupLastSummaryKey);
        return !string.IsNullOrWhiteSpace(s) ? s : "Резервная копия ещё не создавалась.";
    }

    public static string? FindPgDumpPath()
    {
        try
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = Path.Combine(dir.Trim(), "pg_dump.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }

            foreach (var root in new[]
                     {
                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL"),
                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PostgreSQL")
                     })
            {
                if (!Directory.Exists(root)) continue;
                var versionDirs = Directory.GetDirectories(root)
                    .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var vDir in versionDirs)
                {
                    string binDump = Path.Combine(vDir, "bin", "pg_dump.exe");
                    if (File.Exists(binDump)) return binDump;
                }
                foreach (var vDir in versionDirs)
                {
                    string pgAdminDump = Path.Combine(vDir, "pgAdmin 4", "runtime", "pg_dump.exe");
                    if (File.Exists(pgAdminDump)) return pgAdminDump;
                }
            }
        }
        catch { }
        return null;
    }

    public static Task<(bool Ok, string Message, string? FilePath)> RunBackupAsync(
        string? targetFolderOverride = null,
        int? retentionDaysOverride = null)
    {
        return Task.Run(async () =>
        {
            string? pgDump = FindPgDumpPath();
            if (string.IsNullOrWhiteSpace(pgDump))
            {
                return (false,
                    "Утилита pg_dump.exe не найдена на этом ПК (установите PostgreSQL Client Tools или запускайте бэкап на сервере).",
                    (string?)null);
            }

            string targetDir = !string.IsNullOrWhiteSpace(targetFolderOverride)
                ? targetFolderOverride.Trim()
                : GetConfiguredBackupFolder();
            int keepDays = retentionDaysOverride ?? GetBackupRetentionDays();

            Directory.CreateDirectory(targetDir);
            string fileName = $"cutflow_backup_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.dump";
            string outPath = Path.Combine(targetDir, fileName);

            try
            {
                var csb = new NpgsqlConnectionStringBuilder(DatabaseService.ConnectionString);
                var psi = new ProcessStartInfo
                {
                    FileName = pgDump,
                    Arguments = $"-h \"{csb.Host}\" -p {csb.Port} -U \"{csb.Username}\" -d \"{csb.Database}\" -F c -Z 9 -f \"{outPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                if (!string.IsNullOrEmpty(csb.Password))
                    psi.Environment["PGPASSWORD"] = csb.Password;

                using var proc = Process.Start(psi);
                if (proc == null)
                    return (false, "Не удалось запустить процесс pg_dump.exe.", (string?)null);

                var stderrTask = proc.StandardError.ReadToEndAsync();
                bool exited = await Task.Run(() => proc.WaitForExit(10 * 60 * 1000));
                if (!exited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    TryDeleteFile(outPath);
                    return (false, "Таймаут резервного копирования (более 10 минут).", (string?)null);
                }

                string stderr = await stderrTask;
                if (proc.ExitCode != 0 || !File.Exists(outPath) || new FileInfo(outPath).Length == 0)
                {
                    TryDeleteFile(outPath);
                    string errShort = string.IsNullOrWhiteSpace(stderr) ? $"код {proc.ExitCode}" : stderr.Trim();
                    if (errShort.Length > 260) errShort = errShort[..260] + "…";
                    return (false, $"Ошибка pg_dump: {errShort}", (string?)null);
                }

                long sizeBytes = new FileInfo(outPath).Length;
                int pruned = PruneOldBackups(targetDir, keepDays);

                double mb = sizeBytes / (1024.0 * 1024.0);
                string sizeText = mb >= 0.1 ? $"{mb:F2} МБ" : $"{sizeBytes / 1024.0:F0} КБ";
                string summary = $"{DateTime.Now:dd.MM.yyyy HH:mm} · {sizeText} · {fileName}";

                var repo = new NestingRepository();
                repo.SetSetting(BackupLastSuccessDateKey, DateTime.Today.ToString("yyyy-MM-dd"));
                repo.SetSetting(BackupLastSummaryKey, summary);

                AuditLogService.Log("Обслуживание", "Резервное копирование БД",
                    $"{fileName} ({sizeText}), удалено старых архивов: {pruned}");

                string prunedNote = pruned > 0 ? $" Удалено старых архивов: {pruned}." : "";
                return (true, $"✔ Бэкап создан: {fileName} ({sizeText}).{prunedNote}", outPath);
            }
            catch (Exception ex)
            {
                TryDeleteFile(outPath);
                return (false, "Ошибка резервного копирования: " + ex.Message, (string?)null);
            }
        });
    }

    public static int PruneOldBackups(string folder, int keepDays)
    {
        int deleted = 0;
        try
        {
            if (!Directory.Exists(folder) || keepDays <= 0) return 0;
            DateTime cutoffUtc = DateTime.UtcNow.AddDays(-keepDays);
            foreach (var file in Directory.GetFiles(folder, "cutflow_backup_*.dump"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch { }
            }
        }
        catch { }
        return deleted;
    }

    public static Task<(int DeletedNotifications, int DeletedLogs)> RunRetentionCleanupAsync(int keepDays = 90)
    {
        return Task.Run(() =>
        {
            int days = Math.Clamp(keepDays, 1, 3650);
            int delNotif = 0;
            int delLogs = 0;

            try
            {
                NotificationService.EnsureTables();
                AuditLogService.EnsureTable();

                using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
                conn.Open();

                using (var cmdN = conn.CreateCommand())
                {
                    cmdN.CommandText = "DELETE FROM app_notifications WHERE CreatedAt < now() - make_interval(days => @d);";
                    cmdN.Parameters.AddWithValue("@d", days);
                    delNotif = cmdN.ExecuteNonQuery();
                }

                using (var cmdL = conn.CreateCommand())
                {
                    cmdL.CommandText = "DELETE FROM activity_logs WHERE CreatedAt < now() - make_interval(days => @d);";
                    cmdL.Parameters.AddWithValue("@d", days);
                    delLogs = cmdL.ExecuteNonQuery();
                }

                new NestingRepository().SetSetting(MaintenanceLastCleanupDateKey, DateTime.Today.ToString("yyyy-MM-dd"));

                if (delNotif > 0 || delLogs > 0)
                {
                    AuditLogService.Log("Обслуживание", "Ротация старых записей",
                        $"Старше {days} дн.: удалено уведомлений — {delNotif}, записей журнала — {delLogs}");
                }
            }
            catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
            }
            catch { }

            return (delNotif, delLogs);
        });
    }

    public static void EnsureDailySchedulerStarted()
    {
        lock (_schedulerLock)
        {
            if (_schedulerStarted) return;
            _schedulerStarted = true;
        }

        _ = Task.Run(async () =>
        {
            // Даём приложению спокойно загрузиться и не тормозим старт
            await Task.Delay(TimeSpan.FromSeconds(25));

            while (true)
            {
                try
                {
                    string todayKey = DateTime.Today.ToString("yyyy-MM-dd");
                    var repo = new NestingRepository();

                    string? lastCleanup = repo.GetSetting(MaintenanceLastCleanupDateKey);
                    if (!string.Equals(lastCleanup, todayKey, StringComparison.Ordinal))
                    {
                        await RunRetentionCleanupAsync(90);
                    }

                    if (GetAutoBackupEnabled())
                    {
                        string? lastBackup = repo.GetSetting(BackupLastSuccessDateKey);
                        if (!string.Equals(lastBackup, todayKey, StringComparison.Ordinal) && FindPgDumpPath() != null)
                        {
                            await RunBackupAsync();
                        }
                    }
                }
                catch { }

                await Task.Delay(TimeSpan.FromHours(4));
            }
        });
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
