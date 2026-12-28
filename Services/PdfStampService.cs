using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;

namespace BKMsystem.Services;

/// <summary>
/// Сервис модификации PDF раскроя:
/// 1) В самом верху каждой страницы подписывает Заказ и Изделие (папку ведомости).
/// 2) В табличке шапки («Имя файла») на каждом листе прописывает своё имя УП (Лист 1 -> 04S_SL01.mpg, Лист 2 -> 04S_SL02.mpg и т.д.),
///    чтобы распечатанный PDF всегда 1-в-1 совпадал с именами УП на флешке.
/// 3) Формирует имена УП по слотам SL01..SL15 отдельно для каждой толщины листа (04S_SL01..15, 08S_SL01..15, 10S_SL01..15).
/// </summary>
public static class PdfStampService
{
    private static byte[]? _fontRegularBytes;
    private static byte[]? _fontBoldBytes;

    /// <summary>
    /// Формирует стандартное имя файла УП вида 04S_SL01.mpg по толщине листа и номеру слота (1..15).
    /// </summary>
    public static string BuildSlotFileName(string? thickness, int slotNumber, string? existingFileName = null)
    {
        int slot = ((slotNumber - 1) % 15) + 1;
        if (slot <= 0) slot = 1;

        string prefix = ExtractPrefix(thickness, existingFileName);
        return $"{prefix}_SL{slot:D2}.mpg";
    }

    public static string BuildSlotFileName(double thickness, bool isChequered, int slotNumber, string? existingFileName = null)
    {
        int slot = ((slotNumber - 1) % 15) + 1;
        if (slot <= 0) slot = 1;

        string prefix = ExtractPrefix(thickness, isChequered, existingFileName);
        return $"{prefix}_SL{slot:D2}.mpg";
    }

    public static string ExtractPrefix(double thickness, bool isChequered, string? existingFileName = null)
    {
        if (!string.IsNullOrWhiteSpace(existingFileName))
        {
            var m = Regex.Match(existingFileName.Trim(), @"^([0-9]{1,2}[A-Za-zА-Яа-я]+)_SL\d+", RegexOptions.IgnoreCase);
            if (m.Success)
                return m.Groups[1].Value.ToUpperInvariant();
        }

        if (thickness > 0)
        {
            int thVal = Math.Max(1, (int)Math.Round(thickness));
            return $"{thVal:D2}{(isChequered ? "C" : "S")}";
        }

        return isChequered ? "00C" : "00S";
    }

    public static string ExtractPrefix(string? thickness, string? existingFileName = null)
    {
        // Если в исходном имени уже есть префикс вида 04S_SL.. или 12U_SL..
        if (!string.IsNullOrWhiteSpace(existingFileName))
        {
            var m = Regex.Match(existingFileName.Trim(), @"^([0-9]{1,2}[A-Za-zА-Яа-я]+)_SL\d+", RegexOptions.IgnoreCase);
            if (m.Success)
                return m.Groups[1].Value.ToUpperInvariant();
        }

        // Иначе строим префикс из толщины листа: например "4" -> "04S", "10" -> "10S"
        if (!string.IsNullOrWhiteSpace(thickness))
        {
            var mTh = Regex.Match(thickness.Trim(), @"(\d+)");
            if (mTh.Success && int.TryParse(mTh.Groups[1].Value, out int thVal) && thVal > 0)
            {
                return $"{thVal:D2}S";
            }
        }

        return "00S";
    }

    /// <summary>
    /// Извлекает номер слота (1..15) из имени вида 08S_SL05.mpg, если он там есть.
    /// </summary>
    public static int? TryParseSlotFromName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var m = Regex.Match(fileName, @"_SL(\d{1,2})", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int slot) && slot >= 1 && slot <= 15)
            return slot;
        return null;
    }

    public static string EnsureMpgExtension(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string trimmed = name.Trim();
        return trimmed.EndsWith(".mpg", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".mpg";
    }

    /// <summary>
    /// Перегрузка для одного имени или строки имён через запятую.
    /// </summary>
    public static byte[] StampPdf(byte[] originalPdfBytes, string orderNo, string product, string cncFileNamesCsv)
    {
        var list = (cncFileNamesCsv ?? "")
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(EnsureMpgExtension)
            .Where(s => s.Length > 0)
            .ToList();

        return StampPdf(originalPdfBytes, orderNo, product, list, null);
    }

    /// <summary>
    /// Накладывает на PDF штамп изделия в самом верху страницы и постранично обновляет ячейку «Имя файла»
    /// для каждого листа раскроя (1-й лист -> sheetCncNames[0], 2-й лист -> sheetCncNames[1] и т.д.).
    /// </summary>
    public static byte[] StampPdf(
        byte[] originalPdfBytes,
        string orderNo,
        string product,
        IReadOnlyList<string> sheetCncNames,
        IReadOnlyList<string>? vedomostNames = null)
    {
        if (originalPdfBytes == null || originalPdfBytes.Length == 0)
            return Array.Empty<byte>();

        try
        {
            EnsureFontsLoaded();
            if (_fontRegularBytes == null || _fontBoldBytes == null)
                return originalPdfBytes;

            using var srcDoc = PdfDocument.Open(originalPdfBytes);
            using var builder = new PdfDocumentBuilder();

            var fontReg = builder.AddTrueTypeFont(_fontRegularBytes);
            var fontBold = builder.AddTrueTypeFont(_fontBoldBytes);

            var cleanNames = (sheetCncNames ?? Array.Empty<string>())
                .Select(EnsureMpgExtension)
                .Where(x => x.Length > 0)
                .ToList();

            string allCncSummary = cleanNames.Count > 0 ? string.Join(", ", cleanNames) : "";
            int sheetPageCounter = 0;

            for (int pageNum = 1; pageNum <= srcDoc.NumberOfPages; pageNum++)
            {
                var srcPage = srcDoc.GetPage(pageNum);
                var pageBuilder = builder.AddPage(srcDoc, pageNum);
                pageBuilder.NewContentStreamAfter();

                double W = srcPage.Width;
                double H = srcPage.Height;

                // Проверяем, есть ли на этой странице таблица с полем «Имя файла»
                string pageSpecificCnc = "";
                if (cleanNames.Count > 0)
                {
                    int idx = Math.Min(sheetPageCounter, cleanNames.Count - 1);
                    pageSpecificCnc = cleanNames[idx];
                }

                bool replacedTableFile = false;
                if (!string.IsNullOrWhiteSpace(pageSpecificCnc))
                {
                    replacedTableFile = ReplaceFileNameInHeaderTable(srcPage, pageBuilder, W, H, pageSpecificCnc, fontReg);
                    if (replacedTableFile)
                        sheetPageCounter++;
                }

                // Вместо двух центральных таблиц про время резки / проколы / веса рисуем таблицу Заказа, Изделия, УП и всех Ведомостей
                string bannerCnc = replacedTableFile ? pageSpecificCnc : allCncSummary;
                ClearLegacyTopBannerIfPresent(srcPage, pageBuilder, W, H);
                DrawVedomostsStampTable(srcPage, pageBuilder, W, H, orderNo, product, bannerCnc, vedomostNames, fontBold, fontReg);
            }

            return builder.Build();
        }
        catch
        {
            return originalPdfBytes;
        }
    }

    /// <summary>
    /// Если PDF в базе был сохранён со старым верхним штампом (до сохранения OriginalPdfData),
    /// аккуратно закрываем старый верхний штамп белым прямоугольником, не задевая логотип слева, дату справа и шапку таблицы снизу.
    /// </summary>
    private static void ClearLegacyTopBannerIfPresent(Page srcPage, PdfPageBuilder page, double pageWidth, double pageHeight)
    {
        try
        {
            var topMidLetters = srcPage.Letters
                .Where(l => !string.IsNullOrWhiteSpace(l.Value) &&
                            l.StartBaseLine.Y > pageHeight - 45.5 &&
                            l.StartBaseLine.X > 55 &&
                            l.StartBaseLine.X < pageWidth - 105)
                .ToList();

            if (topMidLetters.Count == 0) return;

            // В чистом PDF в этой зоне либо пусто (листы раскроя), либо заголовок «Общий список деталей» / «Total Cut List» (X ~ 150..235, <= 20 букв)
            bool hasLegacyStamp = topMidLetters.Count > 22 ||
                                  topMidLetters.Any(l => l.StartBaseLine.X < 145 || l.StartBaseLine.X > 240);

            if (hasLegacyStamp)
            {
                double boxX = 39.0;
                double boxW = Math.Max(320.0, pageWidth - 140.0);
                double boxY = pageHeight - 44.8;
                double boxH = 41.5;
                page.SetStrokeColor(255, 255, 255);
                page.SetTextAndFillColor(255, 255, 255);
                page.DrawRectangle(new PdfPoint(boxX, boxY), boxW, boxH, 0, fill: true);
            }
        }
        catch { }
    }

    /// <summary>
    /// Находит область двух центральных таблиц («Время резки деталей» / «Part Cutting Time» и «Количество проколов» / «Total Piercing»,
    /// либо итоговой таблицы проколов/весов на листе «Общий список деталей» / «Total Cut List»).
    /// </summary>
    private static (double BottomY, double Height)? FindMiddleTablesRegion(Page srcPage, double pageHeight)
    {
        var letters = srcPage.Letters
            .Where(l => !string.IsNullOrWhiteSpace(l.Value) &&
                        l.StartBaseLine.Y < pageHeight - 100 &&
                        l.StartBaseLine.Y > 30)
            .ToList();

        if (letters.Count == 0) return null;

        var lines = letters
            .GroupBy(l => Math.Round(l.StartBaseLine.Y / 2.0) * 2.0)
            .Select(g => (
                PdfY: g.Average(l => l.StartBaseLine.Y),
                Text: string.Concat(g.OrderBy(l => l.StartBaseLine.X).Select(l => l.Value))
            ))
            .OrderByDescending(x => x.PdfY)
            .ToList();

        // 1. Страница листа раскроя: две таблицы по центру (слева Время резки / Part Cutting Time, справа Количество проколов / Total Piercing)
        var sheetTop = lines.FirstOrDefault(l =>
            l.Text.Contains("Времярезкидеталей", StringComparison.OrdinalIgnoreCase) ||
            l.Text.Contains("PartCuttingTime=", StringComparison.OrdinalIgnoreCase));

        var sheetBot = lines.FirstOrDefault(l =>
            l.Text.Contains("Общеевремярезки", StringComparison.OrdinalIgnoreCase) ||
            l.Text.Contains("TotalCuttingTime", StringComparison.OrdinalIgnoreCase));

        if (sheetTop.Text != null && sheetBot.Text != null && sheetTop.PdfY > sheetBot.PdfY)
        {
            double rectTop = sheetTop.PdfY + 11.5;
            double rectBottom = sheetBot.PdfY - 7.0;

            // Проверяем верхнюю границу таблицы деталей под ними, чтобы не задеть её рамку
            var partsHeader = lines
                .Where(l => l.PdfY < sheetBot.PdfY &&
                            (l.Text.Contains("Номер", StringComparison.OrdinalIgnoreCase) ||
                             l.Text.Contains("Названиедетали", StringComparison.OrdinalIgnoreCase) ||
                             l.Text.Contains("PartNo", StringComparison.OrdinalIgnoreCase) ||
                             l.Text.Contains("PartName", StringComparison.OrdinalIgnoreCase) ||
                             l.Text.Contains("PartWeight", StringComparison.OrdinalIgnoreCase) ||
                             l.Text.Contains("Вес", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(l => l.PdfY)
                .FirstOrDefault();

            if (partsHeader.Text != null)
            {
                rectBottom = Math.Max(rectBottom, partsHeader.PdfY + 10.5);
            }

            double h = rectTop - rectBottom;
            if (h >= 60)
                return (rectBottom, h);
        }

        // 2. Страница «Общий список деталей» / «Total Cut List»: таблица проколов и весов под строкой TOTAL_USED_SHEET
        var summaryTop = lines.FirstOrDefault(l =>
            l.Text.Contains("Количествопроколов", StringComparison.OrdinalIgnoreCase) ||
            l.Text.Contains("TotalPiercing", StringComparison.OrdinalIgnoreCase));

        var summaryBot = lines.LastOrDefault(l =>
            l.Text.Contains("Веслиста", StringComparison.OrdinalIgnoreCase) ||
            l.Text.Contains("TotalSheetWeight", StringComparison.OrdinalIgnoreCase));

        if (summaryTop.Text != null && summaryBot.Text != null && summaryTop.PdfY > summaryBot.PdfY)
        {
            double rectTop = summaryTop.PdfY + 11.5;
            double naturalBot = summaryBot.PdfY - 7.5;
            // На странице общего списка внизу свободное место, поэтому можем выделить полноценную высоту ~128 pt
            double desiredBot = Math.Min(naturalBot, rectTop - 128.0);
            double rectBottom = Math.Max(28.0, desiredBot);
            double h = rectTop - rectBottom;
            if (h >= 60)
                return (rectBottom, h);
        }

        return null;
    }

    private static void DrawVedomostsStampTable(
        Page srcPage,
        PdfPageBuilder page,
        double pageWidth,
        double pageHeight,
        string orderNo,
        string product,
        string cncFileName,
        IReadOnlyList<string>? vedomostNames,
        PdfDocumentBuilder.AddedFont fontBold,
        PdfDocumentBuilder.AddedFont fontReg)
    {
        var region = FindMiddleTablesRegion(srcPage, pageHeight);
        if (region == null)
        {
            // Запасной вариант для нестандартных страниц без средних таблиц
            DrawTopProductBanner(page, pageWidth, pageHeight, orderNo, product, cncFileName, vedomostNames, fontBold, fontReg);
            return;
        }

        double regBottomY = region.Value.BottomY;
        double regHeight = region.Value.Height;

        // 1. Полностью закрашиваем белым две старые центральные таблицы
        page.SetStrokeColor(255, 255, 255);
        page.SetTextAndFillColor(255, 255, 255);
        page.DrawRectangle(new PdfPoint(5.0, regBottomY), pageWidth - 10.0, regHeight, 0, fill: true);

        // 2. Готовим список ведомостей
        var rawItems = (vedomostNames != null && vedomostNames.Count > 0)
            ? vedomostNames.Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
            : (product ?? "").Split(new[] { " / " }, StringSplitOptions.RemoveEmptyEntries).ToList();

        var cleanItems = rawItems
            .Select(CleanItemName)
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Если ведомостей больше 18, группируем однотипные по общему префиксу, чтобы все гарантированно поместились
        List<string> displayRows;
        if (cleanItems.Count <= 18)
        {
            displayRows = cleanItems.Count > 0 ? cleanItems : new List<string> { "Ведомость не указана" };
        }
        else
        {
            var grouped = GroupItemsByCommonPrefix(cleanItems);
            displayRows = grouped.Select(g => FormatGroupToString(g, 0)).ToList();
            if (displayRows.Count > 18)
                displayRows = grouped.Select(g => FormatGroupToString(g, 1)).ToList();
        }

        int n = displayRows.Count;
        int cols = n <= 6 ? 1 : (n <= 18 ? 2 : 3);
        int rowsPerCol = Math.Max(1, (int)Math.Ceiling((double)n / cols));

        // 3. Геометрия нашей таблицы (в точности по ширине основных таблиц листа)
        double tableX = 8.2;
        double tableW = pageWidth - 16.4;
        double maxTableH = Math.Max(64.0, regHeight - 2.0);

        double topBarH = 18.0;
        double subBarH = 12.5;
        double maxBodyH = Math.Max(30.0, maxTableH - topBarH - subBarH);

        double preferredRowH = rowsPerCol switch
        {
            1 => 19.0,
            2 => 17.5,
            3 => 16.5,
            4 => 15.5,
            5 => 14.5,
            _ => 13.5
        };
        double rowH = Math.Min(preferredRowH, maxBodyH / rowsPerCol);
        double bodyH = rowsPerCol * rowH;
        double actualTableH = topBarH + subBarH + bodyH;

        // Центрируем таблицу по вертикали в освободившемся пространстве
        double tableY = regBottomY + Math.Max(0, (regHeight - actualTableH) / 2.0);
        double topBarY = tableY + bodyH + subBarH;
        double subBarY = tableY + bodyH;

        // 4. ВЕРХНЯЯ ШАПКА ТАБЛИЦЫ: Заказ | Изделие | УП листа
        string orderText = !string.IsNullOrWhiteSpace(orderNo) ? $"Заказ № {orderNo}" : "Без заказа";
        string upText = !string.IsNullOrWhiteSpace(cncFileName) ? $"УП: {cncFileName}" : "УП: —";

        double orderColW = Math.Max(92.0, MeasureStringWidth(page, orderText, 9.0, fontBold) + 18.0);
        double upColW = Math.Max(125.0, MeasureStringWidth(page, upText, 9.0, fontBold) + 20.0);
        if (orderColW + upColW > tableW - 140)
        {
            upColW = Math.Min(upColW, tableW * 0.38);
            orderColW = Math.Min(orderColW, tableW * 0.22);
        }
        double prodColW = tableW - orderColW - upColW;

        // Фон верхней шапки
        page.SetStrokeColor(45, 52, 60);
        page.SetTextAndFillColor(218, 223, 229);
        page.DrawRectangle(new PdfPoint(tableX, topBarY), tableW, topBarH, 0.7, fill: true);

        // Выделенная ячейка УП справа
        double upCellX = tableX + orderColW + prodColW;
        page.SetStrokeColor(45, 52, 60);
        page.SetTextAndFillColor(212, 244, 232);
        page.DrawRectangle(new PdfPoint(upCellX, topBarY), upColW, topBarH, 0.7, fill: true);

        // Разделитель между Заказом и Изделием
        page.SetStrokeColor(45, 52, 60);
        page.DrawLine(new PdfPoint(tableX + orderColW, topBarY), new PdfPoint(tableX + orderColW, topBarY + topBarH), 0.7);

        double topTextBaseY = topBarY + (topBarH - 9.0) / 2.0 + 1.2;

        // Текст Заказа
        page.SetTextAndFillColor(15, 23, 42);
        double orderTextW = MeasureStringWidth(page, orderText, 9.0, fontBold);
        double orderTextX = tableX + Math.Max(6.0, (orderColW - orderTextW) / 2.0);
        page.AddText(orderText, 9.0, new PdfPoint(orderTextX, topTextBaseY), fontBold);

        // Текст Изделия (с умной группировкой номеров котлов/изделий, чтобы все зав. № были видны)
        string prodSummary = FormatProductSummary(product);
        var (fittedProd, prodFontSize) = FitTextPreservingEnd(page, prodSummary, prodColW - 14.0, 8.8, 6.6, fontBold);
        double prodBaseY = topBarY + (topBarH - prodFontSize) / 2.0 + 1.1;
        page.SetTextAndFillColor(15, 23, 42);
        page.AddText(fittedProd, prodFontSize, new PdfPoint(tableX + orderColW + 7.0, prodBaseY), fontBold);

        // Текст УП
        var (fittedUp, upFontSize) = FitTextPreservingEnd(page, upText, upColW - 12.0, 9.0, 6.8, fontBold);
        double upTextW = MeasureStringWidth(page, fittedUp, upFontSize, fontBold);
        double upTextX = upCellX + Math.Max(5.0, (upColW - upTextW) / 2.0);
        double upBaseY = topBarY + (topBarH - upFontSize) / 2.0 + 1.1;
        page.SetTextAndFillColor(6, 95, 70);
        page.AddText(fittedUp, upFontSize, new PdfPoint(upTextX, upBaseY), fontBold);

        // 5. ПОДЗАГОЛОВОК КОЛОНОК ТАБЛИЦЫ ВЕДОМОСТЕЙ
        page.SetStrokeColor(45, 52, 60);
        page.SetTextAndFillColor(238, 241, 245);
        page.DrawRectangle(new PdfPoint(tableX, subBarY), tableW, subBarH, 0.7, fill: true);

        double colW = tableW / cols;
        double numColW = 22.0;
        double subTextBaseY = subBarY + (subBarH - 7.5) / 2.0 + 1.0;

        for (int c = 0; c < cols; c++)
        {
            double cx = tableX + c * colW;
            if (c > 0)
            {
                page.SetStrokeColor(45, 52, 60);
                page.DrawLine(new PdfPoint(cx, subBarY), new PdfPoint(cx, subBarY + subBarH), 0.7);
            }
            page.SetStrokeColor(120, 130, 140);
            page.DrawLine(new PdfPoint(cx + numColW, subBarY), new PdfPoint(cx + numColW, subBarY + subBarH), 0.5);

            page.SetTextAndFillColor(30, 41, 59);
            string noHdr = "№";
            double noW = MeasureStringWidth(page, noHdr, 7.5, fontBold);
            page.AddText(noHdr, 7.5, new PdfPoint(cx + (numColW - noW) / 2.0, subTextBaseY), fontBold);

            string colTitle = c == 0
                ? $"Ведомость / узел раскроя (всего ведомостей: {cleanItems.Count})"
                : "Ведомость / узел раскроя";
            page.AddText(colTitle, 7.5, new PdfPoint(cx + numColW + 6.0, subTextBaseY), fontBold);
        }

        // 6. ТЕЛО ТАБЛИЦЫ ВЕДОМОСТЕЙ
        page.SetStrokeColor(45, 52, 60);
        page.SetTextAndFillColor(255, 255, 255);
        page.DrawRectangle(new PdfPoint(tableX, tableY), tableW, bodyH, 0.7, fill: true);

        // Зебра (лёгкая подсветка чётных строк для удобного чтения глазами по широкому листу)
        for (int r = 0; r < rowsPerCol; r++)
        {
            double ry = subBarY - (r + 1) * rowH;
            if (r % 2 == 1)
            {
                page.SetStrokeColor(248, 250, 252);
                page.SetTextAndFillColor(248, 250, 252);
                page.DrawRectangle(new PdfPoint(tableX + 0.5, ry + 0.3), tableW - 1.0, rowH - 0.6, 0, fill: true);
            }
            if (r > 0)
            {
                page.SetStrokeColor(180, 188, 198);
                page.DrawLine(new PdfPoint(tableX, ry + rowH), new PdfPoint(tableX + tableW, ry + rowH), 0.5);
            }
        }

        // Вертикальные линии сетки в теле таблицы
        for (int c = 0; c < cols; c++)
        {
            double cx = tableX + c * colW;
            if (c > 0)
            {
                page.SetStrokeColor(45, 52, 60);
                page.DrawLine(new PdfPoint(cx, tableY), new PdfPoint(cx, subBarY), 0.7);
            }
            page.SetStrokeColor(160, 170, 182);
            page.DrawLine(new PdfPoint(cx + numColW, tableY), new PdfPoint(cx + numColW, subBarY), 0.5);
        }

        // Повторно обводим внешнюю рамку тела таблицы, чтобы углы были идеально четкими
        page.SetStrokeColor(45, 52, 60);
        page.DrawRectangle(new PdfPoint(tableX, tableY), tableW, bodyH, 0.7, fill: false);

        double baseRowFontSize = rowsPerCol switch
        {
            <= 3 => 8.8,
            <= 5 => 8.2,
            <= 7 => 7.6,
            _ => 7.1
        };

        // Заполняем ячейки ведомостями (по колонкам сверху вниз)
        for (int idx = 0; idx < n; idx++)
        {
            int c = idx / rowsPerCol;
            int r = idx % rowsPerCol;
            if (c >= cols) break;

            double cx = tableX + c * colW;
            double ry = subBarY - (r + 1) * rowH;

            // Номер строки
            string numStr = (idx + 1).ToString();
            double numFont = Math.Min(8.0, baseRowFontSize);
            double numW = MeasureStringWidth(page, numStr, numFont, fontBold);
            double numBaseY = ry + (rowH - numFont) / 2.0 + 1.0;
            page.SetTextAndFillColor(71, 85, 105);
            page.AddText(numStr, numFont, new PdfPoint(cx + (numColW - numW) / 2.0, numBaseY), fontBold);

            // Название ведомости (с сохранением концовки с зав. №!)
            string rawVed = displayRows[idx];
            double availTextW = colW - numColW - 10.0;
            var (fittedVed, vedFont) = FitTextPreservingEnd(page, rawVed, availTextW, baseRowFontSize, 6.0, fontBold);
            double vedBaseY = ry + (rowH - vedFont) / 2.0 + 1.0;
            page.SetTextAndFillColor(15, 23, 42);
            page.AddText(fittedVed, vedFont, new PdfPoint(cx + numColW + 5.0, vedBaseY), fontBold);
        }
    }

    private static string FormatProductSummary(string? product)
    {
        var products = (product ?? "")
            .Split(new[] { " / " }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0 && !p.StartsWith("Раскрой (", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (products.Count == 0)
            return "Изделие: не указано";
        if (products.Count == 1)
            return $"Изделие: {products[0]}";

        var groups = GroupItemsByCommonPrefix(products);
        string groupedStr = string.Join(" / ", groups.Select(g => FormatGroupToString(g, 0)));
        return $"Изделия ({products.Count}): {groupedStr}";
    }

    /// <summary>
    /// Подбирает размер шрифта (от maxFontSize до minFontSize), чтобы строка целиком поместилась в ячейку.
    /// Если строка слишком длинная даже на minFontSize, сокращает середину описания,
    /// сохраняя шифр в начале и заводской номер / скобки в конце (например, "(КВ-Рм-4Т.А.Д №23)").
    /// </summary>
    private static (string Text, double FontSize) FitTextPreservingEnd(
        PdfPageBuilder page,
        string text,
        double maxWidth,
        double maxFontSize,
        double minFontSize,
        PdfDocumentBuilder.AddedFont font)
    {
        if (string.IsNullOrWhiteSpace(text) || maxWidth <= 10)
            return (text ?? "", maxFontSize);

        for (double fs = maxFontSize; fs >= minFontSize - 0.01; fs -= 0.25)
        {
            double f = Math.Max(minFontSize, fs);
            if (MeasureStringWidth(page, text, f, font) <= maxWidth)
                return (text, f);
        }

        // Если даже при minFontSize не помещается — сохраняем концовку (последние скобки с зав. № или последние 22 символа)
        double finalFs = minFontSize;
        int lastParen = text.LastIndexOf('(');
        string tail = (lastParen > 10 && text.Length - lastParen <= 34)
            ? " " + text.Substring(lastParen)
            : (text.Length > 24 ? text.Substring(text.Length - 20) : "");

        if (!string.IsNullOrEmpty(tail))
        {
            double tailW = MeasureStringWidth(page, "…" + tail, finalFs, font);
            if (tailW < maxWidth * 0.72)
            {
                int maxHeadLen = text.Length - tail.TrimStart().Length;
                for (int len = maxHeadLen - 1; len >= 6; len--)
                {
                    string candidate = text.Substring(0, len).TrimEnd() + "…" + tail;
                    if (MeasureStringWidth(page, candidate, finalFs, font) <= maxWidth)
                        return (candidate, finalFs);
                }
            }
        }

        return (TruncateToWidth(page, text, maxWidth, finalFs, font), finalFs);
    }

    private static void DrawTopProductBanner(
        PdfPageBuilder page,
        double pageWidth,
        double pageHeight,
        string orderNo,
        string product,
        string cncFileName,
        IReadOnlyList<string>? vedomostNames,
        PdfDocumentBuilder.AddedFont fontBold,
        PdfDocumentBuilder.AddedFont fontReg)
    {
        double boxX = 40;
        double boxW = Math.Max(320, pageWidth - 80);
        double availTextW = boxW - 16;

        // 1. Готовим список ведомостей (имена экселек)
        var items = (vedomostNames != null && vedomostNames.Count > 0)
            ? vedomostNames.Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
            : (product ?? "").Split(new[] { " / " }, StringSplitOptions.RemoveEmptyEntries).ToList();

        var cleanItems = items
            .Select(CleanItemName)
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 2. Формируем строки ведомостей с авто-подгонкой (1 или 2 строки)
        var (line2Text, line3Text) = BuildVedomostLines(page, cleanItems, availTextW, fontBold);
        bool hasLine3 = !string.IsNullOrWhiteSpace(line3Text);

        // 3. Рассчитываем высоту и координаты штампа
        double boxH = hasLine3 ? 43 : 34;
        double boxY = pageHeight - boxH - 6;

        double line1Y = hasLine3 ? boxY + 29 : boxY + 20;
        double line2Y = hasLine3 ? boxY + 17 : boxY + 7.5;
        double line3Y = hasLine3 ? boxY + 6 : boxY;
        double sepY = hasLine3 ? boxY + 26 : boxY + 16;

        // 4. Отрисовка фона
        // 4.1. Сплошной белый прямоугольник (полностью перекрывает старый штамп)
        page.SetStrokeColor(255, 255, 255);
        page.SetTextAndFillColor(255, 255, 255);
        page.DrawRectangle(new PdfPoint(boxX, boxY), boxW, boxH, 0, fill: true);

        // 4.2. Мягкая рамка карточки с легким фоном #F8FAFC
        page.SetStrokeColor(180, 185, 190);
        page.SetTextAndFillColor(248, 250, 252);
        page.DrawRectangle(new PdfPoint(boxX, boxY + 1), boxW, boxH - 1, 0.5, fill: true);

        // 4.3. Тонкий разделитель между шапкой (Заказ/УП) и ведомостями
        page.SetStrokeColor(220, 225, 230);
        page.DrawLine(new PdfPoint(boxX + 6, sepY), new PdfPoint(boxX + boxW - 6, sepY), 0.5);

        // 5. Строка 1: Заказ + Изделие (слева) и УП (справа)
        string orderPart = !string.IsNullOrWhiteSpace(orderNo) ? $"Заказ № {orderNo}" : "Без номера заказа";
        string upPart = !string.IsNullOrWhiteSpace(cncFileName) ? $"УП: {cncFileName}" : "";
        double upWidth = MeasureStringWidth(page, upPart, 9.0, fontBold);

        var products = (product ?? "")
            .Split(new[] { " / " }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0 && !p.StartsWith("Раскрой (", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();

        string prodDisplay = products.Count switch
        {
            0 => "",
            1 => $"Изделие: {products[0]}",
            2 => $"Изделия: {products[0]} / {products[1]}",
            _ => $"Изделия ({products.Count} шт.): {products[0]} (+ ещё {products.Count - 1})"
        };

        string line1Left = !string.IsNullOrWhiteSpace(prodDisplay)
            ? $"{orderPart}   ·   {prodDisplay}"
            : orderPart;

        double maxLine1LeftW = boxW - 16 - (upWidth > 0 ? upWidth + 16 : 0);
        if (MeasureStringWidth(page, line1Left, 9.0, fontBold) > maxLine1LeftW)
            line1Left = TruncateToWidth(page, line1Left, maxLine1LeftW, 9.0, fontBold);

        page.SetTextAndFillColor(15, 23, 42); // slate 900
        page.AddText(line1Left, 9.0, new PdfPoint(boxX + 8, line1Y), fontBold);

        if (!string.IsNullOrWhiteSpace(upPart))
        {
            page.SetTextAndFillColor(14, 159, 110); // emerald teal
            page.AddText(upPart, 9.0, new PdfPoint(boxX + boxW - 8 - upWidth, line1Y), fontBold);
        }

        // 6. Строка 2: Список ведомостей (экселек)
        page.SetTextAndFillColor(30, 41, 59); // slate 800
        page.AddText(line2Text, 7.5, new PdfPoint(boxX + 8, line2Y), fontBold);

        // 7. Строка 3: Продолжение списка ведомостей (если не уместилось на 2-й строке)
        if (hasLine3 && !string.IsNullOrWhiteSpace(line3Text))
        {
            page.SetTextAndFillColor(51, 65, 85); // slate 700
            page.AddText(line3Text, 7.5, new PdfPoint(boxX + 8, line3Y), fontBold);
        }
    }

    private sealed class ItemGroup
    {
        public string Prefix { get; set; } = "";
        public List<string> OriginalItems { get; } = new();
        public List<string> Remainders { get; } = new();
        public bool IsGroup => OriginalItems.Count > 1 && !string.IsNullOrWhiteSpace(Prefix);
    }

    private static readonly char[] Delimiters = new[] { ' ', '.', '-', '–', '—', '_', '/', '\\', '(', ')', ',', ';', ':', '№' };

    private static (string Line2, string? Line3) BuildVedomostLines(
        PdfPageBuilder page,
        List<string> items,
        double maxLineWidth,
        PdfDocumentBuilder.AddedFont font)
    {
        if (items.Count == 0)
            return ("Ведомость не указана", null);

        if (items.Count == 1)
        {
            string one = "Ведомость: " + CleanItemName(items[0]);
            if (MeasureStringWidth(page, one, 7.5, font) > maxLineWidth)
                one = TruncateToWidth(page, one, maxLineWidth, 7.5, font);
            return (one, null);
        }

        var groups = GroupItemsByCommonPrefix(items);
        string prefix = $"Ведомости ({items.Count} шт.): ";

        // Пробуем 4 уровня сжатия:
        // Уровень 0: Полные имена
        // Уровень 1: Умеренное сокращение описания
        // Уровень 2: Компактные шифры чертежей (без .00.00) и 1 слово описания
        // Уровень 3: Только шифры / краткие номера
        for (int level = 0; level <= 3; level++)
        {
            var (success, l2, l3) = TryPackLines(groups, level, maxLineWidth, page, font, prefix);
            if (success)
                return (l2, l3);
        }

        // Если даже при максимальном сжатии не всё уместилось (15-20+ узлов)
        return FallbackPackLines(groups, maxLineWidth, page, font, prefix);
    }

    private static (bool Success, string Line2, string? Line3) TryPackLines(
        List<ItemGroup> groups,
        int level,
        double maxLineWidth,
        PdfPageBuilder page,
        PdfDocumentBuilder.AddedFont font,
        string headerPrefix)
    {
        // 1. Проверяем, помещается ли всё в одну строку
        var groupStrings = groups.Select(g => FormatGroupToString(g, level)).ToList();
        string singleLine = headerPrefix + string.Join("  ·  ", groupStrings);
        if (MeasureStringWidth(page, singleLine, 7.5, font) <= maxLineWidth)
            return (true, singleLine, null);

        // 2. Иначе распределяем по двум строкам (Line 2 и Line 3)
        var line2Parts = new List<string>();
        var line3Parts = new List<string>();

        double curW = MeasureStringWidth(page, headerPrefix, 7.5, font);
        int grpIdx = 0;

        // Заполняем Line 2
        while (grpIdx < groups.Count)
        {
            var g = groups[grpIdx];
            string sep = line2Parts.Count > 0 ? "  ·  " : "";

            if (!g.IsGroup)
            {
                string str = CompactDrawingRemainder(g.OriginalItems[0], level);
                double w = MeasureStringWidth(page, sep + str, 7.5, font);
                if (curW + w > maxLineWidth && line2Parts.Count > 0)
                    break;
                line2Parts.Add(sep + str);
                curW += w;
                grpIdx++;
                continue;
            }

            // Группа из нескольких элементов
            string fullGroupStr = FormatGroupToString(g, level);
            double fullGroupW = MeasureStringWidth(page, sep + fullGroupStr, 7.5, font);

            if (curW + fullGroupW <= maxLineWidth)
            {
                // Вся группа помещается на Line 2
                line2Parts.Add(sep + fullGroupStr);
                curW += fullGroupW;
                grpIdx++;
                continue;
            }

            // Вся группа не влезла. Пробуем перенести часть элементов группы на Line 3:
            // Например Line 2: БКМ.1У21 (rem1, rem2, rem3,
            //         Line 3: rem4, rem5, rem6)
            var rems = g.Remainders.Select(r => CompactDrawingRemainder(r, level)).ToList();
            string groupOpen = $"{sep}{g.Prefix} (";
            double openW = MeasureStringWidth(page, groupOpen, 7.5, font);
            double firstRemW = MeasureStringWidth(page, rems[0], 7.5, font);
            double commaW = MeasureStringWidth(page, ",", 7.5, font);

            if (curW + openW + firstRemW + commaW <= maxLineWidth)
            {
                var l2Rems = new List<string> { rems[0] };
                curW += openW + firstRemW;
                int rIdx = 1;
                while (rIdx < rems.Count)
                {
                    double rW = MeasureStringWidth(page, ", " + rems[rIdx], 7.5, font);
                    if (curW + rW + commaW > maxLineWidth)
                        break;
                    l2Rems.Add(rems[rIdx]);
                    curW += rW;
                    rIdx++;
                }

                line2Parts.Add(groupOpen + string.Join(", ", l2Rems) + ",");

                var l3Rems = rems.Skip(rIdx).ToList();
                string l3GroupRest = string.Join(", ", l3Rems) + ")";
                line3Parts.Add(l3GroupRest);
                grpIdx++;
                break; // Line 2 заполнена
            }
            else
            {
                // Если на Line 2 уже что-то есть, переносим всю группу на Line 3
                if (line2Parts.Count > 0)
                    break;
                line2Parts.Add(sep + fullGroupStr);
                grpIdx++;
                break;
            }
        }

        // Заполняем Line 3
        double curW3 = line3Parts.Count > 0 ? MeasureStringWidth(page, line3Parts[0], 7.5, font) : 0;
        if (curW3 > maxLineWidth)
            return (false, "", null);

        while (grpIdx < groups.Count)
        {
            var g = groups[grpIdx];
            string sep = line3Parts.Count > 0 ? "  ·  " : "";
            string str = FormatGroupToString(g, level);
            double w = MeasureStringWidth(page, sep + str, 7.5, font);

            if (curW3 + w > maxLineWidth && line3Parts.Count > 0)
                return (false, "", null); // Не уместилось на Line 3

            line3Parts.Add(sep + str);
            curW3 += w;
            grpIdx++;
        }

        string l2Final = headerPrefix + string.Join("", line2Parts);
        string l3Final = string.Join("", line3Parts);

        if (MeasureStringWidth(page, l2Final, 7.5, font) > maxLineWidth)
            return (false, "", null);
        if (MeasureStringWidth(page, l3Final, 7.5, font) > maxLineWidth)
            return (false, "", null);

        return (true, l2Final, l3Final);
    }

    private static (string Line2, string? Line3) FallbackPackLines(
        List<ItemGroup> groups,
        double maxLineWidth,
        PdfPageBuilder page,
        PdfDocumentBuilder.AddedFont font,
        string headerPrefix)
    {
        var line2Parts = new List<string>();
        var line3Parts = new List<string>();
        double curW = MeasureStringWidth(page, headerPrefix, 7.5, font);
        int grpIdx = 0;

        while (grpIdx < groups.Count)
        {
            var g = groups[grpIdx];
            string sep = line2Parts.Count > 0 ? "  ·  " : "";
            string str = FormatGroupToString(g, 3);
            double w = MeasureStringWidth(page, sep + str, 7.5, font);
            if (curW + w > maxLineWidth && line2Parts.Count > 0)
                break;
            line2Parts.Add(sep + str);
            curW += w;
            grpIdx++;
        }

        double curW3 = 0;
        int remainingGroups = groups.Count - grpIdx;
        while (grpIdx < groups.Count)
        {
            var g = groups[grpIdx];
            int remainingUnprinted = groups.Skip(grpIdx).Sum(x => x.OriginalItems.Count);
            string moreSuffix = remainingGroups > 1 ? $"  ·  (+ ещё {remainingUnprinted} шт.)" : "";
            string sep = line3Parts.Count > 0 ? "  ·  " : "";
            string str = FormatGroupToString(g, 3);
            double w = MeasureStringWidth(page, sep + str + moreSuffix, 7.5, font);

            if (curW3 + w > maxLineWidth && line3Parts.Count > 0)
            {
                line3Parts.Add($"  ·  (+ ещё {remainingUnprinted} шт.)");
                break;
            }

            line3Parts.Add(sep + str);
            curW3 += MeasureStringWidth(page, sep + str, 7.5, font);
            grpIdx++;
            remainingGroups--;
        }

        string l2 = headerPrefix + string.Join("", line2Parts);
        string l3 = string.Join("", line3Parts);

        if (MeasureStringWidth(page, l2, 7.5, font) > maxLineWidth)
            l2 = TruncateToWidth(page, l2, maxLineWidth, 7.5, font);
        if (MeasureStringWidth(page, l3, 7.5, font) > maxLineWidth)
            l3 = TruncateToWidth(page, l3, maxLineWidth, 7.5, font);

        return (l2, l3);
    }

    private static List<ItemGroup> GroupItemsByCommonPrefix(List<string> items)
    {
        if (items == null || items.Count == 0)
            return new List<ItemGroup>();

        if (items.Count == 1)
        {
            var single = new ItemGroup { Prefix = "" };
            single.OriginalItems.Add(items[0]);
            single.Remainders.Add(items[0]);
            return new List<ItemGroup> { single };
        }

        var remaining = new List<string>(items);
        var resultGroups = new List<ItemGroup>();

        while (remaining.Count > 0)
        {
            string bestPrefix = "";
            List<string> bestMatches = new();
            int bestScore = -1;

            for (int i = 0; i < remaining.Count; i++)
            {
                for (int j = i + 1; j < remaining.Count; j++)
                {
                    string cand = FindDelimiterCommonPrefix(remaining[i], remaining[j]);
                    if (string.IsNullOrWhiteSpace(cand) || cand.Length < 3)
                        continue;

                    var matches = remaining.Where(it => IsPrefixMatch(it, cand)).ToList();
                    if (matches.Count >= 2)
                    {
                        int score = (matches.Count - 1) * cand.Length;
                        if (score > bestScore || (score == bestScore && cand.Length > bestPrefix.Length))
                        {
                            bestScore = score;
                            bestPrefix = cand;
                            bestMatches = matches;
                        }
                    }
                }
            }

            if (bestMatches.Count >= 2 && !string.IsNullOrWhiteSpace(bestPrefix))
            {
                var grp = new ItemGroup { Prefix = bestPrefix };
                var orderedMatches = items.Where(it => bestMatches.Contains(it)).ToList();
                foreach (var match in orderedMatches)
                {
                    grp.OriginalItems.Add(match);
                    grp.Remainders.Add(ExtractRemainder(match, bestPrefix));
                    remaining.Remove(match);
                }
                resultGroups.Add(grp);
            }
            else
            {
                // Все оставшиеся элементы — одиночные
                foreach (var remItem in remaining)
                {
                    var standalone = new ItemGroup { Prefix = "" };
                    standalone.OriginalItems.Add(remItem);
                    standalone.Remainders.Add(remItem);
                    resultGroups.Add(standalone);
                }
                break;
            }
        }

        return resultGroups
            .OrderBy(g => items.IndexOf(g.OriginalItems[0]))
            .ToList();
    }

    private static string FindDelimiterCommonPrefix(string s1, string s2)
    {
        if (string.IsNullOrWhiteSpace(s1) || string.IsNullOrWhiteSpace(s2))
            return "";

        int minLen = Math.Min(s1.Length, s2.Length);
        int commonLen = 0;
        while (commonLen < minLen && char.ToUpperInvariant(s1[commonLen]) == char.ToUpperInvariant(s2[commonLen]))
        {
            commonLen++;
        }

        if (commonLen == 0) return "";

        string raw = s1.Substring(0, commonLen);

        if (commonLen < s1.Length || commonLen < s2.Length)
        {
            int lastDelim = -1;
            for (int i = raw.Length - 1; i >= 0; i--)
            {
                if (Delimiters.Contains(raw[i]))
                {
                    lastDelim = i;
                    break;
                }
                if (i > 0 && char.IsLetter(raw[i - 1]) && char.IsDigit(raw[i]))
                {
                    lastDelim = i - 1;
                    break;
                }
            }

            if (lastDelim < 0)
                return "";

            raw = raw.Substring(0, lastDelim + 1);
        }

        // Балансировка скобок: если '(' не закрыта, обрезаем до '('
        int openCount = 0;
        int closeCount = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '(') openCount++;
            else if (raw[i] == ')') closeCount++;
        }

        if (openCount > closeCount)
        {
            int lastOpen = raw.LastIndexOf('(');
            if (lastOpen >= 0)
                raw = raw.Substring(0, lastOpen);
        }

        raw = raw.TrimEnd(Delimiters).Trim();
        if (raw.Length < 3)
            return "";

        return raw;
    }

    private static bool IsPrefixMatch(string item, string prefix)
    {
        if (string.IsNullOrWhiteSpace(item) || string.IsNullOrWhiteSpace(prefix))
            return false;

        if (!item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        if (item.Length == prefix.Length)
            return true;

        char nextChar = item[prefix.Length];
        if (Delimiters.Contains(nextChar) || char.IsWhiteSpace(nextChar))
            return true;

        if (char.IsLetter(prefix[^1]) && char.IsDigit(nextChar))
            return true;

        return false;
    }

    private static string ExtractRemainder(string fullItem, string prefix)
    {
        if (string.IsNullOrWhiteSpace(fullItem)) return "";
        if (string.IsNullOrWhiteSpace(prefix)) return fullItem.Trim();

        string rem = fullItem.Trim();
        if (rem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            rem = rem.Substring(prefix.Length);
        }

        rem = rem.TrimStart(Delimiters).Trim();

        // Снимаем внешние скобки, если остаток целиком в них: например "(зав. №19)" -> "зав. №19"
        if (rem.StartsWith("(") && rem.EndsWith(")"))
        {
            int depth = 0;
            bool wrapsEntirely = true;
            for (int i = 0; i < rem.Length - 1; i++)
            {
                if (rem[i] == '(') depth++;
                else if (rem[i] == ')') depth--;
                if (depth == 0)
                {
                    wrapsEntirely = false;
                    break;
                }
            }
            if (wrapsEntirely)
            {
                rem = rem.Substring(1, rem.Length - 2).Trim();
            }
        }

        rem = rem.TrimEnd(Delimiters).Trim();
        return rem;
    }

    private static string FormatGroupToString(ItemGroup g, int level)
    {
        if (!g.IsGroup)
            return CompactDrawingRemainder(g.OriginalItems[0], level);

        var rems = g.Remainders.Select(r => CompactDrawingRemainder(r, level)).ToList();
        return $"{g.Prefix} ({string.Join(", ", rems)})";
    }

    private static string CompactDrawingRemainder(string rem, int level)
    {
        if (string.IsNullOrWhiteSpace(rem)) return "";
        if (level <= 0) return rem;

        var m = Regex.Match(rem, @"^([A-Za-zА-Яа-я0-9\.\-\(\)]+)\s*[\-\–\—\:]\s*(.+)$");
        if (m.Success)
        {
            string code = m.Groups[1].Value.Trim();
            string desc = m.Groups[2].Value.Trim();
            string compactCode = CompactDrawingCode(code, level);

            if (level == 1)
            {
                if (desc.Length > 20)
                {
                    int spaceIdx = desc.IndexOf(' ', 15);
                    desc = spaceIdx > 0 ? desc.Substring(0, spaceIdx) + "…" : desc.Substring(0, 18) + "…";
                }
                return $"{compactCode} - {desc}";
            }
            if (level == 2)
            {
                if (desc.Length > 12)
                {
                    int spaceIdx = desc.IndexOf(' ');
                    desc = spaceIdx > 0 ? desc.Substring(0, spaceIdx) : desc.Substring(0, 10);
                }
                return $"{compactCode} ({desc})";
            }
            return compactCode;
        }

        string s = CompactDrawingCode(rem, level);
        if (level == 1 && s.Length > 28) return s.Substring(0, 26) + "…";
        if (level == 2 && s.Length > 18) return s.Substring(0, 16) + "…";
        if (level == 3 && s.Length > 12) return s.Substring(0, 10) + "…";
        return s;
    }

    private static string CompactDrawingCode(string code, int level)
    {
        if (level < 2 || string.IsNullOrWhiteSpace(code)) return code;

        // 008.00.00.00(3) -> 008(3)
        var m1 = Regex.Match(code, @"^(\d{1,4})\.00\.00\.00(\(\d+\))?$");
        if (m1.Success) return m1.Groups[1].Value + m1.Groups[2].Value;

        // 002.02.00.00(3) -> 002.02(3)
        var m2 = Regex.Match(code, @"^(\d{1,4}\.\d{1,3})\.00\.00(\(\d+\))?$");
        if (m2.Success) return m2.Groups[1].Value + m2.Groups[2].Value;

        // 002.02.01.00 -> 002.02.01
        var m3 = Regex.Match(code, @"^(\d{1,4}\.\d{1,3}\.\d{1,3})\.00(\(\d+\))?$");
        if (m3.Success) return m3.Groups[1].Value + m3.Groups[2].Value;

        return code;
    }

    private static string CleanItemName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        s = Regex.Replace(s, @"\.(xlsx|xls|xlsm)$", "", RegexOptions.IgnoreCase).Trim();
        return s;
    }


    private static double MeasureStringWidth(PdfPageBuilder page, string text, double fontSize, PdfDocumentBuilder.AddedFont font)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        try
        {
            var measured = page.MeasureText(text, fontSize, new PdfPoint(0, 0), font);
            if (measured.Count > 0)
                return measured.Max(m => m.EndBaseLine.X) - measured.Min(m => m.StartBaseLine.X);
        }
        catch { }
        return text.Length * (fontSize * 0.54);
    }

    private static string TruncateToWidth(PdfPageBuilder page, string text, double maxWidth, double fontSize, PdfDocumentBuilder.AddedFont font)
    {
        if (MeasureStringWidth(page, text, fontSize, font) <= maxWidth)
            return text;

        string ellipsis = "…";
        double ellW = MeasureStringWidth(page, ellipsis, fontSize, font);
        for (int len = text.Length - 1; len >= 1; len--)
        {
            string sub = text.Substring(0, len);
            if (MeasureStringWidth(page, sub, fontSize, font) + ellW <= maxWidth)
                return sub + ellipsis;
        }
        return text;
    }

    private static bool ReplaceFileNameInHeaderTable(
        Page srcPage,
        PdfPageBuilder page,
        double pageWidth,
        double pageHeight,
        string cncFileName,
        PdfDocumentBuilder.AddedFont fontReg)
    {
        var topLetters = srcPage.Letters
            .Where(l => !string.IsNullOrWhiteSpace(l.Value) && l.StartBaseLine.Y > pageHeight - 130)
            .ToList();

        if (topLetters.Count == 0) return false;

        var lines = topLetters
            .GroupBy(l => Math.Round(l.StartBaseLine.Y / 2.0) * 2.0)
            .OrderByDescending(g => g.Key)
            .ToList();

        foreach (var lineGrp in lines)
        {
            var ordered = lineGrp.OrderBy(l => l.StartBaseLine.X).ToList();
            double? foundEndX = FindHeaderLabelEndX(ordered, "файла")
                             ?? FindHeaderLabelEndX(ordered, "FileName");
            if (foundEndX == null)
                continue;

            double labelEndX = foundEndX.Value;

            var valueLetters = ordered.Where(l => l.StartBaseLine.X > labelEndX + 3).ToList();
            double baseLineY = valueLetters.Count > 0
                ? valueLetters.Average(l => l.StartBaseLine.Y)
                : ordered.Average(l => l.StartBaseLine.Y);

            double cellLeftX = labelEndX + 14;
            double cellRightX = pageWidth - 10;
            if (valueLetters.Count > 0)
            {
                double valMinX = valueLetters.Min(l => l.StartBaseLine.X);
                cellLeftX = Math.Max(labelEndX + 4, Math.Min(cellLeftX, valMinX - 3));
            }

            double cellWidth = Math.Max(60, cellRightX - cellLeftX);

            page.SetStrokeColor(255, 255, 255);
            page.SetTextAndFillColor(255, 255, 255);
            page.DrawRectangle(new PdfPoint(cellLeftX, baseLineY - 2.8), cellWidth, 12.2, 0, fill: true);

            double fontSize = 8.5;
            double textWidth = 0;
            try
            {
                var measured = page.MeasureText(cncFileName, fontSize, new PdfPoint(0, 0), fontReg);
                if (measured.Count > 0)
                    textWidth = measured.Max(m => m.EndBaseLine.X) - measured.Min(m => m.StartBaseLine.X);
            }
            catch
            {
                textWidth = cncFileName.Length * 4.8;
            }

            double textX = cellLeftX + Math.Max(4, (cellWidth - textWidth) / 2.0);
            page.SetTextAndFillColor(0, 0, 0);
            page.AddText(cncFileName, fontSize, new PdfPoint(textX, baseLineY), fontReg);
            return true;
        }

        return false;
    }

    private static double? FindHeaderLabelEndX(List<Letter> ordered, string token)
    {
        if (ordered.Count < token.Length) return null;
        for (int i = 0; i <= ordered.Count - token.Length; i++)
        {
            string sub = string.Concat(ordered.Skip(i).Take(token.Length).Select(x => x.Value));
            if (string.Equals(sub, token, StringComparison.OrdinalIgnoreCase))
                return ordered[i + token.Length - 1].EndBaseLine.X;
        }
        return null;
    }

    private static void EnsureFontsLoaded()
    {
        if (_fontRegularBytes != null && _fontBoldBytes != null) return;
        try
        {
            string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            string regPath = Path.Combine(fontsDir, "arial.ttf");
            string boldPath = Path.Combine(fontsDir, "arialbd.ttf");

            if (!File.Exists(regPath)) regPath = Path.Combine(fontsDir, "segoeui.ttf");
            if (!File.Exists(boldPath)) boldPath = Path.Combine(fontsDir, "segoeuib.ttf");

            if (File.Exists(regPath)) _fontRegularBytes = File.ReadAllBytes(regPath);
            if (File.Exists(boldPath)) _fontBoldBytes = File.ReadAllBytes(boldPath);
            else _fontBoldBytes = _fontRegularBytes;
        }
        catch { }
    }
}
