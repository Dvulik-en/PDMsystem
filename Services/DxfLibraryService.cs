using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace BKMsystem.Services;

public sealed class DxfCatalogEntry
{
    public long Id { get; set; }
    public string FileName { get; set; } = "";
    public string FileStem { get; set; } = "";
    public string NormalizedCode { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public double Thickness { get; set; }
    public string SteelGrade { get; set; } = "";
}

public sealed class DxfSyncProgress
{
    public int Scanned { get; set; }
    public int Total { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public string CurrentFile { get; set; } = "";
}

public sealed class DxfSyncResult
{
    public int TotalInDb { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public int Removed { get; set; }
    public int Errors { get; set; }
}

/// <summary>
/// Постоянная база чертежей DXF в PostgreSQL с инкрементальной синхронизацией:
/// - позволяет искать DXF за миллисекунды без перебора сетевого диска Y:\ каждый раз;
/// - при повторной синхронизации пропускает неизменившиеся файлы по (FileSize, SourceLastWriteUtc)
///   и догружает только новые или обновлённые;
/// - при fallback-поиске на диске автоматически пополняет базу найденными файлами.
/// </summary>
public sealed class DxfLibraryService
{
    public const string SourceFolderSettingKey = "DxfSourceFolder";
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
                    CREATE TABLE IF NOT EXISTS dxf_library (
                        Id BIGSERIAL PRIMARY KEY,
                        FileName TEXT NOT NULL,
                        FileStem TEXT NOT NULL,
                        NormalizedCode TEXT NOT NULL,
                        SourcePath TEXT UNIQUE NOT NULL,
                        Thickness DOUBLE PRECISION DEFAULT 0,
                        SteelGrade TEXT NOT NULL DEFAULT '',
                        FileSize BIGINT NOT NULL DEFAULT 0,
                        SourceLastWriteUtc TIMESTAMP NOT NULL,
                        ContentBytes BYTEA NOT NULL,
                        IndexedAt TIMESTAMP NOT NULL DEFAULT now()
                    );
                    CREATE INDEX IF NOT EXISTS idx_dxf_library_normcode ON dxf_library (NormalizedCode);
                    CREATE INDEX IF NOT EXISTS idx_dxf_library_stem ON dxf_library (FileStem);";
                cmd.ExecuteNonQuery();
                _tableReady = true;
            }
            catch
            {
                // Оффлайн — повторим при следующем вызове
            }
        }
    }

    public static string GetConfiguredSourceFolder()
    {
        var repo = new NestingRepository();
        string? saved = repo.GetSetting(SourceFolderSettingKey);
        return !string.IsNullOrWhiteSpace(saved) ? saved.Trim() : @"Y:\";
    }

    public static void SetConfiguredSourceFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        new NestingRepository().SetSetting(SourceFolderSettingKey, folderPath.Trim());
    }

    public static (int FileCount, long TotalBytes, DateTime? LastSyncUtc) GetStats()
    {
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(FileSize), 0), MAX(IndexedAt) FROM dxf_library;";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return (0, 0, null);
            int count = Convert.ToInt32(r.GetInt64(0));
            long bytes = r.IsDBNull(1) ? 0 : Convert.ToInt64(r.GetValue(1));
            DateTime? last = r.IsDBNull(2) ? null : r.GetDateTime(2);
            return (count, bytes, last);
        }
        catch
        {
            return (0, 0, null);
        }
    }

    public static List<DxfCatalogEntry> GetCatalogIndex()
    {
        var list = new List<DxfCatalogEntry>();
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, FileName, FileStem, NormalizedCode, SourcePath, Thickness, SteelGrade FROM dxf_library;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new DxfCatalogEntry
                {
                    Id = r.GetInt64(0),
                    FileName = r.IsDBNull(1) ? "" : r.GetString(1),
                    FileStem = r.IsDBNull(2) ? "" : r.GetString(2),
                    NormalizedCode = r.IsDBNull(3) ? "" : r.GetString(3),
                    SourcePath = r.IsDBNull(4) ? "" : r.GetString(4),
                    Thickness = r.IsDBNull(5) ? 0 : r.GetDouble(5),
                    SteelGrade = r.IsDBNull(6) ? "" : r.GetString(6)
                });
            }
        }
        catch { }
        return list;
    }

    public static Dictionary<long, byte[]> GetContentsByIds(IEnumerable<long> ids)
    {
        var dict = new Dictionary<long, byte[]>();
        var arr = ids.Distinct().ToArray();
        if (arr.Length == 0) return dict;

        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, ContentBytes FROM dxf_library WHERE Id = ANY(@ids);";
            cmd.Parameters.AddWithValue("@ids", arr);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!r.IsDBNull(1))
                    dict[r.GetInt64(0)] = (byte[])r.GetValue(1);
            }
        }
        catch { }
        return dict;
    }

    public static string? ExtractToTempCache(long id, string fileName)
    {
        try
        {
            string cacheDir = Path.Combine(Path.GetTempPath(), "BKMsystem", "dxf_cache");
            Directory.CreateDirectory(cacheDir);
            string safeName = NamingService.SanitizeFileName(fileName);
            string targetPath = Path.Combine(cacheDir, $"{id}_{safeName}");
            if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
                return targetPath;

            var dict = GetContentsByIds(new[] { id });
            if (!dict.TryGetValue(id, out var bytes) || bytes.Length == 0)
                return null;

            File.WriteAllBytes(targetPath, bytes);
            return targetPath;
        }
        catch
        {
            return null;
        }
    }

    public static void UpsertSingleFile(string fullPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return;
            EnsureTable();
            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length == 0) return;

            string normPath = NormalizeSourcePath(fi.FullName);
            DateTime lwUtc = DateTime.SpecifyKind(fi.LastWriteTimeUtc, DateTimeKind.Utc);

            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();

            string targetSourcePath = normPath;
            using (var check = conn.CreateCommand())
            {
                check.CommandText = "SELECT SourcePath, SourceLastWriteUtc FROM dxf_library WHERE LOWER(SourcePath) = LOWER(@sp) LIMIT 1;";
                check.Parameters.AddWithValue("@sp", normPath);
                using var r = check.ExecuteReader();
                if (r.Read())
                {
                    targetSourcePath = r.GetString(0);
                    var existingUtc = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc);
                    if (lwUtc <= existingUtc.AddSeconds(1.0))
                        return; // В базе уже такая же или более новая версия файла
                }
            }

            byte[] bytes = File.ReadAllBytes(fullPath);
            string stem = Path.GetFileNameWithoutExtension(fi.Name);
            string normCode = BomCodeNormalizer.NormalizeCleanCode(ExtractCodePortion(stem));
            var (th, steel) = ParseThicknessAndSteel(fullPath, stem);

            UpsertRow(conn, null, fi.Name, stem, normCode, targetSourcePath, th, steel, fi.Length, lwUtc, bytes);
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
        catch { }
    }

    public static Task<DxfSyncResult> SyncFolderAsync(
        string rootFolder,
        bool removeDeletedUnderRoot,
        IProgress<DxfSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var result = new DxfSyncResult();
            if (string.IsNullOrWhiteSpace(rootFolder) || !Directory.Exists(rootFolder))
                throw new DirectoryNotFoundException($"Папка с DXF недоступна: {rootFolder}");

            EnsureTable();
            string normRoot = NormalizeSourcePath(rootFolder).TrimEnd('\\', '/');

            var existingMeta = new Dictionary<string, (string DbSourcePath, long FileSize, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
            using (var conn = new NpgsqlConnection(DatabaseService.ConnectionString))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT SourcePath, FileSize, SourceLastWriteUtc FROM dxf_library;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string dbSp = r.GetString(0);
                    string sp = NormalizeSourcePath(dbSp);
                    existingMeta[sp] = (dbSp, r.GetInt64(1), DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc));
                }
            }

            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
            };

            var files = Directory.EnumerateFiles(rootFolder, "*.dxf", enumOptions)
                .Where(f => !Path.GetFileName(f).StartsWith("~$", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var batch = new List<(string FileName, string Stem, string NormCode, string SourcePath, double Th, string Steel, long Size, DateTime LastWriteUtc, byte[] Bytes, bool IsUpdate)>();

            int total = files.Count;
            int scanned = 0;

            void FlushBatch()
            {
                if (batch.Count == 0) return;
                using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
                conn.Open();
                using var tx = conn.BeginTransaction();
                foreach (var b in batch)
                {
                    UpsertRow(conn, tx, b.FileName, b.Stem, b.NormCode, b.SourcePath, b.Th, b.Steel, b.Size, b.LastWriteUtc, b.Bytes);
                    if (b.IsUpdate) result.Updated++;
                    else result.Added++;
                }
                tx.Commit();
                batch.Clear();
            }

            foreach (var filePath in files)
            {
                ct.ThrowIfCancellationRequested();
                scanned++;
                string normPath = NormalizeSourcePath(filePath);
                if (!seenPaths.Add(normPath))
                    continue;

                bool needFlush = false;
                try
                {
                    var fi = new FileInfo(filePath);
                    if (!fi.Exists || fi.Length == 0) continue;

                    DateTime lwUtc = DateTime.SpecifyKind(fi.LastWriteTimeUtc, DateTimeKind.Utc);
                    bool exists = existingMeta.TryGetValue(normPath, out var meta);

                    // Загружаем только: (1) новые файлы или (2) файлы с более новой датой изменения (> 1 сек)
                    if (exists && lwUtc <= meta.LastWriteUtc.AddSeconds(1.0))
                    {
                        result.Unchanged++;
                    }
                    else
                    {
                        byte[] bytes = File.ReadAllBytes(filePath);
                        string stem = Path.GetFileNameWithoutExtension(fi.Name);
                        string normCode = BomCodeNormalizer.NormalizeCleanCode(ExtractCodePortion(stem));
                        var (th, steel) = ParseThicknessAndSteel(filePath, stem);
                        string targetSourcePath = exists ? meta.DbSourcePath : normPath;
                        batch.Add((fi.Name, stem, normCode, targetSourcePath, th, steel, fi.Length, lwUtc, bytes, exists));
                        needFlush = batch.Count >= 50;
                    }
                }
                catch
                {
                    result.Errors++;
                }

                // Сброс батча в БД вынесен наружу, чтобы обрыв сети с PostgreSQL сразу завершал синхронизацию
                // с понятным сообщением, а не глотался в result.Errors на каждом следующем файле.
                if (needFlush)
                {
                    try
                    {
                        FlushBatch();
                    }
                    catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
                    {
                        OfflineSyncService.MarkOffline();
                        throw;
                    }
                }

                if (scanned % 20 == 0 || scanned == total)
                {
                    progress?.Report(new DxfSyncProgress
                    {
                        Scanned = scanned,
                        Total = total,
                        Added = result.Added + batch.Count(x => !x.IsUpdate),
                        Updated = result.Updated + batch.Count(x => x.IsUpdate),
                        Unchanged = result.Unchanged,
                        CurrentFile = Path.GetFileName(filePath)
                    });
                }
            }

            try
            {
                FlushBatch();
            }
            catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
                throw;
            }

            if (removeDeletedUnderRoot)
            {
                var toRemove = existingMeta
                    .Where(kv => IsUnderRoot(kv.Key, normRoot) && !seenPaths.Contains(kv.Key))
                    .Select(kv => kv.Value.DbSourcePath)
                    .ToList();
                if (toRemove.Count > 0)
                {
                    using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
                    conn.Open();
                    using var tx = conn.BeginTransaction();
                    foreach (var rm in toRemove)
                    {
                        using var del = conn.CreateCommand();
                        del.Transaction = tx;
                        del.CommandText = "DELETE FROM dxf_library WHERE SourcePath = @p;";
                        del.Parameters.AddWithValue("@p", rm);
                        result.Removed += del.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
            }

            result.TotalInDb = GetStats().FileCount;
            AuditLogService.Log("Настройки", "Синхронизация базы DXF",
                $"Папка: {rootFolder}; добавлено: {result.Added}, обновлено: {result.Updated}, без изменений: {result.Unchanged}, удалено: {result.Removed}, всего в БД: {result.TotalInDb}");
            if (result.Added > 0 || result.Updated > 0)
            {
                NotificationService.Publish(
                    new[] { "Technologist", "Pdo", "Admin" },
                    "DXF",
                    "Обновлена база DXF",
                    $"Добавлено новых: {result.Added}, обновлено: {result.Updated} (всего в базе: {result.TotalInDb})",
                    navigatePage: "NestingManage",
                    severity: "Info");
            }
            return result;
        }, ct);
    }

    public static void ClearLibrary()
    {
        EnsureTable();
        using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM dxf_library;";
        cmd.ExecuteNonQuery();
        AuditLogService.Log("Настройки", "Очистка базы DXF", "Таблица dxf_library очищена");
    }

    private static void UpsertRow(
        NpgsqlConnection conn, NpgsqlTransaction? tx,
        string fileName, string stem, string normCode, string sourcePath,
        double thickness, string steelGrade, long fileSize, DateTime lastWriteUtc, byte[] bytes)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO dxf_library
                (FileName, FileStem, NormalizedCode, SourcePath, Thickness, SteelGrade, FileSize, SourceLastWriteUtc, ContentBytes, IndexedAt)
            VALUES
                (@fn, @st, @nc, @sp, @th, @sg, @sz, @lw, @cb, now())
            ON CONFLICT (SourcePath) DO UPDATE SET
                FileName = EXCLUDED.FileName,
                FileStem = EXCLUDED.FileStem,
                NormalizedCode = EXCLUDED.NormalizedCode,
                Thickness = EXCLUDED.Thickness,
                SteelGrade = EXCLUDED.SteelGrade,
                FileSize = EXCLUDED.FileSize,
                SourceLastWriteUtc = EXCLUDED.SourceLastWriteUtc,
                ContentBytes = EXCLUDED.ContentBytes,
                IndexedAt = now();";
        cmd.Parameters.AddWithValue("@fn", fileName);
        cmd.Parameters.AddWithValue("@st", stem);
        cmd.Parameters.AddWithValue("@nc", normCode);
        cmd.Parameters.AddWithValue("@sp", sourcePath);
        cmd.Parameters.AddWithValue("@th", thickness);
        cmd.Parameters.AddWithValue("@sg", steelGrade ?? "");
        cmd.Parameters.AddWithValue("@sz", fileSize);
        cmd.Parameters.AddWithValue("@lw", DateTime.SpecifyKind(lastWriteUtc, DateTimeKind.Unspecified));
        cmd.Parameters.AddWithValue("@cb", bytes);
        cmd.ExecuteNonQuery();
    }

    private static bool IsUnderRoot(string path, string normRoot)
    {
        if (string.IsNullOrWhiteSpace(normRoot)) return false;
        return path.StartsWith(normRoot + "\\", StringComparison.OrdinalIgnoreCase)
               || string.Equals(path, normRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSourcePath(string p)
    {
        try
        {
            string res = Path.GetFullPath(p).Replace('/', '\\');
            if (res.Length >= 2 && res[1] == ':')
                res = char.ToUpperInvariant(res[0]) + res[1..];
            return res;
        }
        catch
        {
            string res = (p ?? "").Trim().Replace('/', '\\');
            if (res.Length >= 2 && res[1] == ':')
                res = char.ToUpperInvariant(res[0]) + res[1..];
            return res;
        }
    }

    public static string ExtractCodePortion(string stem)
    {
        int idx = stem.IndexOf(" - ", StringComparison.Ordinal);
        return idx > 0 ? stem[..idx].Trim() : stem;
    }

    private static (double Thickness, string SteelGrade) ParseThicknessAndSteel(string fullPath, string stem)
    {
        double th = 0;
        var mStem = Regex.Match(stem, @"^(\d+(?:[.,]\d+)?)_");
        if (mStem.Success)
            double.TryParse(mStem.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out th);

        string parentName = Path.GetFileName(Path.GetDirectoryName(fullPath) ?? "") ?? "";
        if (th <= 0)
        {
            var mDir = Regex.Match(parentName, @"(\d+(?:[.,]\d+)?)\s*(?:мм|mm)", RegexOptions.IgnoreCase);
            if (mDir.Success)
                double.TryParse(mDir.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out th);
        }

        string steel = "";
        foreach (var candidate in new[] { "09Г2С", "Ст3", "20Х23Н18", "12Х18Н10Т", "08Х18Н10", "Hardox", "Сталь20", "Сталь35", "Сталь45", "Сталь40Х" })
        {
            if (parentName.Contains(candidate, StringComparison.OrdinalIgnoreCase) || stem.Contains(candidate, StringComparison.OrdinalIgnoreCase))
            {
                steel = candidate;
                break;
            }
        }
        return (th, steel);
    }
}
