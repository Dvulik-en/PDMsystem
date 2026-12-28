using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace BKMsystem.Services;

public class DxfCollectionGroupRequest
{
    public string GroupKey { get; set; } = "";
    public string SubFolderName { get; set; } = "";
    public List<(string DrawingNumber, int Quantity)> Items { get; set; } = new();
}

public class DxfCollectionGroupResult
{
    public string GroupKey { get; set; } = "";
    public List<NestPartItem> MatchedParts { get; set; } = new();
    public List<string> MissingDrawings { get; set; } = new();
}

public class DxfCollectorService
{
    /// <summary>
    /// Индексирует сетевую базу DXF ОДИН раз и собирает файлы сразу по всем группам толщины/материала,
    /// используя точное сопоставление шифров из BomCodeNormalizer (с защитой от чужих исполнений -01/-02 и поддержкой -Ч1/-Ч2).
    /// </summary>
    public async Task<List<DxfCollectionGroupResult>> CollectGroupedDxfFilesAsync(
        IEnumerable<DxfCollectionGroupRequest> groups,
        string networkSourcePath,
        string targetBasePath)
    {
        var groupList = groups.ToList();
        return await Task.Run(() =>
        {
            Directory.CreateDirectory(targetBasePath);

            string effectiveSource = string.IsNullOrWhiteSpace(networkSourcePath) || string.Equals(networkSourcePath, @"Y:\", StringComparison.OrdinalIgnoreCase)
                ? DxfLibraryService.GetConfiguredSourceFolder()
                : networkSourcePath;

            // 1. Быстрый поиск по индексу базы DXF в PostgreSQL (без сканирования сетевого диска)
            var dbIndex = DxfLibraryService.GetCatalogIndex();
            List<(string FullPath, string Stem)>? diskFilesCache = null;

            List<(string FullPath, string Stem)> GetDiskFiles()
            {
                if (diskFilesCache != null) return diskFilesCache;
                if (!Directory.Exists(effectiveSource))
                    return diskFilesCache = new List<(string, string)>();

                var enumOptions = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                };
                diskFilesCache = Directory.GetFiles(effectiveSource, "*.dxf", enumOptions)
                    .Select(path => (FullPath: path, Stem: Path.GetFileNameWithoutExtension(path)))
                    .ToList();
                return diskFilesCache;
            }

            if (dbIndex.Count == 0 && !Directory.Exists(effectiveSource))
                throw new DirectoryNotFoundException($"База DXF пуста и сетевая папка недоступна: {effectiveSource}");

            // Предварительно собираем совпадения из БД, чтобы забрать байты одним батчем
            var dbMatchesByGroupItem = new Dictionary<(string GroupKey, string Drawing), List<DxfCatalogEntry>>();
            var neededDbIds = new List<long>();

            List<DxfCatalogEntry> FindInDb(string drawing)
            {
                var found = dbIndex.Where(f => BomCodeNormalizer.IsMatchingDxfFileName(f.FileStem, drawing)).ToList();
                if (found.Count == 0)
                {
                    string cleanDraw = BomCodeNormalizer.NormalizeCleanCode(drawing);
                    string? altDraw = null;
                    if (cleanDraw.Contains(".А.Д.", StringComparison.OrdinalIgnoreCase))
                        altDraw = System.Text.RegularExpressions.Regex.Replace(cleanDraw, @"\.А\.Д\.", ".А.Г.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    else if (cleanDraw.Contains(".А.Г.", StringComparison.OrdinalIgnoreCase))
                        altDraw = System.Text.RegularExpressions.Regex.Replace(cleanDraw, @"\.А\.Г\.", ".А.Д.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    if (!string.IsNullOrEmpty(altDraw))
                        found = dbIndex.Where(f => BomCodeNormalizer.IsMatchingDxfFileName(f.FileStem, altDraw)).ToList();
                }

                if (found.Count > 1)
                {
                    found = found
                        .GroupBy(m => BomCodeNormalizer.NormalizeCleanCode(ExtractCodePortion(m.FileStem)), StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .ToList();
                }
                return found;
            }

            foreach (var grp in groupList)
            {
                foreach (var item in grp.Items)
                {
                    string drawing = item.DrawingNumber?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(drawing)) continue;
                    var hits = FindInDb(drawing);
                    if (hits.Count > 0)
                    {
                        dbMatchesByGroupItem[(grp.GroupKey, drawing)] = hits;
                        neededDbIds.AddRange(hits.Select(h => h.Id));
                    }
                }
            }

            var dbContents = neededDbIds.Count > 0
                ? DxfLibraryService.GetContentsByIds(neededDbIds)
                : new Dictionary<long, byte[]>();

            var results = new List<DxfCollectionGroupResult>();

            foreach (var grp in groupList)
            {
                string destDir = string.IsNullOrWhiteSpace(grp.SubFolderName)
                    ? targetBasePath
                    : Path.Combine(targetBasePath, SanitizeFolderName(grp.SubFolderName));

                Directory.CreateDirectory(destDir);
                foreach (var oldFile in Directory.GetFiles(destDir, "*.dxf"))
                {
                    try { File.Delete(oldFile); } catch { }
                }

                var grpResult = new DxfCollectionGroupResult { GroupKey = grp.GroupKey };

                foreach (var item in grp.Items)
                {
                    string drawing = item.DrawingNumber?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(drawing))
                        continue;

                    int qty = Math.Max(1, item.Quantity);

                    // 1) Сначала из базы PostgreSQL
                    if (dbMatchesByGroupItem.TryGetValue((grp.GroupKey, drawing), out var dbHits))
                    {
                        bool anyWritten = false;
                        foreach (var hit in dbHits)
                        {
                            if (!dbContents.TryGetValue(hit.Id, out var bytes) || bytes.Length == 0)
                                continue;

                            string baseStem = BomCodeNormalizer.StripQuantitySuffix(hit.FileStem);
                            string newFileName = $"{baseStem} ({qty}шт).dxf";
                            string destFilePath = Path.Combine(destDir, newFileName);
                            File.WriteAllBytes(destFilePath, bytes);
                            grpResult.MatchedParts.Add(new NestPartItem
                            {
                                DxfPath = destFilePath,
                                PartId = drawing,
                                Quantity = qty
                            });
                            anyWritten = true;
                        }
                        if (anyWritten) continue;
                    }

                    // 2) Fallback: добор с сетевого диска + автоматическое пополнение базы dxf_library
                    var diskFiles = GetDiskFiles();
                    var matches = diskFiles
                        .Where(f => BomCodeNormalizer.IsMatchingDxfFileName(f.Stem, drawing))
                        .ToList();

                    if (matches.Count == 0)
                    {
                        string cleanDraw = BomCodeNormalizer.NormalizeCleanCode(drawing);
                        string? altDraw = null;
                        if (cleanDraw.Contains(".А.Д.", StringComparison.OrdinalIgnoreCase))
                            altDraw = System.Text.RegularExpressions.Regex.Replace(cleanDraw, @"\.А\.Д\.", ".А.Г.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        else if (cleanDraw.Contains(".А.Г.", StringComparison.OrdinalIgnoreCase))
                            altDraw = System.Text.RegularExpressions.Regex.Replace(cleanDraw, @"\.А\.Г\.", ".А.Д.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                        if (!string.IsNullOrEmpty(altDraw))
                        {
                            matches = diskFiles
                                .Where(f => BomCodeNormalizer.IsMatchingDxfFileName(f.Stem, altDraw))
                                .ToList();
                        }
                    }

                    if (matches.Count > 1)
                    {
                        matches = matches
                            .GroupBy(m => BomCodeNormalizer.NormalizeCleanCode(ExtractCodePortion(m.Stem)), StringComparer.OrdinalIgnoreCase)
                            .Select(g => g.First())
                            .ToList();
                    }

                    if (matches.Count == 0)
                    {
                        grpResult.MissingDrawings.Add(drawing);
                        continue;
                    }

                    foreach (var match in matches)
                    {
                        string baseStem = BomCodeNormalizer.StripQuantitySuffix(match.Stem);
                        string newFileName = $"{baseStem} ({qty}шт).dxf";
                        string destFilePath = Path.Combine(destDir, newFileName);

                        File.Copy(match.FullPath, destFilePath, overwrite: true);
                        _ = Task.Run(() => DxfLibraryService.UpsertSingleFile(match.FullPath));
                        grpResult.MatchedParts.Add(new NestPartItem
                        {
                            DxfPath = destFilePath,
                            PartId = drawing,
                            Quantity = qty
                        });
                    }
                }

                results.Add(grpResult);
            }

            return results;
        });
    }

    public async Task<(int Copied, List<string> Missing)> CollectDxfFilesAsync(
        IEnumerable<(string DrawingNumber, int Quantity)> itemsToCopy,
        string networkSourcePath,
        string targetDestinationPath)
    {
        var req = new DxfCollectionGroupRequest
        {
            GroupKey = "default",
            SubFolderName = "",
            Items = itemsToCopy.ToList()
        };

        var res = await CollectGroupedDxfFilesAsync(new[] { req }, networkSourcePath, targetDestinationPath);
        var first = res.FirstOrDefault();
        return first != null ? (first.MatchedParts.Count, first.MissingDrawings) : (0, new List<string>());
    }

    private static string ExtractCodePortion(string stem)
    {
        int idx = stem.IndexOf(" - ", StringComparison.Ordinal);
        return idx > 0 ? stem[..idx].Trim() : stem;
    }

    private static string SanitizeFolderName(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            s = s.Replace(c, '_');
        return s.Trim();
    }
}
