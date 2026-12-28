using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

using BKMsystem.Models;
using BKMsystem.Services;

namespace BKMsystem.ViewModels;

public partial class NestingTehnologistManageViewModel : ViewModelBase, IDisposable
{
    private readonly DatabaseService _dbService;
    private readonly DxfCollectorService _dxfCollector;
    private readonly NestGeneratorService _nestGenerator;
    private readonly NestingRepository _repo;

    public ICommand CreateDxfPackageCommand { get; }
    public ObservableCollection<StatementItem> PlanTree { get; set; } = new();

    // Левая колонка: зарезервированные этим ПК плановые листы
    // Иерархия: Папка (Order) -> Ведомость (Product) -> Сборочная единица (Unit) -> Лист по толщине
    public ObservableCollection<PlanTaskGroupNode> PlanTaskTree { get; } = new();

    private PlanTaskGroupNode? _selectedTaskNode;
    public PlanTaskGroupNode? SelectedTaskNode
    {
        get => _selectedTaskNode;
        set { _selectedTaskNode = value; OnPropertyChanged(); }
    }

    public string CurrentMachineId { get; } = Environment.MachineName;

    private string _statusMessage = "";
    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    public NestingTehnologistManageViewModel()
    {
        _dbService = new DatabaseService();
        _dxfCollector = new DxfCollectorService();
        _nestGenerator = new NestGeneratorService();
        _repo = new NestingRepository();
        _repo.EnsureTables();

        CreateDxfPackageCommand = new AsyncRelayCommand(async () => await CreateDxfPackageAsync());
        _ = LoadDataAsync();

        _dbUpdateHandler = tableName =>
        {
            if (_disposed) return;
            if (tableName.Equals("plannedtasks", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("plantasksegments", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("details", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("cutting_sheets", StringComparison.OrdinalIgnoreCase) ||
                tableName.Equals("sheet_reservations", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleDebouncedLoadData(300);
            }
        };
        DatabaseService.OnDatabaseUpdated += _dbUpdateHandler;
    }

    private readonly Action<string> _dbUpdateHandler;
    private System.Threading.CancellationTokenSource? _refreshDebounceCts;
    private int _refreshVersion;
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshDebounceCts?.Cancel();
        DatabaseService.OnDatabaseUpdated -= _dbUpdateHandler;
    }

    private void ScheduleDebouncedLoadData(int delayMs = 300)
    {
        _refreshDebounceCts?.Cancel();
        var cts = new System.Threading.CancellationTokenSource();
        _refreshDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, cts.Token);
                if (cts.IsCancellationRequested || _disposed) return;
                await LoadDataAsync();
            }
            catch (OperationCanceledException) { }
        });
    }

    // ==================================================================
    //  ЗАГРУЗКА КОМПЛЕКТА УП (.MPG ×N + .PDF + опционально .XLSX)
    // ==================================================================
    [RelayCommand]
    private async Task ImportKitAsync()
    {
        StatusMessage = "▶ Выбор файлов комплекта УП...";

        var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var mainWindow = desktop?.MainWindow;
        if (mainWindow is null)
        {
            StatusMessage = "⛔ Ошибка: не удалось определить главное окно приложения.";
            return;
        }

        var topLevel = TopLevel.GetTopLevel(mainWindow);
        if (topLevel?.StorageProvider is null)
        {
            StatusMessage = "⛔ Ошибка: StorageProvider недоступен.";
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Выберите комплект: УП (.MPG) + отчёт (.PDF) + карта (.XLSX — опционально)",
                AllowMultiple = true,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Комплект УП (*.mpg, *.pdf, *.xlsx, *.xls)")
                    {
                        Patterns = new[] { "*.mpg", "*.pdf", "*.xlsx", "*.xls" }
                    }
                }
            });

            if (files == null || files.Count == 0)
            {
                StatusMessage = "Файлы не выбраны.";
                return;
            }

            var mpgPaths = new List<string>();
            var pdfPaths = new List<string>();
            string? xlsxPath = null;
            foreach (var f in files)
            {
                string p = f.Path.LocalPath;
                switch (Path.GetExtension(p).ToLowerInvariant())
                {
                    case ".mpg": mpgPaths.Add(p); break;
                    case ".pdf": pdfPaths.Add(p); break;
                    case ".xlsx":
                    case ".xls": xlsxPath = p; break;
                }
            }

            mpgPaths.Sort(StringComparer.OrdinalIgnoreCase);

            string? validationError = NestingRepository.ValidatePackage(mpgPaths, pdfPaths.FirstOrDefault(), xlsxPath);
            if (validationError != null)
            {
                StatusMessage = "⛔ " + validationError;
                return;
            }

            if (pdfPaths.Count == 0)
            {
                StatusMessage = "⛔ В комплекте отсутствует PDF-отчёт AJANCAM. Выберите один или несколько .PDF файлов.";
                return;
            }

            StatusMessage = "Парсинг PDF отчёта AJANCAM...";

            var parsedSheets = new List<ParsedAjanSheet>();
            foreach (var onePdfPath in pdfPaths)
            {
                var sheetsFromThisPdf = await Task.Run(() => AjanPdfParser.ParsePdf(onePdfPath));
                parsedSheets.AddRange(sheetsFromThisPdf);
            }

            if (parsedSheets.Count == 0)
            {
                StatusMessage = "⛔ Не удалось найти карты раскроя в PDF отчёте.";
                return;
            }

            var allLeftSheets = GetLeftThicknessNodes();
            if (allLeftSheets.Count == 0)
            {
                StatusMessage = "⛔ Сначала отметьте листы в правом дереве — они появятся слева.";
                return;
            }

            // Определяем толщины загружаемого комплекта: если в левом дереве выбраны сразу несколько толщин
            // (например 4мм и 8мм), привязываем и освобождаем только листы соответствующих толщин!
            var uploadedThicknesses = parsedSheets
                .Select(s => s.Thickness)
                .Where(t => t > 0)
                .Distinct()
                .ToList();

            var matchingLeftSheets = uploadedThicknesses.Count > 0
                ? allLeftSheets.Where(ls => uploadedThicknesses.Any(ut => Math.Abs(ls.Thickness - ut) < 0.25)).ToList()
                : new List<PlanTaskGroupNode>();

            if (matchingLeftSheets.Count == 0)
                matchingLeftSheets = allLeftSheets;

            // Собираем точное сопоставление чертежей с 3 уровнями: (OrderName, ProductName, UnitName)
            var drawingCandidates = new List<(string DrawingNumber, string Order, string Product, string Unit, double Thickness)>();
            var targetUnits = new List<SheetTargetUnit>();

            foreach (var ws in matchingLeftSheets)
            {
                string ord = BomCodeNormalizer.CleanHierarchyKey(ws.OrderName);
                string prod = BomCodeNormalizer.CleanHierarchyKey(ws.ProductName);
                string unit = string.IsNullOrWhiteSpace(ws.UnitName)
                    ? prod
                    : BomCodeNormalizer.CleanHierarchyKey(ws.UnitName);

                int? tid = _dbService.FindTaskId(ord, prod, unit);

                if (!targetUnits.Any(t =>
                        string.Equals(t.OrderName, ord, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(t.ProductName, prod, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(t.UnitName, unit, StringComparison.OrdinalIgnoreCase)))
                {
                    targetUnits.Add(new SheetTargetUnit
                    {
                        TaskId = tid,
                        OrderName = ord,
                        ProductName = prod,
                        UnitName = unit
                    });
                }

                var details = CollectDetailsFromPlan(ord, prod, unit, ws.Thickness, ws.SteelGrade);
                foreach (var d in details)
                {
                    if (!string.IsNullOrWhiteSpace(d.DrawingNumber))
                    {
                        drawingCandidates.Add((d.DrawingNumber, ord, prod, unit, ws.Thickness));
                    }
                }
            }

            int savedCount = 0;
            string packageId = Guid.NewGuid().ToString("N");
            string defaultPlannedDate = matchingLeftSheets
                .Select(s => s.PlannedDate)
                .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))
                ?? DateTime.Today.ToString("yyyy-MM-dd");

            // Назначаем канонические слотовые имена УП (04S_SL01.MPG..SL15, 06S_SL01.MPG..)
            // отдельно для каждой толщины/типа листа и группируем их по исходному PDF для штамповки
            var assignedItems = new List<(string MpgPath, ParsedAjanSheet Sheet, string Material, string Prefix, int Slot, string AssignedMpgName, string SourcePdf)>();
            var nextSlotByPrefix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var lastUsedSlotByPrefix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < mpgPaths.Count; i++)
            {
                string mpgPath = mpgPaths[i];
                string mpgBase = Path.GetFileNameWithoutExtension(mpgPath);

                var ps = parsedSheets.FirstOrDefault(s =>
                             Path.GetFileNameWithoutExtension(s.MpgFileName).Equals(mpgBase, StringComparison.OrdinalIgnoreCase))
                         ?? (i < parsedSheets.Count ? parsedSheets[i] : null);

                if (ps == null) continue;

                string material = ps.Material;
                try
                {
                    var mpgLines = File.ReadLines(mpgPath).Take(8).ToList();
                    foreach (var ln in mpgLines)
                    {
                        if (ln.StartsWith("Material", StringComparison.OrdinalIgnoreCase) && ln.Contains(':'))
                        {
                            string parsedMat = ln[(ln.IndexOf(':') + 1)..].Trim();
                            if (!string.IsNullOrEmpty(parsedMat) && parsedMat.Length <= 25)
                            {
                                material = parsedMat;
                                break;
                            }
                        }
                    }
                }
                catch { }

                bool isChequered = PdfTextExtractor.IsChequeredSteel(material);
                string prefix = PdfStampService.ExtractPrefix(ps.Thickness, isChequered, mpgBase);
                if (!nextSlotByPrefix.TryGetValue(prefix, out int slot))
                {
                    slot = _repo.GetNextSlotForThickness(ps.Thickness, isChequered, mpgBase);
                }
                string assignedName = $"{prefix}_SL{slot:D2}.MPG";
                nextSlotByPrefix[prefix] = (slot % 15) + 1;
                lastUsedSlotByPrefix[prefix] = slot;

                string sourcePdf = !string.IsNullOrEmpty(ps.SourcePdfPath) ? ps.SourcePdfPath : pdfPaths[0];
                assignedItems.Add((mpgPath, ps, material, prefix, slot, assignedName, sourcePdf));
            }

            if (assignedItems.Count == 0)
            {
                StatusMessage = "⛔ Не удалось сопоставить .MPG файлы с картами из PDF.";
                return;
            }

            // Штампуем каждый исходный PDF: сверху Заказ/Изделие/УП/Ведомости, в шапке каждого листа — его слотовое имя УП
            string stampedDir = Path.Combine(Path.GetTempPath(), "BKMsystem", "stamped_pdf");
            Directory.CreateDirectory(stampedDir);
            var tempStampedFiles = new List<string>();
            var stampedPdfBySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string orderNoSummary = string.Join(", ", targetUnits.Select(u => u.OrderName).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase));
            string productSummary = string.Join(", ", targetUnits.Select(u => u.ProductName).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase));
            var vedomostNames = targetUnits
                .Select(u => string.IsNullOrWhiteSpace(u.UnitName) || string.Equals(u.UnitName, u.ProductName, StringComparison.OrdinalIgnoreCase)
                    ? u.ProductName
                    : $"{u.ProductName} — {u.UnitName}")
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var pdfGrp in assignedItems.GroupBy(x => x.SourcePdf, StringComparer.OrdinalIgnoreCase))
            {
                string srcPdf = pdfGrp.Key;
                if (!File.Exists(srcPdf)) continue;
                var cncNamesForPdf = pdfGrp.Select(x => PdfStampService.EnsureMpgExtension(Path.GetFileNameWithoutExtension(x.AssignedMpgName))).ToList();
                string tempPdfPath = Path.Combine(stampedDir, $"{Guid.NewGuid():N}.pdf");
                await Task.Run(() =>
                {
                    byte[] rawPdf = File.ReadAllBytes(srcPdf);
                    byte[] stamped = PdfStampService.StampPdf(rawPdf, orderNoSummary, productSummary, cncNamesForPdf, vedomostNames);
                    File.WriteAllBytes(tempPdfPath, stamped);
                });
                tempStampedFiles.Add(tempPdfPath);
                stampedPdfBySource[srcPdf] = tempPdfPath;
            }

            var savedNames = new List<string>();
            try
            {
                foreach (var entry in assignedItems)
                {
                    string mpgPath = entry.MpgPath;
                    var ps = entry.Sheet;
                    string assignedMpgFileName = entry.AssignedMpgName;
                    string assignedBase = Path.GetFileNameWithoutExtension(assignedMpgFileName);

                    // Выбираем узлы левого дерева именно этой толщины (если их несколько)
                    var sheetUnits = targetUnits;
                    var sameThickLeft = matchingLeftSheets
                        .Where(ls => ps.Thickness <= 0 || Math.Abs(ls.Thickness - ps.Thickness) < 0.25)
                        .ToList();
                    if (sameThickLeft.Count > 0)
                    {
                        var filtered = targetUnits.Where(tu => sameThickLeft.Any(ls =>
                            string.Equals(BomCodeNormalizer.CleanHierarchyKey(ls.OrderName), tu.OrderName, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(BomCodeNormalizer.CleanHierarchyKey(ls.ProductName), tu.ProductName, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(string.IsNullOrWhiteSpace(ls.UnitName) ? BomCodeNormalizer.CleanHierarchyKey(ls.ProductName) : BomCodeNormalizer.CleanHierarchyKey(ls.UnitName), tu.UnitName, StringComparison.OrdinalIgnoreCase)))
                            .ToList();
                        if (filtered.Count > 0)
                            sheetUnits = filtered;
                    }

                    foreach (var part in ps.Parts)
                    {
                        string partStem = Path.GetFileNameWithoutExtension(part.PartName);
                        var matchedCand = drawingCandidates.FirstOrDefault(c =>
                            (ps.Thickness <= 0 || Math.Abs(c.Thickness - ps.Thickness) < 0.25) &&
                            BomCodeNormalizer.IsMatchingDxfFileName(partStem, c.DrawingNumber));

                        if (string.IsNullOrEmpty(matchedCand.Order))
                        {
                            string drawKey = NestingPackageParser.NormalizeDrawingKey(
                                NestingPackageParser.ExtractDrawingNumber(part.PartName));
                            if (!string.IsNullOrEmpty(drawKey))
                            {
                                matchedCand = drawingCandidates.FirstOrDefault(c =>
                                    NestingPackageParser.NormalizeDrawingKey(c.DrawingNumber).Equals(drawKey, StringComparison.OrdinalIgnoreCase));
                            }
                        }

                        if (!string.IsNullOrEmpty(matchedCand.Order))
                        {
                            part.OrderName = matchedCand.Order;
                            part.ProductName = matchedCand.Product;
                            part.UnitName = matchedCand.Unit;
                        }
                        else
                        {
                            part.OrderName = sheetUnits[0].OrderName;
                            part.ProductName = sheetUnits[0].ProductName;
                            part.UnitName = sheetUnits[0].UnitName;
                        }
                    }

                    string pdfPathToSave = stampedPdfBySource.TryGetValue(entry.SourcePdf, out var sp) ? sp : entry.SourcePdf;
                    string pdfLogicalName = pdfPaths.Count > 1 ? Path.GetFileName(entry.SourcePdf) : "REPORT.pdf";

                    var fileDict = new Dictionary<string, string>
                    {
                        { assignedMpgFileName, mpgPath },
                        { pdfLogicalName, pdfPathToSave }
                    };

                    if (!string.IsNullOrEmpty(xlsxPath) && File.Exists(xlsxPath))
                    {
                        fileDict[Path.GetFileName(xlsxPath)] = xlsxPath;
                    }

                    var uploadModel = new NestingUploadModel
                    {
                        PackageId = packageId,
                        NestingName = assignedBase,
                        Material = entry.Material,
                        Thickness = (decimal)ps.Thickness,
                        SheetSize = ps.SheetSize,
                        TotalTime = ps.TotalTime,
                        PlannedDate = defaultPlannedDate,
                        TaskId = sheetUnits[0].TaskId,
                        OrderName = sheetUnits[0].OrderName,
                        ProductName = sheetUnits[0].ProductName,
                        UnitName = sheetUnits[0].UnitName,
                        TargetUnits = sheetUnits,
                        Parts = ps.Parts,
                        FilePaths = fileDict
                    };

                    await Task.Run(() => _repo.SavePackageSafe(uploadModel));
                    savedNames.Add(assignedBase);
                    savedCount++;
                }
            }
            finally
            {
                foreach (var tmp in tempStampedFiles)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }

            if (savedCount == 0)
            {
                StatusMessage = "⛔ Не удалось сопоставить .MPG файлы с картами из PDF.";
                return;
            }

            // Продвигаем счётчики слотов SL01..SL15 по каждой использованной толщине
            foreach (var kv in lastUsedSlotByPrefix)
            {
                _repo.AdvanceSlotForThickness(kv.Key, kv.Value);
            }

            // Освобождаем резервации листов загруженных толщин
            foreach (var s in matchingLeftSheets)
            {
                string key = !string.IsNullOrEmpty(s.ReservationKey)
                    ? s.ReservationKey
                    : MakeReservationKey(s.OrderName, s.ProductName, s.UnitName, s.Thickness.ToString(CultureInfo.InvariantCulture), s.SteelGrade);
                _repo.ReleaseSheet(key, CurrentMachineId);
            }

            AuditLogService.Log("Учет УП", "Загружен комплект УП", $"Карты: {string.Join(", ", savedNames)}; узлов: {targetUnits.Count}; заказ: {orderNoSummary}");
            NotificationService.Publish(
                new[] { "Operator", "Pdo", "Admin" },
                "Учет УП",
                "Загружены новые УП для резки",
                $"Заказ: {orderNoSummary} · Карты: {string.Join(", ", savedNames.Take(5))}{(savedNames.Count > 5 ? "…" : "")}",
                navigatePage: "Nesting",
                severity: "Success");
            LoadData();
            StatusMessage = $"✔ Загружено карт УП: {savedCount} ({string.Join(", ", savedNames)}). PDF проштампован, узлов: {targetUnits.Count}.";
        }
        catch (Exception ex)
        {
            StatusMessage = "⛔ Ошибка загрузки комплекта: " + ex.Message;
            Debug.WriteLine($"[ImportKit] ИСКЛЮЧЕНИЕ: {ex}");
        }
    }

    // ==================================================================
    //  СФОРМИРОВАТЬ КОМПЛЕКТ (.SSH + .NEST ПО КАЖДОЙ ТОЛЩИНЕ/МАТЕРИАЛУ + ЗАПУСК AJANCAM)
    // ==================================================================
    public async Task CreateDxfPackageAsync()
    {
        try
        {
            var leftSheets = GetLeftThicknessNodes();
            if (leftSheets.Count == 0)
            {
                await ShowMessageAsync("Внимание", "Сначала отметьте лист(ы) в правом дереве — они появятся слева.");
                return;
            }

            // Собираем детали по всем зарезервированным листам и группируем по (Толщина + Чистая марка стали для AJANCAM)
            var rawCollected = new List<(string DrawingNumber, int Quantity, double Thickness, string RawSteelGrade, string CleanSteel, string OrderName, string SheetFormat)>();

            foreach (var sheet in leftSheets)
            {
                string cleanSteel = Detail.ExtractAjanMaterialName(sheet.SteelGrade, sheet.Thickness);
                string fmt = !string.IsNullOrWhiteSpace(sheet.SheetFormat)
                    ? sheet.SheetFormat
                    : _dbService.GetPlannedSheetFormat(sheet.OrderName, sheet.ProductName, sheet.UnitName);

                var details = CollectDetailsFromPlan(sheet.OrderName, sheet.ProductName, sheet.UnitName, sheet.Thickness, sheet.SteelGrade);
                foreach (var d in details)
                {
                    if (string.IsNullOrWhiteSpace(d.DrawingNumber))
                        continue;

                    double th = d.Thickness > 0 ? d.Thickness : sheet.Thickness;
                    string itemCleanSteel = Detail.ExtractAjanMaterialName(d.SteelGrade, th);
                    rawCollected.Add((
                        d.DrawingNumber.Trim(),
                        Math.Max(1, d.Quantity),
                        Math.Round(th, 2),
                        d.SteelGrade,
                        string.IsNullOrWhiteSpace(itemCleanSteel) ? cleanSteel : itemCleanSteel,
                        BomCodeNormalizer.CleanHierarchyKey(sheet.OrderName),
                        fmt));
                }
            }

            if (rawCollected.Count == 0)
            {
                await ShowMessageAsync("Внимание", "В выбранных листах левого дерева не найдено деталей с номерами чертежей!");
                return;
            }

            // Группируем по (Толщина, Чистая марка стали) — под каждую толщину/марку своя программа .nest!
            var thicknessGroups = rawCollected
                .GroupBy(x => (x.Thickness, SteelKey: x.CleanSteel.ToUpperInvariant()))
                .OrderBy(g => g.Key.Thickness)
                .ThenBy(g => g.Key.SteelKey)
                .ToList();

            string targetBaseFolder = @"C:\AJAN_Temp_DXF";
            string networkPath = @"Y:\";

            StatusMessage = $"Поиск DXF в базе {networkPath} для {thicknessGroups.Count} групп(ы) толщин...";

            var dxfRequests = new List<DxfCollectionGroupRequest>();
            var groupMeta = new Dictionary<string, (double Thickness, string CleanSteel, string StockName, string SheetFormat)>();

            foreach (var grp in thicknessGroups)
            {
                double th = grp.Key.Thickness;
                string cleanSteel = grp.First().CleanSteel;
                string thText = th.ToString("0.##", CultureInfo.InvariantCulture).Replace('.', ',');
                var orders = grp.Select(x => x.OrderName).Where(o => !string.IsNullOrEmpty(o)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                string orderTag = orders.Count == 1 ? orders[0] : $"{orders.Count}зак";
                if (orderTag.Length > 18) orderTag = orderTag[..18].Trim();

                string stockName = $"{thText}мм_{cleanSteel}_{orderTag}";
                string groupKey = $"{th.ToString("0.##", CultureInfo.InvariantCulture)}|{cleanSteel}";
                string sheetFormat = grp.Select(x => x.SheetFormat).FirstOrDefault(f => !string.IsNullOrWhiteSpace(f)) ?? "1500 x 6000 мм";

                var aggregatedItems = grp
                    .GroupBy(x => BomCodeNormalizer.NormalizeCleanCode(x.DrawingNumber), StringComparer.OrdinalIgnoreCase)
                    .Select(dg => (DrawingNumber: dg.First().DrawingNumber, Quantity: dg.Sum(x => x.Quantity)))
                    .ToList();

                dxfRequests.Add(new DxfCollectionGroupRequest
                {
                    GroupKey = groupKey,
                    SubFolderName = $"{thText}мм_{cleanSteel}",
                    Items = aggregatedItems
                });

                groupMeta[groupKey] = (th, cleanSteel, stockName, sheetFormat);
            }

            var dxfResults = await _dxfCollector.CollectGroupedDxfFilesAsync(dxfRequests, networkPath, targetBaseFolder);

            var nestRequests = new List<NestGroupRequest>();
            var allMissing = new List<string>();

            foreach (var res in dxfResults)
            {
                if (res.MissingDrawings.Count > 0)
                    allMissing.AddRange(res.MissingDrawings);

                if (res.MatchedParts.Count == 0 || !groupMeta.TryGetValue(res.GroupKey, out var meta))
                    continue;

                nestRequests.Add(new NestGroupRequest
                {
                    StockName = meta.StockName,
                    Thickness = meta.Thickness,
                    SteelGrade = meta.CleanSteel,
                    SheetFormat = meta.SheetFormat,
                    Parts = res.MatchedParts
                });
            }

            if (nestRequests.Count == 0)
            {
                string missingPreview = allMissing.Count > 0
                    ? $" Не найдены на {networkPath}: {string.Join(", ", allMissing.Take(10))}{(allMissing.Count > 10 ? "…" : "")}"
                    : "";
                await ShowMessageAsync("Ошибка DXF", "Ни один DXF файл не найден в базе чертежей!" + missingPreview);
                return;
            }

            string stockHoldingDir = _nestGenerator.GetAjanStockHoldingDirectory();
            StatusMessage = $"Очистка старых программ и генерация {nestRequests.Count} .nest программ в {stockHoldingDir}...";

            var generatedPrograms = await Task.Run(() =>
                _nestGenerator.GenerateUnplacedPrograms(nestRequests, stockHoldingDir, clearOldFirst: true));

            if (generatedPrograms.Count == 0)
            {
                await ShowMessageAsync("Ошибка генерации", "Не удалось сформировать .nest файлы для AJANCAM.");
                return;
            }

            // Запускаем AJANCAM.exe (если он ещё не запущен) — дальше технолог сам нажимает «Открыть» и выбирает нест-программу из списка
            string? ajanExePath = await GetOrFindAjanCamPathAsync();
            bool launchedOrRunning = false;

            var existingAjan = Process.GetProcessesByName("AJANCAM");
            if (existingAjan.Length > 0)
            {
                launchedOrRunning = true;
            }
            else if (!string.IsNullOrEmpty(ajanExePath) && File.Exists(ajanExePath))
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = ajanExePath,
                    WorkingDirectory = Path.GetDirectoryName(ajanExePath) ?? targetBaseFolder,
                    UseShellExecute = true
                };
                Process.Start(startInfo);
                launchedOrRunning = true;
            }

            string progSummary = string.Join("; ", generatedPrograms.Select(p =>
                $"{p.StockName} ({p.UniquePartsCount} поз. / {p.TotalPiecesCount} шт., {p.Amperage})"));

            string missingNote = allMissing.Count > 0
                ? $" ⚠ Не найдены DXF ({allMissing.Count}): {string.Join(", ", allMissing.Distinct().Take(6))}{(allMissing.Count > 6 ? "…" : "")}."
                : "";

            string ajanNote = launchedOrRunning
                ? " В AJANCAM нажмите «Открыть» → выберите программу из списка."
                : " (AJANCAM.exe не найден для автозапуска — откройте AJANCAM вручную).";

            StatusMessage = $"✔ Сформировано программ раскроя ({generatedPrograms.Count}): {progSummary}.{missingNote}{ajanNote}";
            AuditLogService.Log("Учет УП", "Сформирован комплект .nest",
                $"Программ: {generatedPrograms.Count} ({progSummary})");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Критическая ошибка", $"Произошла ошибка при формировании комплекта:\n{ex.Message}");
        }
    }

    // ==================================================================
    //  СБОР ДЕТАЛЕЙ ПО ЗАКАЗУ / ВЕДОМОСТИ / СБОРОЧНОЙ ЕДИНИЦЕ / ТОЛЩИНЕ
    // ==================================================================
    private List<(string DrawingNumber, int Quantity, double Thickness, string SteelGrade)> CollectDetailsFromPlan(
        string orderName, string productName, string unitName, double thickness, string steel)
    {
        var result = new List<(string, int, double, string)>();
        string wantOrder = BomCodeNormalizer.CleanHierarchyKey(orderName);
        string wantProduct = BomCodeNormalizer.CleanHierarchyKey(productName);
        string wantUnit = BomCodeNormalizer.CleanHierarchyKey(unitName);

        // Читаем напрямую из таблицы Details по точным ключам 3 уровней, чтобы не зависеть от свёрнутости правого дерева
        try
        {
            using var conn = _dbService.CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT DrawingNumber, Quantity, Thickness, SteelGrade, Dimensions
                FROM Details
                WHERE OrderName = @o
                  AND (@p = '' OR @p = 'Все изделия' OR @p = 'Все ведомости' OR ProductName = @p)
                  AND (@u = '' OR @u = 'Весь узел' OR UnitName = @u OR @u = @p)
                  AND (DetailType = 'Плазма' OR DetailType = 'Лист' OR DetailType IS NULL);";
            cmd.Parameters.AddWithValue("@o", wantOrder);
            cmd.Parameters.AddWithValue("@p", wantProduct);
            cmd.Parameters.AddWithValue("@u", wantUnit);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string drawing = r.IsDBNull(0) ? "" : r.GetString(0).Trim();
                if (string.IsNullOrWhiteSpace(drawing)) continue;

                int qty = r.IsDBNull(1) ? 1 : Math.Max(1, r.GetInt32(1));
                double dbTh = r.IsDBNull(2) ? 0 : r.GetDouble(2);
                string dbSteel = r.IsDBNull(3) ? "" : r.GetString(3);
                string dims = r.IsDBNull(4) ? "" : r.GetString(4);

                double parsedTh = Detail.ParseThickness(dbSteel, dims);
                double effectiveTh = parsedTh > 0 ? parsedTh : dbTh;

                if (thickness > 0 && Math.Abs(effectiveTh - thickness) > 0.05)
                    continue;

                if (!string.IsNullOrWhiteSpace(steel) &&
                    !string.Equals(dbSteel, steel, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Detail.ExtractAjanMaterialName(dbSteel, effectiveTh), Detail.ExtractAjanMaterialName(steel, thickness), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add((drawing, qty, effectiveTh, string.IsNullOrWhiteSpace(dbSteel) ? steel : dbSteel));
            }
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            // Фолбэк при оффлайне через кэшированное дерево ведомости
            var cachedTree = _dbService.GetStatementTreeFromDb();
            foreach (var ordNode in cachedTree.Where(o => string.Equals(BomCodeNormalizer.CleanHierarchyKey(o.Title), wantOrder, StringComparison.OrdinalIgnoreCase)))
            foreach (var prodNode in ordNode.Children.Where(p => string.IsNullOrEmpty(wantProduct) || string.Equals(BomCodeNormalizer.CleanHierarchyKey(p.Title), wantProduct, StringComparison.OrdinalIgnoreCase)))
            foreach (var uNode in prodNode.Children.Where(u => string.IsNullOrEmpty(wantUnit) || wantUnit == wantProduct || string.Equals(BomCodeNormalizer.CleanHierarchyKey(u.Title), wantUnit, StringComparison.OrdinalIgnoreCase)))
            foreach (var det in uNode.Children.Where(c => !c.IsGroup && !string.IsNullOrWhiteSpace(c.DrawingNumber)))
            {
                double detTh = ParseThickness(det.Thickness);
                if (thickness > 0 && Math.Abs(detTh - thickness) > 0.05) continue;
                result.Add((det.DrawingNumber.Trim(), Math.Max(1, det.Quantity), detTh, det.SteelGrade));
            }
        }
        catch
        {
            // Фолбэк при оффлайне через кэшированное дерево ведомости
            var cachedTree = _dbService.GetStatementTreeFromDb();
            foreach (var ordNode in cachedTree.Where(o => string.Equals(BomCodeNormalizer.CleanHierarchyKey(o.Title), wantOrder, StringComparison.OrdinalIgnoreCase)))
            foreach (var prodNode in ordNode.Children.Where(p => string.IsNullOrEmpty(wantProduct) || string.Equals(BomCodeNormalizer.CleanHierarchyKey(p.Title), wantProduct, StringComparison.OrdinalIgnoreCase)))
            foreach (var uNode in prodNode.Children.Where(u => string.IsNullOrEmpty(wantUnit) || wantUnit == wantProduct || string.Equals(BomCodeNormalizer.CleanHierarchyKey(u.Title), wantUnit, StringComparison.OrdinalIgnoreCase)))
            foreach (var det in uNode.Children.Where(c => !c.IsGroup && !string.IsNullOrWhiteSpace(c.DrawingNumber)))
            {
                double detTh = ParseThickness(det.Thickness);
                if (thickness > 0 && Math.Abs(detTh - thickness) > 0.05) continue;
                result.Add((det.DrawingNumber.Trim(), Math.Max(1, det.Quantity), detTh, det.SteelGrade));
            }
        }

        return result;
    }

    private List<PlanTaskGroupNode> GetLeftThicknessNodes()
    {
        var list = new List<PlanTaskGroupNode>();
        void Collect(IEnumerable<PlanTaskGroupNode> nodes)
        {
            foreach (var n in nodes)
            {
                if (n.NodeType == "Thickness")
                    list.Add(n);
                if (n.Children.Count > 0)
                    Collect(n.Children);
            }
        }
        Collect(PlanTaskTree);
        return list;
    }

    // ==================================================================
    //  ЛЕВАЯ КОЛОНКА ("В работе на этом ПК"): Папка -> Ведомость -> Сборка -> Толщина
    // ==================================================================
    private void LoadPlanTaskTree() => _ = LoadDataAsync();

    private static HashSet<string> CaptureExpandedKeys(IEnumerable<PlanTaskGroupNode> nodes)
    {
        var keys = new HashSet<string>();
        void Walk(IEnumerable<PlanTaskGroupNode> level, string parentPath)
        {
            foreach (var n in level)
            {
                string path = parentPath + "/" + n.NodeType + ":" + n.Title;
                if (n.IsExpanded) keys.Add(path);
                if (n.Children.Count > 0) Walk(n.Children, path);
            }
        }
        Walk(nodes, "");
        return keys;
    }

    private static void RestoreExpandedKeys(IEnumerable<PlanTaskGroupNode> nodes, HashSet<string> expandedKeys)
    {
        if (expandedKeys.Count == 0) return;
        void Walk(IEnumerable<PlanTaskGroupNode> level, string parentPath)
        {
            foreach (var n in level)
            {
                string path = parentPath + "/" + n.NodeType + ":" + n.Title;
                n.IsExpanded = expandedKeys.Contains(path);
                if (n.Children.Count > 0) Walk(n.Children, path);
            }
        }
        Walk(nodes, "");
    }

    [RelayCommand]
    private void ReleaseTaskReservation(PlanTaskGroupNode? node)
    {
        if (node == null || string.IsNullOrEmpty(node.ReservationKey)) return;
        _repo.ReleaseSheet(node.ReservationKey, CurrentMachineId);
        StatusMessage = $"Лист «{node.Title}» возвращён в правое дерево.";
        LoadData();
    }

    // ==================================================================
    //  ПРАВАЯ КОЛОНКА (План: Дата -> Папка -> Ведомость -> Сборочная единица -> Листы по толщине)
    // ==================================================================
    public void LoadData() => _ = LoadDataAsync();

    private async Task LoadDataAsync()
    {
        if (_disposed) return;
        int version = System.Threading.Interlocked.Increment(ref _refreshVersion);

        var data = await Task.Run(() =>
        {
            var covered = _repo.GetCoveredSheetKeys();
            var reserved = _repo.GetAllReservedKeys();
            var rawTree = _dbService.GetTechnologistPlanTree();
            var mine = _repo.GetMyReservations(CurrentMachineId);

            var freshRoots = new List<StatementItem>();
            foreach (var dateNode in rawTree)
            {
                string plannedDate = dateNode.Title.Replace("📅 План на", "").Trim();
                ProcessNodeAndGroupLeafs(dateNode, plannedDate, covered, reserved);
                if (dateNode.Children.Any())
                    freshRoots.Add(dateNode);
            }

            PlanTaskGroupNode? leftRoot = null;
            if (mine.Count > 0)
            {
                var root = new PlanTaskGroupNode
                {
                    Title = "В работе на этом ПК",
                    NodeType = "Date",
                    PlannedDate = DateTime.Today.ToString("yyyy-MM-dd")
                };

                foreach (var byOrder in mine.GroupBy(r => r.OrderName, StringComparer.OrdinalIgnoreCase))
                {
                    var orderNode = new PlanTaskGroupNode
                    {
                        Title = byOrder.Key,
                        NodeType = "Order",
                        OrderName = byOrder.Key,
                        PlannedDate = root.PlannedDate
                    };

                    foreach (var byProduct in byOrder.GroupBy(r => r.ProductName, StringComparer.OrdinalIgnoreCase))
                    {
                        var productNode = new PlanTaskGroupNode
                        {
                            Title = byProduct.Key,
                            NodeType = "Product",
                            OrderName = byOrder.Key,
                            ProductName = byProduct.Key,
                            PlannedDate = root.PlannedDate
                        };

                        foreach (var byUnit in byProduct.GroupBy(r => string.IsNullOrWhiteSpace(r.UnitName) ? r.ProductName : r.UnitName, StringComparer.OrdinalIgnoreCase))
                        {
                            var unitNode = new PlanTaskGroupNode
                            {
                                Title = byUnit.Key,
                                NodeType = "Unit",
                                OrderName = byOrder.Key,
                                ProductName = byProduct.Key,
                                UnitName = byUnit.Key,
                                PlannedDate = root.PlannedDate
                            };

                            foreach (var r in byUnit)
                            {
                                double th = ParseThickness(r.Thickness);
                                if (IsCovered(covered, r.OrderName, r.ProductName, r.UnitName, th))
                                    continue;

                                unitNode.Children.Add(new PlanTaskGroupNode
                                {
                                    Title = string.IsNullOrWhiteSpace(r.SheetTitle)
                                        ? $"{r.Thickness}мм, {r.SteelGrade}"
                                        : r.SheetTitle,
                                    NodeType = "Thickness",
                                    OrderName = r.OrderName,
                                    ProductName = r.ProductName,
                                    UnitName = string.IsNullOrWhiteSpace(r.UnitName) ? r.ProductName : r.UnitName,
                                    PlannedDate = string.IsNullOrWhiteSpace(r.PlannedDate) ? root.PlannedDate : r.PlannedDate,
                                    SheetFormat = r.SheetFormat ?? "",
                                    Thickness = th,
                                    SteelGrade = r.SteelGrade ?? "",
                                    ReservationKey = r.ReservationKey
                                });
                            }

                            if (unitNode.Children.Count > 0)
                                productNode.Children.Add(unitNode);
                        }

                        if (productNode.Children.Count > 0)
                            orderNode.Children.Add(productNode);
                    }

                    if (orderNode.Children.Count > 0)
                        root.Children.Add(orderNode);
                }

                if (root.Children.Count > 0)
                    leftRoot = root;
            }

            return (freshRoots, leftRoot);
        });

        if (_disposed || version != System.Threading.Volatile.Read(ref _refreshVersion))
            return;

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed || version != System.Threading.Volatile.Read(ref _refreshVersion))
                return;

            MergeTree(PlanTree, data.freshRoots, n => $"{n.OrderName}|{n.ProductName}|{n.UnitName}|{n.Title}");
            foreach (var dateNode in PlanTree)
                SubscribeToSelection(dateNode);

            var expandedKeys = CaptureExpandedKeys(PlanTaskTree);
            PlanTaskTree.Clear();
            if (data.leftRoot != null)
                PlanTaskTree.Add(data.leftRoot);
            RestoreExpandedKeys(PlanTaskTree, expandedKeys);
        });
    }

    private static void MergeTree(ObservableCollection<StatementItem> existing, List<StatementItem> fresh, Func<StatementItem, string> keySelector)
    {
        var freshKeys = new HashSet<string>(fresh.Select(keySelector));

        for (int i = existing.Count - 1; i >= 0; i--)
        {
            if (!freshKeys.Contains(keySelector(existing[i])))
                existing.RemoveAt(i);
        }

        for (int i = 0; i < fresh.Count; i++)
        {
            var freshNode = fresh[i];
            string key = keySelector(freshNode);
            var oldNode = existing.FirstOrDefault(n => keySelector(n) == key);

            if (oldNode != null)
            {
                CopyStatementFields(oldNode, freshNode);
                MergeTree(oldNode.Children, freshNode.Children.ToList(), keySelector);

                int curIndex = existing.IndexOf(oldNode);
                if (curIndex != i)
                    existing.Move(curIndex, Math.Min(i, existing.Count - 1));
            }
            else
            {
                existing.Insert(Math.Min(i, existing.Count), freshNode);
            }
        }
    }

    private static void CopyStatementFields(StatementItem target, StatementItem source)
    {
        target.Title = source.Title;
        target.IsGroup = source.IsGroup;
        target.OrderName = source.OrderName;
        target.ProductName = source.ProductName;
        target.UnitName = source.UnitName;
        target.DrawingNumber = source.DrawingNumber;
        target.Thickness = source.Thickness;
        target.SteelGrade = source.SteelGrade;
        target.Quantity = source.Quantity;
        target.DetailType = source.DetailType;
        target.Profile = source.Profile;
        target.Length = source.Length;
        target.DetailData = source.DetailData;
        target.ProductGroupName = source.ProductGroupName;
        target.ExcelFilePath = source.ExcelFilePath;
        target.IsSelected = source.IsSelected;
        target.IsEnabled = source.IsEnabled;
    }

    [RelayCommand]
    private void ToggleReservation(StatementItem? node)
    {
        if (node == null || !node.IsGroup || string.IsNullOrEmpty(node.Thickness)) return;

        var (orderName, productName, unitName, plannedDate) = ResolveHierarchyForSheetNode(node);
        string key = MakeReservationKey(orderName, productName, unitName, node.Thickness, node.SteelGrade);

        if (node.IsSelected)
        {
            _repo.ReleaseSheet(key, CurrentMachineId);
            node.IsSelected = false;
        }
        else
        {
            string sheetFormat = node.ProductGroupName ?? "";
            bool ok = _repo.TryReserveSheet(
                key,
                orderName,
                productName,
                node.Title,
                node.Thickness,
                node.SteelGrade,
                CurrentMachineId,
                unitName,
                plannedDate,
                sheetFormat);

            if (ok)
            {
                node.IsSelected = true;
                StatusMessage = $"Лист «{node.DisplayTitle}» ({unitName}) взят в работу.";
            }
            else
            {
                StatusMessage = $"Лист «{node.DisplayTitle}» уже взят в работу на другом ПК.";
            }
        }

        LoadData();
    }

    private (string OrderName, string ProductName, string UnitName, string PlannedDate) ResolveHierarchyForSheetNode(StatementItem node)
    {
        string ord = !string.IsNullOrWhiteSpace(node.OrderName) ? node.OrderName : "";
        string prod = !string.IsNullOrWhiteSpace(node.ProductName) ? node.ProductName : "";
        string unit = !string.IsNullOrWhiteSpace(node.UnitName) ? node.UnitName : "";
        string dateStr = !string.IsNullOrWhiteSpace(node.ExcelFilePath) ? node.ExcelFilePath : DateTime.Today.ToString("yyyy-MM-dd");

        if (string.IsNullOrEmpty(ord) || string.IsNullOrEmpty(prod))
        {
            var unitParent = FindParentNode(PlanTree, node);
            var prodParent = unitParent != null ? FindParentNode(PlanTree, unitParent) : null;
            var ordParent = prodParent != null ? FindParentNode(PlanTree, prodParent) : null;
            ord = BomCodeNormalizer.CleanHierarchyKey(ordParent?.Title ?? "");
            prod = BomCodeNormalizer.CleanHierarchyKey(prodParent?.Title ?? "");
            unit = BomCodeNormalizer.CleanHierarchyKey(unitParent?.Title ?? "");
        }

        return (
            BomCodeNormalizer.CleanHierarchyKey(ord),
            BomCodeNormalizer.CleanHierarchyKey(prod),
            BomCodeNormalizer.CleanHierarchyKey(unit),
            dateStr);
    }

    private static string MakeReservationKey(string orderName, string productName, string unitName, string thickness, string? steelGrade)
    {
        string o = BomCodeNormalizer.CleanHierarchyKey(orderName);
        string p = BomCodeNormalizer.CleanHierarchyKey(productName);
        string u = BomCodeNormalizer.CleanHierarchyKey(unitName);
        return $"{o}|{p}|{u}|{thickness}|{steelGrade ?? ""}".ToLowerInvariant();
    }

    private void ProcessNodeAndGroupLeafs(
        StatementItem node,
        string plannedDate,
        HashSet<string> covered,
        HashSet<string> reserved)
    {
        if (!node.IsGroup) return;

        if (node.Children.Any(c => !c.IsGroup))
        {
            string orderName = BomCodeNormalizer.CleanHierarchyKey(node.OrderName);
            string productName = BomCodeNormalizer.CleanHierarchyKey(node.ProductName);
            string unitName = BomCodeNormalizer.CleanHierarchyKey(string.IsNullOrWhiteSpace(node.UnitName) ? node.Title : node.UnitName);
            string sheetFormat = node.ProductGroupName ?? "1500x6000";

            var rawDetails = node.Children.Where(c => !c.IsGroup).ToList();
            node.Children.Clear();

            var sheetGroups = rawDetails
                .GroupBy(d => new { d.Thickness, d.SteelGrade })
                .OrderBy(g => ParseThickness(g.Key.Thickness))
                .ThenBy(g => g.Key.SteelGrade);

            foreach (var group in sheetGroups)
            {
                double th = ParseThickness(group.Key.Thickness);
                if (IsCovered(covered, orderName, productName, unitName, th))
                    continue;

                string resKey = MakeReservationKey(orderName, productName, unitName, group.Key.Thickness, group.Key.SteelGrade);
                string legacyResKey = $"{orderName}|{productName}|{group.Key.Thickness}|{group.Key.SteelGrade}".ToLowerInvariant();
                if (reserved.Contains(resKey) || reserved.Contains(legacyResKey))
                    continue;

                int totalPieces = group.Sum(x => Math.Max(1, x.Quantity));
                var sheetNode = new StatementItem
                {
                    Title = $"{group.Key.Thickness}мм, {group.Key.SteelGrade} ({group.Count()} поз., {totalPieces} шт.)",
                    OrderName = orderName,
                    ProductName = productName,
                    UnitName = unitName,
                    ProductGroupName = sheetFormat,
                    ExcelFilePath = plannedDate, // Храним плановую дату узла
                    Thickness = group.Key.Thickness,
                    SteelGrade = group.Key.SteelGrade,
                    Profile = group.First().Profile,
                    IsGroup = true
                };

                foreach (var detail in group)
                    sheetNode.Children.Add(detail);

                node.Children.Add(sheetNode);
            }
        }
        else
        {
            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                var child = node.Children[i];
                ProcessNodeAndGroupLeafs(child, plannedDate, covered, reserved);

                if (child.IsGroup && !child.Children.Any())
                    node.Children.RemoveAt(i);
            }
        }
    }

    private static bool IsCovered(HashSet<string> covered, string order, string product, string unit, double thickness)
    {
        string o = BomCodeNormalizer.CleanHierarchyKey(order).ToLowerInvariant();
        string p = BomCodeNormalizer.CleanHierarchyKey(product).ToLowerInvariant();
        string u = BomCodeNormalizer.CleanHierarchyKey(unit).ToLowerInvariant();
        string th = thickness.ToString("0.##", CultureInfo.InvariantCulture);

        return covered.Contains($"{o}|{p}|{u}|{th}") || covered.Contains($"{o}|{p}|{th}");
    }

    private static double ParseThickness(string? thickness)
    {
        if (double.TryParse(thickness?.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double result))
            return result;
        return 0;
    }

    private readonly HashSet<StatementItem> _subscribedNodes = new();

    private void SubscribeToSelection(StatementItem item)
    {
        if (item.IsGroup && !string.IsNullOrEmpty(item.Thickness) && _subscribedNodes.Add(item))
        {
            item.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(StatementItem.IsSelected))
                {
                    foreach (var child in item.Children)
                        child.IsSelected = item.IsSelected;
                }
            };
        }

        foreach (var child in item.Children)
            SubscribeToSelection(child);
    }

    private async Task<string?> GetOrFindAjanCamPathAsync()
    {
        string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BKMsystem");
        string configFilePath = Path.Combine(appDataDir, "ajan_path.txt");

        if (File.Exists(configFilePath))
        {
            string savedPath = (await File.ReadAllTextAsync(configFilePath)).Trim();
            if (File.Exists(savedPath))
                return savedPath;
        }

        string[] commonPaths =
        {
            @"C:\Program Files (x86)\AJAN ELECTRONICS\AJANCAM V8.0\AJANCAM.exe",
            @"C:\Program Files\AJAN ELECTRONICS\AJANCAM V8.0\AJANCAM.exe",
            @"C:\Ajan\AJANCAM.exe",
            @"C:\Ajan\AjanCAM.exe",
            @"D:\Ajan\AJANCAM.exe"
        };

        foreach (var path in commonPaths)
        {
            if (File.Exists(path))
            {
                await SaveAjanPathAsync(configFilePath, path);
                return path;
            }
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow != null)
        {
            var topLevel = TopLevel.GetTopLevel(desktop.MainWindow);
            if (topLevel != null)
            {
                var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Укажите исполняемый файл AJANCAM.exe",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Исполняемые файлы (*.exe)") { Patterns = new[] { "*.exe" } }
                    }
                });

                if (files.Count > 0)
                {
                    string selectedPath = files[0].Path.LocalPath;
                    await SaveAjanPathAsync(configFilePath, selectedPath);
                    return selectedPath;
                }
            }
        }

        return null;
    }

    private static async Task SaveAjanPathAsync(string configPath, string exePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(configPath, exePath);
        }
        catch { }
    }

    private Task ShowMessageAsync(string title, string message)
    {
        Debug.WriteLine($"[{title}] {message}");
        StatusMessage = $"{title}: {message}";
        return Task.CompletedTask;
    }

    public class AsyncRelayCommand : ICommand
    {
        private readonly Func<Task> _execute;
        private bool _isExecuting;

        public AsyncRelayCommand(Func<Task> execute) => _execute = execute;
        public bool CanExecute(object? parameter) => !_isExecuting;

        public async void Execute(object? parameter)
        {
            if (_isExecuting) return;
            _isExecuting = true;
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);

            try
            {
                await _execute();
            }
            finally
            {
                _isExecuting = false;
                CanExecuteChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler? CanExecuteChanged;
    }

    private StatementItem? FindParentNode(IEnumerable<StatementItem> nodes, StatementItem targetChild)
    {
        foreach (var node in nodes)
        {
            if (node.Children.Contains(targetChild))
                return node;

            var parent = FindParentNode(node.Children, targetChild);
            if (parent != null)
                return parent;
        }
        return null;
    }
}
