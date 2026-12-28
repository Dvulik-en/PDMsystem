using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace BKMsystem.Services;

public sealed class AppUpdateInfo
{
    public long Id { get; set; }
    public string Version { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public DateTime PublishedAt { get; set; }
    public string PublishedBy { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileSizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string? NetworkPath { get; set; }
    public bool HasDbPayload { get; set; }

    public string SizeText => FileSizeBytes >= 1024 * 1024
        ? $"{FileSizeBytes / (1024.0 * 1024.0):0.0} МБ"
        : FileSizeBytes >= 1024
            ? $"{FileSizeBytes / 1024.0:0} КБ"
            : $"{FileSizeBytes} Б";
}

/// <summary>
/// Централизованное обновление CutFlow MES без переустановки у пользователей.
/// Работает напрямую через PostgreSQL (подходит в том числе для клиентов через Kerio VPN),
/// с опциональной поддержкой сетевого пути (UNC).
/// </summary>
public static class AppUpdateService
{
    private static bool _tableReady;
    private static readonly object _initLock = new();

    public static string CurrentVersion
    {
        get
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            if (ver == null) return "1.0.0";
            return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }
    }

    public static void EnsureTable()
    {
        if (_tableReady) return;
        lock (_initLock)
        {
            if (_tableReady) return;
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS app_updates (
                    Id BIGSERIAL PRIMARY KEY,
                    Version TEXT NOT NULL,
                    ReleaseNotes TEXT NOT NULL DEFAULT '',
                    PublishedAt TIMESTAMP NOT NULL DEFAULT now(),
                    PublishedBy TEXT NOT NULL DEFAULT '',
                    FileName TEXT NOT NULL DEFAULT 'update.zip',
                    FileSizeBytes BIGINT NOT NULL DEFAULT 0,
                    Sha256 TEXT NOT NULL DEFAULT '',
                    NetworkPath TEXT NULL,
                    Payload BYTEA NULL
                );
                CREATE INDEX IF NOT EXISTS idx_app_updates_id ON app_updates (Id DESC);

                CREATE OR REPLACE FUNCTION notify_table_update() RETURNS trigger AS $$
                BEGIN
                    PERFORM pg_notify('table_updated', lower(TG_TABLE_NAME));
                    RETURN NULL;
                END;
                $$ LANGUAGE plpgsql;

                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_app_updates') THEN
                        CREATE TRIGGER trg_notify_app_updates AFTER INSERT OR UPDATE OR DELETE ON app_updates
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                END $$;";
            cmd.ExecuteNonQuery();
            _tableReady = true;
        }
    }

    public static int CompareVersions(string a, string b)
    {
        if (Version.TryParse(NormalizeVersion(a), out var va) && Version.TryParse(NormalizeVersion(b), out var vb))
            return va.CompareTo(vb);
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeVersion(string v)
    {
        v = (v ?? "").Trim().TrimStart('v', 'V');
        var parts = v.Split('.');
        return parts.Length switch
        {
            1 => $"{parts[0]}.0.0",
            2 => $"{parts[0]}.{parts[1]}.0",
            _ => string.Join(".", parts.Take(3))
        };
    }

    public static AppUpdateInfo? GetLatestUpdate()
    {
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT Id, Version, ReleaseNotes, PublishedAt, PublishedBy, FileName, FileSizeBytes, Sha256, NetworkPath, (Payload IS NOT NULL)
                FROM app_updates
                ORDER BY Id DESC
                LIMIT 1;";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new AppUpdateInfo
            {
                Id = r.GetInt64(0),
                Version = r.GetString(1),
                ReleaseNotes = r.IsDBNull(2) ? "" : r.GetString(2),
                PublishedAt = r.GetDateTime(3),
                PublishedBy = r.IsDBNull(4) ? "" : r.GetString(4),
                FileName = r.IsDBNull(5) ? "update.zip" : r.GetString(5),
                FileSizeBytes = r.IsDBNull(6) ? 0 : r.GetInt64(6),
                Sha256 = r.IsDBNull(7) ? "" : r.GetString(7),
                NetworkPath = r.IsDBNull(8) ? null : r.GetString(8),
                HasDbPayload = !r.IsDBNull(9) && r.GetBoolean(9)
            };
        }
        catch
        {
            return null;
        }
    }

    public static bool IsNewerAvailable(AppUpdateInfo? latest) =>
        latest != null && CompareVersions(latest.Version, CurrentVersion) > 0;

    /// <summary>
    /// Упаковать основные файлы текущего запускаемого приложения (BKMsystem.exe, BKMsystem.dll и др.)
    /// в компактный .zip патч и загрузить его в PostgreSQL.
    /// </summary>
    public static (bool Ok, string Message) PublishCurrentAppPatch(string version, string releaseNotes, string? sourceDirOverride = null)
    {
        string sourceDir = string.IsNullOrWhiteSpace(sourceDirOverride)
            ? AppContext.BaseDirectory
            : sourceDirOverride.Trim();

        if (!Directory.Exists(sourceDir))
            return (false, $"Папка не найдена: {sourceDir}");

        string tempZip = Path.Combine(Path.GetTempPath(), $"CutFlow_patch_{Guid.NewGuid():N}.zip");
        try
        {
            // Пакуем ТОЛЬКО BKMsystem.dll (без BKMsystem.runtimeconfig.json / BKMsystem.deps.json / BKMsystem.exe),
            // чтобы не сломать self-contained установку и не вызывать запрос «установите .NET 10» на клиентах.
            string[] coreFiles =
            {
                "BKMsystem.dll"
            };

            int added = 0;
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                foreach (var name in coreFiles)
                {
                    string full = Path.Combine(sourceDir, name);
                    if (File.Exists(full))
                    {
                        zip.CreateEntryFromFile(full, name, CompressionLevel.Optimal);
                        added++;
                    }
                }
            }

            if (added == 0)
                return (false, "В указанной папке не найдены файлы BKMsystem.exe / BKMsystem.dll.");

            return PublishZipFile(version, releaseNotes, tempZip);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    /// <summary>Загрузить готовый .zip файл обновления в PostgreSQL.</summary>
    public static (bool Ok, string Message) PublishZipFile(string version, string releaseNotes, string zipPath)
    {
        version = NormalizeVersion(version);
        if (string.IsNullOrWhiteSpace(version) || !Version.TryParse(version, out _))
            return (false, "Укажите корректный номер версии, например: 1.0.1");
        if (!File.Exists(zipPath))
            return (false, "Файл обновления не найден.");

        try
        {
            EnsureTable();
            byte[] payload = File.ReadAllBytes(zipPath);
            string sha = Convert.ToHexString(SHA256.HashData(payload));
            string fileName = Path.GetFileName(zipPath);
            if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                fileName = $"CutFlow_{version}.zip";

            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO app_updates (Version, ReleaseNotes, PublishedBy, FileName, FileSizeBytes, Sha256, Payload)
                VALUES (@v, @rn, @by, @fn, @sz, @sha, @p);";
            cmd.Parameters.AddWithValue("@v", version);
            cmd.Parameters.AddWithValue("@rn", (releaseNotes ?? "").Trim());
            cmd.Parameters.AddWithValue("@by", UserService.CurrentUser?.FullName ?? "Администратор");
            cmd.Parameters.AddWithValue("@fn", fileName);
            cmd.Parameters.AddWithValue("@sz", (long)payload.Length);
            cmd.Parameters.AddWithValue("@sha", sha);
            cmd.Parameters.AddWithValue("@p", payload);
            cmd.ExecuteNonQuery();

            AuditLogService.Log("Обновления", "Публикация обновления", $"Версия {version} ({payload.Length / (1024.0 * 1024.0):0.0} МБ)");
            NotificationService.PublishSync(
                new[] { "Pdo", "Technologist", "Accountant", "Operator", "Master", "Director", "Admin" },
                "Обновление",
                $"Доступна версия {version}",
                string.IsNullOrWhiteSpace(releaseNotes)
                    ? "Нажмите «Обновить» в верхней части окна, чтобы установить новую версию."
                    : releaseNotes,
                severity: "Action");
            DatabaseService.NotifyDatabaseUpdated("app_updates");

            return (true, $"✔ Версия {version} опубликована ({payload.Length / (1024.0 * 1024.0):0.0} МБ). Все клиенты получат уведомление.");
        }
        catch (Exception ex)
        {
            return (false, "Ошибка публикации обновления: " + ex.Message);
        }
    }

    /// <summary>Опубликовать ссылку на сетевой .zip (для очень больших обновлений с ресурсами).</summary>
    public static (bool Ok, string Message) PublishNetworkPath(string version, string releaseNotes, string networkZipPath)
    {
        version = NormalizeVersion(version);
        if (string.IsNullOrWhiteSpace(version) || !Version.TryParse(version, out _))
            return (false, "Укажите корректный номер версии, например: 1.0.1");
        if (string.IsNullOrWhiteSpace(networkZipPath))
            return (false, "Укажите сетевой путь к .zip архиву.");

        try
        {
            EnsureTable();
            long size = File.Exists(networkZipPath) ? new FileInfo(networkZipPath).Length : 0;
            string sha = File.Exists(networkZipPath)
                ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(networkZipPath)))
                : "";

            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO app_updates (Version, ReleaseNotes, PublishedBy, FileName, FileSizeBytes, Sha256, NetworkPath, Payload)
                VALUES (@v, @rn, @by, @fn, @sz, @sha, @np, NULL);";
            cmd.Parameters.AddWithValue("@v", version);
            cmd.Parameters.AddWithValue("@rn", (releaseNotes ?? "").Trim());
            cmd.Parameters.AddWithValue("@by", UserService.CurrentUser?.FullName ?? "Администратор");
            cmd.Parameters.AddWithValue("@fn", Path.GetFileName(networkZipPath));
            cmd.Parameters.AddWithValue("@sz", size);
            cmd.Parameters.AddWithValue("@sha", sha);
            cmd.Parameters.AddWithValue("@np", networkZipPath.Trim());
            cmd.ExecuteNonQuery();

            DatabaseService.NotifyDatabaseUpdated("app_updates");
            return (true, $"✔ Версия {version} опубликована (сетевой путь: {networkZipPath}).");
        }
        catch (Exception ex)
        {
            return (false, "Ошибка публикации: " + ex.Message);
        }
    }

    /// <summary>
    /// Скачивает указанное обновление, проверяет SHA-256, распаковывает во временную папку
    /// и запускает автономный скрипт замены файлов с последующим перезапуском CutFlow MES.
    /// </summary>
    public static (bool Ok, string Message) DownloadAndLaunchUpdater(AppUpdateInfo update)
    {
        try
        {
            string workRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BKMsystem", "update");
            string extractDir = Path.Combine(workRoot, "staging");
            string zipPath = Path.Combine(workRoot, $"update_{update.Version}.zip");

            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
            Directory.CreateDirectory(workRoot);
            Directory.CreateDirectory(extractDir);

            byte[]? payload = null;
            if (update.HasDbPayload)
            {
                using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Payload FROM app_updates WHERE Id = @id;";
                cmd.Parameters.AddWithValue("@id", update.Id);
                payload = cmd.ExecuteScalar() as byte[];
            }
            else if (!string.IsNullOrWhiteSpace(update.NetworkPath) && File.Exists(update.NetworkPath))
            {
                payload = File.ReadAllBytes(update.NetworkPath);
            }

            if (payload == null || payload.Length == 0)
                return (false, "Не удалось скачать пакет обновления.");

            if (!string.IsNullOrWhiteSpace(update.Sha256))
            {
                string actualSha = Convert.ToHexString(SHA256.HashData(payload));
                if (!actualSha.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                    return (false, "Контрольная сумма пакета обновления не совпадает.");
            }

            File.WriteAllBytes(zipPath, payload);
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            string targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string exeName = Path.GetFileName(Environment.ProcessPath ?? Path.Combine(targetDir, "BKMsystem.exe"));
            string exePath = Path.Combine(targetDir, exeName);
            int pid = Environment.ProcessId;

            string scriptPath = Path.Combine(workRoot, "apply_update.cmd");
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 >nul");
            sb.AppendLine(":waitloop");
            sb.AppendLine($"tasklist /FI \"PID eq {pid}\" 2>NUL | find /I \"{pid}\" >NUL");
            sb.AppendLine("if \"%ERRORLEVEL%\"==\"0\" (");
            sb.AppendLine("    timeout /t 1 /nobreak >nul");
            sb.AppendLine("    goto waitloop");
            sb.AppendLine(")");
            sb.AppendLine($"xcopy /E /Y /I \"{extractDir}\\*\" \"{targetDir}\\\" >nul");
            sb.AppendLine($"start \"\" \"{exePath}\"");
            sb.AppendLine($"rmdir /S /Q \"{extractDir}\" >nul 2>&1");
            sb.AppendLine($"del /F /Q \"{zipPath}\" >nul 2>&1");
            sb.AppendLine("exit /b 0");
            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C \"\"{scriptPath}\"\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            return (true, "Обновление загружено. Программа перезапустится автоматически.");
        }
        catch (Exception ex)
        {
            return (false, "Ошибка установки обновления: " + ex.Message);
        }
    }
}
