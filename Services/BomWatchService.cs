using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BKMsystem.Services;

/// <summary>
/// Бережный мониторинг папок с ведомостями (XLSX/XLSM).
/// - Не нагружает и не вешает приложение при отключённых сетевых дисках (проверка доступности с таймаутом 2 сек).
/// - Запоминает корневые папки заказов, из которых уже загружались ведомости.
/// - По кнопке «Обновить ведомости» или раз в 15 минут в фоне проверяет новые / изменённые файлы
///   и рассылает уведомление ролям ПДО / Технолог / Администратор.
/// </summary>
public static class BomWatchService
{
    private static readonly string StateFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BKMsystem", "bom_watch.json");

    private static readonly object _lock = new();
    private static Timer? _timer;
    private static BomWatchState? _state;

    private sealed class BomWatchState
    {
        public List<string> Folders { get; set; } = new();
        public Dictionary<string, long> FileTicks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed record BomCheckResult(int NewCount, int UpdatedCount, int OfflineFolders, List<string> FoldersToReparse, string Summary);

    private static BomWatchState LoadState()
    {
        lock (_lock)
        {
            if (_state != null) return _state;
            try
            {
                if (File.Exists(StateFile))
                    _state = JsonSerializer.Deserialize<BomWatchState>(File.ReadAllText(StateFile)) ?? new();
                else
                    _state = new();
            }
            catch
            {
                _state = new();
            }
            return _state;
        }
    }

    private static void SaveState()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
                File.WriteAllText(StateFile, JsonSerializer.Serialize(_state ?? new BomWatchState()));
            }
            catch { }
        }
    }

    public static void RegisterWatchedFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string normalized = folderPath.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var st = LoadState();
        lock (_lock)
        {
            if (!st.Folders.Any(f => f.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                st.Folders.Add(normalized);
        }
        SaveState();
    }

    public static void EnsureBackgroundWatcherStarted()
    {
        lock (_lock)
        {
            if (_timer != null) return;
            // Бережная проверка раз в 15 минут (первая — через 2 минуты после старта)
            _timer = new Timer(_ => _ = CheckForUpdatesAsync(triggerReparse: false), null,
                TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(15));
        }
    }

    /// <summary>Быстрая проверка доступности папки с таймаутом 2 секунды, чтобы отключённые сетевые диски не вешали поток.</summary>
    private static bool IsDirectoryReachable(string path, int timeoutMs = 2000)
    {
        try
        {
            var t = Task.Run(() => Directory.Exists(path));
            return t.Wait(timeoutMs) && t.Result;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<BomCheckResult> CheckForUpdatesAsync(bool triggerReparse)
    {
        return await Task.Run(() =>
        {
            var st = LoadState();
            List<string> folders;
            lock (_lock) { folders = st.Folders.ToList(); }

            if (folders.Count == 0)
                return new BomCheckResult(0, 0, 0, new(), "Нет отслеживаемых папок ведомостей (загрузите заказ через «Настройки» хотя бы раз).");

            int newCount = 0;
            int updatedCount = 0;
            int offlineCount = 0;
            var changedFolders = new List<string>();
            var changedNames = new List<string>();

            foreach (var root in folders)
            {
                if (!IsDirectoryReachable(root))
                {
                    offlineCount++;
                    continue;
                }

                try
                {
                    string prodDir = Path.Combine(root, "Продукция");
                    string scanRoot = Directory.Exists(prodDir) ? prodDir : root;

                    var files = Directory.EnumerateFiles(scanRoot, "*.*", SearchOption.AllDirectories)
                        .Where(f => (f.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xlsm", StringComparison.OrdinalIgnoreCase))
                                    && !Path.GetFileName(f).StartsWith("~$"))
                        .ToList();

                    bool folderChanged = false;
                    foreach (var f in files)
                    {
                        long ticks = File.GetLastWriteTimeUtc(f).Ticks;
                        bool isNew;
                        bool isUpdated = false;
                        lock (_lock)
                        {
                            isNew = !st.FileTicks.TryGetValue(f, out long oldTicks);
                            if (!isNew && ticks > oldTicks) isUpdated = true;
                            if (isNew || isUpdated) st.FileTicks[f] = ticks;
                        }

                        if (isNew) { newCount++; folderChanged = true; if (changedNames.Count < 4) changedNames.Add(Path.GetFileName(f)); }
                        else if (isUpdated) { updatedCount++; folderChanged = true; if (changedNames.Count < 4) changedNames.Add(Path.GetFileName(f)); }
                    }

                    if (folderChanged) changedFolders.Add(root);
                }
                catch
                {
                    offlineCount++;
                }
            }

            if (newCount > 0 || updatedCount > 0)
            {
                SaveState();
                string details = string.Join(", ", changedNames);
                if (newCount + updatedCount > changedNames.Count)
                    details += $" и ещё {newCount + updatedCount - changedNames.Count}";

                NotificationService.PublishSync(
                    new[] { "Pdo", "Technologist", "Admin" },
                    "Ведомости",
                    "Обнаружены новые/обновлённые ведомости",
                    $"Новых: {newCount}, обновлено: {updatedCount} ({details})",
                    navigatePage: "Plan",
                    severity: "Action");

                if (triggerReparse)
                {
                    foreach (var f in changedFolders)
                        BackgroundJobsService.Instance.StartBomParse(f);
                }
            }

            string summary = (newCount == 0 && updatedCount == 0)
                ? (offlineCount > 0
                    ? $"Изменений нет (недоступно папок: {offlineCount})."
                    : "Все ведомости актуальны.")
                : $"Новых: {newCount}, обновлено: {updatedCount}" + (triggerReparse ? " — запущено обновление." : ".");

            return new BomCheckResult(newCount, updatedCount, offlineCount, changedFolders, summary);
        });
    }
}
