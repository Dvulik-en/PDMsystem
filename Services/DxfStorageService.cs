using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BKMsystem.Models;

namespace BKMsystem.Services;

public class DxfStorageService
{
    private readonly string _dxfFolderPath = @"Y:\";

    /// <summary>
    /// Точечный поиск DXF по шифру чертежа КД (с помощью BomCodeNormalizer), а при его отсутствии — по наименованию детали.
    /// </summary>
    public string? FindDxfPath(Detail detail, string productGroupName)
    {
        if (detail == null)
            return null;

        bool hasCode = !string.IsNullOrWhiteSpace(detail.DrawingNumber);
        string safeDrawingName = string.Concat((detail.Name ?? "").Split(Path.GetInvalidFileNameChars()));
        if (!hasCode && string.IsNullOrWhiteSpace(safeDrawingName))
            return null;

        string thickStr = detail.Thickness.ToString("0.##", CultureInfo.InvariantCulture);
        string cleanSteel = Detail.ExtractAjanMaterialName(detail.SteelGrade, detail.Thickness);

        // 1. Быстрый поиск в базе DXF PostgreSQL (без сканирования сетевого диска Y:\)
        try
        {
            var dbIndex = DxfLibraryService.GetCatalogIndex();
            if (dbIndex.Count > 0)
            {
                DxfCatalogEntry? match = null;
                if (hasCode)
                {
                    var candidates = dbIndex.Where(e => BomCodeNormalizer.IsMatchingDxfFileName(e.FileStem, detail.DrawingNumber)).ToList();
                    match = candidates.FirstOrDefault(e =>
                                (detail.Thickness <= 0 || Math.Abs(e.Thickness - detail.Thickness) < 0.25) &&
                                (string.IsNullOrEmpty(cleanSteel) || e.SteelGrade.Contains(cleanSteel, StringComparison.OrdinalIgnoreCase)))
                            ?? candidates.FirstOrDefault();
                }
                else if (!string.IsNullOrWhiteSpace(safeDrawingName))
                {
                    match = dbIndex.FirstOrDefault(e => e.FileStem.Contains(safeDrawingName, StringComparison.OrdinalIgnoreCase));
                }

                if (match != null)
                {
                    var extracted = DxfLibraryService.ExtractToTempCache(match.Id, match.FileName);
                    if (!string.IsNullOrEmpty(extracted))
                        return extracted;
                }
            }
        }
        catch { }

        string effectiveRoot = DxfLibraryService.GetConfiguredSourceFolder();
        if (!Directory.Exists(effectiveRoot))
            effectiveRoot = _dxfFolderPath;
        if (!Directory.Exists(effectiveRoot))
            return null;

        try
        {
            string cleanGroupName = BomCodeNormalizer.CleanHierarchyKey(productGroupName);
            string? baseDir = null;
            if (!string.IsNullOrWhiteSpace(cleanGroupName))
            {
                baseDir = Directory.EnumerateDirectories(effectiveRoot)
                    .FirstOrDefault(d => Path.GetFileName(d).Contains(cleanGroupName, StringComparison.OrdinalIgnoreCase));
            }

            string searchStartPath = effectiveRoot;
            if (baseDir != null)
            {
                string dxfSubDir = Path.Combine(baseDir, "DXF");
                searchStartPath = Directory.Exists(dxfSubDir) ? dxfSubDir : baseDir;
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
            };

            var targetLeafDirectories = Directory.EnumerateDirectories(searchStartPath, "*", options)
                .Where(dir => IsDirectoryMatching(Path.GetFileName(dir), thickStr, cleanSteel));

            string? foundPath = null;
            foreach (var leafDir in targetLeafDirectories)
            {
                foundPath = MatchInDirectory(leafDir, detail.DrawingNumber, safeDrawingName, recursive: false, options);
                if (foundPath != null) break;
            }

            if (foundPath == null)
                foundPath = MatchInDirectory(searchStartPath, detail.DrawingNumber, safeDrawingName, recursive: true, options);

            if (foundPath == null && !string.Equals(searchStartPath, effectiveRoot, StringComparison.OrdinalIgnoreCase))
                foundPath = MatchInDirectory(effectiveRoot, detail.DrawingNumber, safeDrawingName, recursive: true, options);

            if (foundPath != null)
                _ = System.Threading.Tasks.Task.Run(() => DxfLibraryService.UpsertSingleFile(foundPath));

            return foundPath;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Ошибка при поиске DXF: {ex.Message}");
            return null;
        }
    }

    private static string? MatchInDirectory(string dir, string? drawingNumber, string safeName, bool recursive, EnumerationOptions options)
    {
        var files = recursive
            ? Directory.EnumerateFiles(dir, "*.dxf", options)
            : Directory.EnumerateFiles(dir, "*.dxf");

        if (!string.IsNullOrWhiteSpace(drawingNumber))
        {
            foreach (var file in files)
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                if (BomCodeNormalizer.IsMatchingDxfFileName(stem, drawingNumber))
                    return file;
            }
            return null;
        }

        if (!string.IsNullOrWhiteSpace(safeName))
        {
            foreach (var file in files)
            {
                string stem = Path.GetFileNameWithoutExtension(file);
                if (stem.Contains(safeName, StringComparison.OrdinalIgnoreCase))
                    return file;
            }
        }

        return null;
    }

    private static bool IsDirectoryMatching(string folderName, string thickness, string? steelGrade)
    {
        if (!string.IsNullOrWhiteSpace(steelGrade))
        {
            string cleanSteel = steelGrade.Replace(" ", "").Replace("-", "");
            string cleanFolder = folderName.Replace(" ", "").Replace("-", "");
            if (!cleanFolder.Contains(cleanSteel, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        string pattern = $@"(?<=^|[^\d]){Regex.Escape(thickness)}(?=мм|mm|\times|x|х|[^\d]|$)";
        return Regex.IsMatch(folderName, pattern, RegexOptions.IgnoreCase);
    }
}
