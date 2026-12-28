using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using BKMsystem.Models;

namespace BKMsystem.Services;

public struct ProgressReport
{
    public int Current { get; set; }
    public int Total { get; set; }
    public string CurrentFileName { get; set; }
}

/// <summary>
/// Сборочная единица из колонок "КД продукции (куда входит)" + "Наименование (куда входит)"
/// со всеми входящими в неё деталями плазменной резки и суммарным временем резки (Тпарт).
/// </summary>
public sealed class ParsedAssemblyUnit
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string DisplayUnitName { get; set; } = "";
    public TimeSpan? PlasmaCuttingTime { get; set; }
    public List<Detail> Details { get; set; } = new();
}

public class ExcelParserService
{
    private sealed class RawPlasmaRow
    {
        public string Code { get; init; } = "";
        public string Name { get; init; } = "";
        public string ParentCode { get; init; } = "";
        public string ParentName { get; init; } = "";
        public string Material { get; init; } = "";
        public string Dimensions { get; init; } = "";
        public int Quantity { get; init; } = 1;
        public bool IsPlasmaSheet { get; init; }
        public bool IsPlasmaTube { get; init; }
        public double PlasmaTimeHours { get; init; }
    }

    internal static double ComputeCuttingLength(string dimensions)
    {
        if (string.IsNullOrWhiteSpace(dimensions)) return 0;

        var diameterMatches = Regex.Matches(dimensions, @"[Ø⌀]\s*(\d+(?:[.,]\d+)?)");
        if (diameterMatches.Count > 0)
        {
            double total = 0;
            foreach (Match m in diameterMatches)
            {
                if (double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
                    total += Math.PI * d;
            }
            return total;
        }

        var dimMatches = Regex.Matches(dimensions, @"\d+(?:[.,]\d+)?");
        if (dimMatches.Count >= 2)
        {
            double.TryParse(dimMatches[0].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double w);
            double.TryParse(dimMatches[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double h);
            return 2 * (w + h);
        }
        if (dimMatches.Count == 1)
        {
            double.TryParse(dimMatches[0].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double single);
            return single;
        }
        return 0;
    }

    /// <summary>
    /// Разбирает ведомость (.xlsx/.xlsm):
    /// находит строки с операцией "Плазменная", берёт деталь из 2-й и 3-й колонок
    /// ("КД продукции" + "Наименование продукции") и группирует её напрямую в сборочную единицу
    /// из 4-й и 5-й колонок ("КД продукции (куда входит)" + "Наименование (куда входит)").
    /// </summary>
    public List<ParsedAssemblyUnit> ParseStatementAssemblies(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        if (fileName.StartsWith("~$", StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
            return new List<ParsedAssemblyUnit>();

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var workbook = new XLWorkbook(stream);
            var worksheet = workbook.Worksheets.TryGetWorksheet("Лист1", out var ws1)
                ? ws1
                : workbook.Worksheet(1);

            var headerRow = worksheet.RowsUsed()
                .FirstOrDefault(r => r.CellsUsed().Any(c =>
                    c.GetString().Contains("наименование продукции", StringComparison.OrdinalIgnoreCase) ||
                    c.GetString().Contains("кд продукции", StringComparison.OrdinalIgnoreCase)));

            if (headerRow == null)
                return new List<ParsedAssemblyUnit>();

            // Стандартные позиции колонок (1-based в ClosedXML):
            // 1: №, 2: КД продукции, 3: Наименование продукции, 4: КД продукции(куда входит), 5: Наименование(куда входит)
            int colCode = 2;
            int colName = 3;
            int colParentCode = 4;
            int colParentName = 5;
            int colMat = -1;
            int colDims = -1;
            int colQty = -1;
            var opColumns = new List<(int OpCol, string OpHeader, int TPartCol)>();

            var headerByCol = new Dictionary<int, string>();
            foreach (var cell in headerRow.CellsUsed())
            {
                headerByCol[cell.Address.ColumnNumber] = cell.GetString().Trim();
            }

            bool foundParentCodeHeader = false;
            bool foundParentNameHeader = false;

            foreach (var kvp in headerByCol.OrderBy(k => k.Key))
            {
                int col = kvp.Key;
                string h = kvp.Value.ToLowerInvariant();

                if ((h.Contains("кд") || h.Contains("обозначение")) && h.Contains("входит"))
                {
                    colParentCode = col;
                    foundParentCodeHeader = true;
                }
                else if (h.Contains("наименование") && h.Contains("входит"))
                {
                    colParentName = col;
                    foundParentNameHeader = true;
                }
                else if ((h.Contains("кд продукции") || h == "обозначение" || h == "код") && !h.Contains("входит"))
                {
                    colCode = col;
                }
                else if (h.Contains("наименование") && !h.Contains("входит"))
                {
                    colName = col;
                }
                else if (h.Contains("материал"))
                {
                    colMat = col;
                }
                else if (h.Contains("размеры заготовки"))
                {
                    colDims = col;
                }
                else if (h.Contains("количество в узле") || h.Contains("кол. в узле") || h.Contains("кол в узле") || h.StartsWith("количество"))
                {
                    if (colQty < 0 || h.Contains("в узле"))
                        colQty = col;
                }
                else if (h.StartsWith("операция"))
                {
                    int tPartCol = -1;
                    for (int offset = 1; offset <= 5; offset++)
                    {
                        if (headerByCol.TryGetValue(col + offset, out string? nearHeader))
                        {
                            string nh = nearHeader.Trim().ToLowerInvariant();
                            if (nh.StartsWith("операция"))
                                break;
                            if (nh.Contains("тпарт") || nh == "т парт")
                            {
                                tPartCol = col + offset;
                                break;
                            }
                        }
                    }
                    opColumns.Add((col, h, tPartCol));
                }
            }

            // Если в конкретной ведомости вообще нет колонок "куда входит" (например 4-я колонка — это уже Материал), не читаем Материал как родителя
            if (!foundParentCodeHeader && (colMat == 4 || (headerByCol.TryGetValue(4, out var h4) && !h4.Contains("входит", StringComparison.OrdinalIgnoreCase))))
                colParentCode = -1;
            if (!foundParentNameHeader && (colMat == 5 || colDims == 5 || (headerByCol.TryGetValue(5, out var h5) && !h5.Contains("входит", StringComparison.OrdinalIgnoreCase))))
                colParentName = -1;

            var plasmaRows = new List<RawPlasmaRow>();
            var knownNamesByCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int headerRowNum = headerRow.RowNumber();
            string defaultMaterial = "";

            foreach (var row in worksheet.RowsUsed().Where(r => r.RowNumber() > headerRowNum))
            {
                string rawCode = colCode > 0 ? row.Cell(colCode).GetString().Trim() : "";
                string rawName = colName > 0 ? row.Cell(colName).GetString().Trim() : "";
                if (string.IsNullOrWhiteSpace(rawCode) && string.IsNullOrWhiteSpace(rawName))
                    continue;

                string code = BomCodeNormalizer.NormalizeCleanCode(rawCode);
                if (!string.IsNullOrEmpty(code) && !string.IsNullOrEmpty(rawName) && !knownNamesByCode.ContainsKey(code))
                    knownNamesByCode[code] = rawName;

                string rawParentCode = colParentCode > 0 ? row.Cell(colParentCode).GetString().Trim() : "";
                string rawParentName = colParentName > 0 ? row.Cell(colParentName).GetString().Trim() : "";
                if (rawParentCode.Contains(';'))
                    rawParentCode = rawParentCode.Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";

                string parentCode = BomCodeNormalizer.NormalizeCleanCode(rawParentCode);
                if (!string.IsNullOrEmpty(parentCode) && !string.IsNullOrEmpty(rawParentName) && !knownNamesByCode.ContainsKey(parentCode))
                    knownNamesByCode[parentCode] = rawParentName;

                string material = colMat > 0 ? BomCodeNormalizer.NormalizeMaterial(row.Cell(colMat).GetString()) : "";
                if (!string.IsNullOrEmpty(material) && string.IsNullOrEmpty(defaultMaterial))
                    defaultMaterial = material;

                bool isPlasmaSheet = false;
                bool isPlasmaTube = false;
                double plasmaHours = 0;

                foreach (var (opCol, opHeader, tPartCol) in opColumns)
                {
                    string opVal = row.Cell(opCol).GetString().Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(opVal) || !opVal.Contains("плазмен"))
                        continue;

                    if (opHeader.Contains("005") || (!opHeader.Contains("010") && !material.Contains("труб", StringComparison.OrdinalIgnoreCase)))
                        isPlasmaSheet = true;
                    else
                        isPlasmaTube = true;

                    if (tPartCol > 0)
                        plasmaHours += ReadCellDouble(row.Cell(tPartCol));
                }

                // Отбираем только строки с операцией "Плазменная"
                if (!isPlasmaSheet && !isPlasmaTube)
                    continue;

                string dims = colDims > 0 ? row.Cell(colDims).GetString().Trim() : "";
                int qty = colQty > 0 ? ParseIntQuantity(row.Cell(colQty)) : 1;

                plasmaRows.Add(new RawPlasmaRow
                {
                    Code = code,
                    Name = rawName,
                    ParentCode = parentCode,
                    ParentName = rawParentName,
                    Material = material,
                    Dimensions = dims,
                    Quantity = qty,
                    IsPlasmaSheet = isPlasmaSheet,
                    IsPlasmaTube = isPlasmaTube,
                    PlasmaTimeHours = plasmaHours
                });
            }

            if (plasmaRows.Count == 0)
                return new List<ParsedAssemblyUnit>();

            TimeSpan? sheetTotalTime = ExtractTrudoemkostTime(workbook);
            string statementTitle = Path.GetFileNameWithoutExtension(filePath);

            return GroupByDirectParentAssembly(plasmaRows, knownNamesByCode, defaultMaterial, statementTitle, sheetTotalTime);
        }
        catch
        {
            return new List<ParsedAssemblyUnit>();
        }
    }

    public List<Detail> ParsePlasmaDetails(string filePath)
    {
        var units = ParseStatementAssemblies(filePath);
        return AggregateDetails(units.SelectMany(u => u.Details));
    }

    public TimeSpan? GetPlasmaCuttingTime(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        if (fileName.StartsWith("~$", StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
            return null;

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var workbook = new XLWorkbook(stream);
            var sheetTime = ExtractTrudoemkostTime(workbook);
            if (sheetTime.HasValue)
                return sheetTime;
        }
        catch
        {
            // ignore and fallback
        }

        var units = ParseStatementAssemblies(filePath);
        double totalHours = units.Where(u => u.PlasmaCuttingTime.HasValue).Sum(u => u.PlasmaCuttingTime!.Value.TotalHours);
        return totalHours > 0 ? TimeSpan.FromHours(totalHours) : null;
    }

    /// <summary>
    /// Группирует детали плазмы строго по их непосредственной сборочной единице из 4-й и 5-й колонок
    /// ("КД продукции (куда входит)" + "Наименование (куда входит)").
    /// </summary>
    private static List<ParsedAssemblyUnit> GroupByDirectParentAssembly(
        List<RawPlasmaRow> plasmaRows,
        Dictionary<string, string> knownNamesByCode,
        string defaultMaterial,
        string statementTitle,
        TimeSpan? sheetTotalTime)
    {
        var bucketOrder = new List<string>();
        var buckets = new Dictionary<string, (string Code, string Name, List<RawPlasmaRow> Rows)>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in plasmaRows)
        {
            string pCode = row.ParentCode.Trim();
            string pName = row.ParentName.Trim();
            if (string.IsNullOrEmpty(pName) && !string.IsNullOrEmpty(pCode) && knownNamesByCode.TryGetValue(pCode, out var lookupName))
                pName = lookupName;

            string key;
            if (!string.IsNullOrEmpty(pCode))
                key = "CODE:" + BomCodeNormalizer.GetCanonicalAssemblyKey(pCode);
            else if (!string.IsNullOrEmpty(pName))
                key = "NAME:" + pName.ToUpperInvariant();
            else
                key = "ROOT:" + statementTitle.ToUpperInvariant();

            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = (pCode, pName, new List<RawPlasmaRow>());
                buckets[key] = bucket;
                bucketOrder.Add(key);
            }
            else if (string.IsNullOrEmpty(bucket.Name) && !string.IsNullOrEmpty(pName))
            {
                buckets[key] = (bucket.Code, pName, bucket.Rows);
                bucket = buckets[key];
            }

            bucket.Rows.Add(row);
        }

        double totalTPartHours = plasmaRows.Sum(r => r.PlasmaTimeHours);
        double totalCutLengthWeight = plasmaRows.Sum(r => Math.Max(1.0, ComputeCuttingLength(r.Dimensions)) * r.Quantity);

        var output = new List<ParsedAssemblyUnit>();
        foreach (var key in bucketOrder)
        {
            var (code, name, rows) = buckets[key];
            string displayTitle = FormatAssemblyTitle(code, name, statementTitle);

            double grpTPart = rows.Sum(r => r.PlasmaTimeHours);
            TimeSpan? unitTime = null;

            if (grpTPart > 0)
            {
                unitTime = TimeSpan.FromHours(grpTPart);
            }
            else if (sheetTotalTime.HasValue && sheetTotalTime.Value.TotalHours > 0)
            {
                if (bucketOrder.Count == 1)
                {
                    unitTime = sheetTotalTime;
                }
                else if (totalTPartHours <= 0 && totalCutLengthWeight > 0)
                {
                    double grpWeight = rows.Sum(r => Math.Max(1.0, ComputeCuttingLength(r.Dimensions)) * r.Quantity);
                    unitTime = TimeSpan.FromHours(sheetTotalTime.Value.TotalHours * (grpWeight / totalCutLengthWeight));
                }
            }

            var details = ConvertAndGroupRows(rows, defaultMaterial, displayTitle);
            if (details.Count == 0)
                continue;

            output.Add(new ParsedAssemblyUnit
            {
                Code = code,
                Name = name,
                DisplayUnitName = displayTitle,
                PlasmaCuttingTime = unitTime,
                Details = details
            });
        }

        return output;
    }

    private static string FormatAssemblyTitle(string code, string name, string fallbackTitle)
    {
        string c = code.Trim();
        string n = name.Trim();
        if (!string.IsNullOrEmpty(c) && !string.IsNullOrEmpty(n))
            return string.Equals(c, n, StringComparison.OrdinalIgnoreCase) ? c : $"{c} — {n}";
        if (!string.IsNullOrEmpty(n))
            return n;
        if (!string.IsNullOrEmpty(c))
            return c;
        return fallbackTitle;
    }

    private static TimeSpan? ExtractTrudoemkostTime(XLWorkbook workbook)
    {
        if (!workbook.Worksheets.TryGetWorksheet("Трудоёмкость", out var ws))
            return null;

        var lastCol = ws.LastColumnUsed();
        if (lastCol == null)
            return null;

        int maxCol = lastCol.ColumnNumber();
        foreach (var cell in ws.CellsUsed())
        {
            string text = cell.GetString().Trim().ToLowerInvariant();
            if (text.Contains("плазм") && text.Contains("резки"))
            {
                if (cell.Address.ColumnNumber >= maxCol)
                    continue;

                var row = cell.WorksheetRow();
                var valueCell = row.Cells(cell.Address.ColumnNumber + 1, maxCol)
                    .FirstOrDefault(c => !c.IsEmpty());

                if (valueCell != null)
                {
                    double hours = ReadCellDouble(valueCell);
                    if (hours > 0)
                        return TimeSpan.FromHours(hours);
                }
            }
        }

        return null;
    }

    private static List<Detail> ConvertAndGroupRows(List<RawPlasmaRow> rows, string defaultMaterial, string assemblyTitle)
    {
        var rawDetails = new List<Detail>();
        foreach (var r in rows)
        {
            string mat = string.IsNullOrWhiteSpace(r.Material) ? defaultMaterial : r.Material;
            string detailType = r.IsPlasmaSheet ? "Плазма" : "Труба";
            double cutLen = ComputeCuttingLength(r.Dimensions);
            double thick = Detail.ParseThickness(mat, r.Dimensions);

            rawDetails.Add(new Detail
            {
                DrawingNumber = r.Code,
                Name = r.Name,
                SteelGrade = mat,
                Thickness = thick,
                Dimensions = r.Dimensions,
                Quantity = r.Quantity > 0 ? r.Quantity : 1,
                DetailType = detailType,
                Profile = r.Dimensions,
                Length = cutLen,
                PlasmaTimeHours = r.PlasmaTimeHours,
                AssemblyName = assemblyTitle
            });
        }

        return AggregateDetails(rawDetails);
    }

    private static List<Detail> AggregateDetails(IEnumerable<Detail> rawDetails)
    {
        return rawDetails
            .GroupBy(d => new
            {
                Code = (d.DrawingNumber ?? "").Trim().ToUpperInvariant(),
                Name = string.IsNullOrWhiteSpace(d.DrawingNumber) ? (d.Name ?? "").Trim().ToUpperInvariant() : "",
                d.DetailType
            })
            .Select(g =>
            {
                var first = g.First();
                return new Detail
                {
                    DrawingNumber = first.DrawingNumber,
                    Name = first.Name,
                    SteelGrade = first.SteelGrade,
                    Thickness = first.Thickness,
                    Dimensions = first.Dimensions,
                    Quantity = g.Sum(x => x.Quantity),
                    DetailType = first.DetailType,
                    Profile = first.Profile,
                    Length = first.Length,
                    PlasmaTimeHours = g.Sum(x => x.PlasmaTimeHours),
                    AssemblyName = first.AssemblyName
                };
            })
            .ToList();
    }

    private static int ParseIntQuantity(IXLCell cell)
    {
        if (cell.TryGetValue<double>(out double d) && d > 0)
            return Math.Max(1, (int)Math.Round(d));

        string s = cell.GetString().Trim().Replace(',', '.');
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && parsed > 0)
            return Math.Max(1, (int)Math.Round(parsed));

        var m = Regex.Match(s, @"\d+(?:\.\d+)?");
        if (m.Success && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double mVal) && mVal > 0)
            return Math.Max(1, (int)Math.Round(mVal));

        return 1;
    }

    private static double ReadCellDouble(IXLCell cell)
    {
        if (cell.IsEmpty()) return 0;
        if (cell.TryGetValue<double>(out double val) && !double.IsNaN(val) && !double.IsInfinity(val))
            return val;

        string s = cell.GetString().Trim().Replace(',', '.');
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return parsed;

        return 0;
    }

    private static bool IsProductionFolderName(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            return false;

        string clean = folderName.Trim();
        return clean.Equals("Продукция", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcludedNonProductionFolderName(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            return false;

        string clean = folderName.Trim();
        if (clean.StartsWith(".", StringComparison.Ordinal) || clean.StartsWith("~$", StringComparison.Ordinal))
            return true;

        return clean.Equals("Нормы", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("Нормы ", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("Нормы_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Определяет корневые директории для сканирования ведомостей:
    /// 1) Если выбрана папка заказа, внутри которой есть папка "Продукция" — парсим ТОЛЬКО "Продукция"
    ///    и все вложенные в неё папки (соседние папки "Нормы" и др. полностью пропускаются).
    /// 2) Если пользователь сам открыл и выбрал папку "Продукция" — парсим её и все папки внутри.
    /// 3) Если выбрана общая папка с несколькими заказами, у которых внутри есть свои "Продукция" —
    ///    парсим только папки "Продукция" каждого заказа.
    /// 4) Если папки "Продукция" нет (выбрана сразу конкретная папка изделия/ведомостей) —
    ///    парсим выбранную папку рекурсивно, всё равно пропуская любые подпапки "Нормы".
    /// </summary>
    private static List<(DirectoryInfo ScanRoot, string FallbackOrderName)> ResolveStatementScanRoots(DirectoryInfo selectedDirectory)
    {
        var roots = new List<(DirectoryInfo ScanRoot, string FallbackOrderName)>();

        if (IsProductionFolderName(selectedDirectory.Name))
        {
            string orderName = selectedDirectory.Parent?.Name?.Trim() ?? selectedDirectory.Name.Trim();
            roots.Add((selectedDirectory, orderName));
            return roots;
        }

        DirectoryInfo[] directSubDirs;
        try
        {
            directSubDirs = selectedDirectory.GetDirectories();
        }
        catch
        {
            directSubDirs = Array.Empty<DirectoryInfo>();
        }

        var directProductionDir = directSubDirs.FirstOrDefault(d => IsProductionFolderName(d.Name));
        if (directProductionDir != null)
        {
            roots.Add((directProductionDir, selectedDirectory.Name.Trim()));
            return roots;
        }

        // Проверяем случай, если выбрана корневая папка сразу с несколькими папками заказов
        foreach (var subDir in directSubDirs)
        {
            if (IsExcludedNonProductionFolderName(subDir.Name))
                continue;

            try
            {
                var nestedProd = subDir.GetDirectories().FirstOrDefault(d => IsProductionFolderName(d.Name));
                if (nestedProd != null)
                    roots.Add((nestedProd, subDir.Name.Trim()));
            }
            catch
            {
                // Пропускаем недоступные сетевые папки
            }
        }

        if (roots.Count > 0)
            return roots;

        roots.Add((selectedDirectory, selectedDirectory.Name.Trim()));
        return roots;
    }

    private static List<(string FilePath, string GroupFolderName)> CollectStatementExcelFiles(DirectoryInfo selectedDirectory)
    {
        var results = new List<(string FilePath, string GroupFolderName)>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanRoots = ResolveStatementScanRoots(selectedDirectory);

        foreach (var (scanRoot, fallbackOrderName) in scanRoots)
        {
            var queue = new Queue<DirectoryInfo>();
            queue.Enqueue(scanRoot);

            while (queue.Count > 0)
            {
                var currentDir = queue.Dequeue();

                FileInfo[] files;
                try
                {
                    files = currentDir.GetFiles();
                }
                catch
                {
                    files = Array.Empty<FileInfo>();
                }

                foreach (var file in files)
                {
                    string ext = file.Extension;
                    if (!ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (file.Name.StartsWith("~$", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!seenFiles.Add(file.FullName))
                        continue;

                    // Если ведомость лежит прямо в корне папки "Продукция", именем группы берём имя папки заказа,
                    // а если во вложенной папке внутри "Продукция" — имя этой папки изделия.
                    string groupFolderName = IsProductionFolderName(currentDir.Name)
                        ? fallbackOrderName
                        : currentDir.Name.Trim();

                    if (string.IsNullOrWhiteSpace(groupFolderName))
                        groupFolderName = fallbackOrderName;

                    results.Add((file.FullName, groupFolderName));
                }

                DirectoryInfo[] subDirs;
                try
                {
                    subDirs = currentDir.GetDirectories();
                }
                catch
                {
                    subDirs = Array.Empty<DirectoryInfo>();
                }

                foreach (var sub in subDirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (IsExcludedNonProductionFolderName(sub.Name))
                        continue;

                    queue.Enqueue(sub);
                }
            }
        }

        return results
            .OrderBy(x => x.GroupFolderName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Строит 3-уровневую иерархию:
    ///   Уровень 1 (OrderName):   Наименование папки (из папки "Продукция" выбранного заказа)
    ///   Уровень 2 (ProductName): Наименование ведомости (.xlsx / .xlsm без расширения)
    ///   Уровень 3 (UnitName):    Сборочная единица из 4-й и 5-й колонок ("КД продукции (куда входит)" + "Наименование (куда входит)")
    ///   Уровень 4:               Детали плазменной резки из 2-й и 3-й колонок
    /// </summary>
    public List<StatementItem> BuildStatementTree(string orderFolderPath, IProgress<ProgressReport>? progress = null)
    {
        var rootNodes = new List<StatementItem>();
        var selectedDirectory = new DirectoryInfo(orderFolderPath);
        if (!selectedDirectory.Exists)
            return rootNodes;

        var excelEntries = CollectStatementExcelFiles(selectedDirectory);

        int totalFiles = excelEntries.Count;
        int currentFileIndex = 0;

        var folderGroups = excelEntries.GroupBy(
            entry => entry.GroupFolderName,
            StringComparer.OrdinalIgnoreCase);

        foreach (var folderGroup in folderGroups)
        {
            string folderName = folderGroup.Key.Trim();
            var folderNode = new StatementItem
            {
                Title = folderName,
                OrderName = folderName,
                Icon = "📁",
                IsGroup = true,
                IsExpanded = true
            };

            double folderTotalHours = 0;

            foreach (var entry in folderGroup)
            {
                string excelPath = entry.FilePath;
                currentFileIndex++;
                progress?.Report(new ProgressReport
                {
                    Current = currentFileIndex,
                    Total = totalFiles,
                    CurrentFileName = Path.GetFileName(excelPath)
                });

                string statementName = Path.GetFileNameWithoutExtension(excelPath).Trim();
                var parsedAssemblies = ParseStatementAssemblies(excelPath);
                if (parsedAssemblies.Count == 0)
                    continue;

                double statementHours = parsedAssemblies
                    .Where(a => a.PlasmaCuttingTime.HasValue)
                    .Sum(a => a.PlasmaCuttingTime!.Value.TotalHours);

                var statementNode = new StatementItem
                {
                    Title = statementName,
                    OrderName = folderName,
                    ProductName = statementName,
                    ExcelFilePath = excelPath,
                    PlasmaCuttingTime = statementHours > 0 ? TimeSpan.FromHours(statementHours) : GetPlasmaCuttingTime(excelPath),
                    Icon = "📋",
                    IsGroup = true,
                    IsExpanded = false
                };

                if (statementNode.PlasmaCuttingTime.HasValue)
                    folderTotalHours += statementNode.PlasmaCuttingTime.Value.TotalHours;

                foreach (var assembly in parsedAssemblies)
                {
                    string unitName = assembly.DisplayUnitName.Trim();
                    var assemblyNode = new StatementItem
                    {
                        Title = unitName,
                        OrderName = folderName,
                        ProductName = statementName,
                        UnitName = unitName,
                        ProductGroupName = statementName,
                        ExcelFilePath = excelPath,
                        PlasmaCuttingTime = assembly.PlasmaCuttingTime,
                        Icon = "🧩",
                        IsGroup = true
                    };

                    var sortedDetails = assembly.Details
                        .OrderBy(d => d.DetailType)
                        .ThenBy(d => d.Thickness)
                        .ThenBy(d => d.SteelGrade)
                        .ThenBy(d => d.DrawingNumber)
                        .ThenBy(d => d.Name)
                        .ToList();

                    foreach (var detail in sortedDetails)
                    {
                        string itemIcon = detail.DetailType == "Плазма" ? "🔥" : "⭕";
                        string displayTitle = string.IsNullOrWhiteSpace(detail.DrawingNumber)
                            ? detail.Name
                            : $"[{detail.DrawingNumber}]  {detail.Name}";

                        assemblyNode.Children.Add(new StatementItem
                        {
                            Title = displayTitle,
                            Icon = itemIcon,
                            IsGroup = false,
                            OrderName = folderName,
                            ProductName = statementName,
                            UnitName = unitName,
                            ProductGroupName = statementName,
                            DrawingNumber = detail.DrawingNumber,
                            Thickness = detail.Thickness > 0 ? detail.Thickness.ToString(CultureInfo.InvariantCulture) : "",
                            SteelGrade = detail.SteelGrade,
                            Quantity = detail.Quantity,
                            DetailType = detail.DetailType,
                            Profile = detail.Profile,
                            Length = detail.Length,
                            DetailData = detail
                        });
                    }

                    if (assemblyNode.Children.Count > 0)
                        statementNode.Children.Add(assemblyNode);
                }

                if (statementNode.Children.Count > 0)
                    folderNode.Children.Add(statementNode);
            }

            if (folderTotalHours > 0)
                folderNode.PlasmaCuttingTime = TimeSpan.FromHours(folderTotalHours);

            if (folderNode.Children.Count > 0)
                rootNodes.Add(folderNode);
        }

        return rootNodes;
    }
}
