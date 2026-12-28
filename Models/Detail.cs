using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BKMsystem.Models;

public class Detail
{
    // Уникальный номер в базе
    public int Id { get; set; }

    // КД продукции (Номер чертежа детали)
    public string DrawingNumber { get; set; } = "";

    // Наименование детали
    public string Name { get; set; } = "";

    // Материал / Марка стали (например "Лист г/к 8мм,09Г2С")
    public string SteelGrade { get; set; } = "";

    // Размеры заготовки
    public string Dimensions { get; set; } = "";

    // Количество в узле
    public int Quantity { get; set; }

    // Тип детали: "Лист", "Плазма", "Труба", "Швеллер" и т.д.
    public string DetailType { get; set; } = "Лист";

    // Профиль / Сечение (например, "100х50х4" или "Труба 40х40")
    public string Profile { get; set; } = "";

    // Длина реза / заготовки (мм)
    public double Length { get; set; }

    // Трудоемкость плазменной резки по колонке Тпарт (в часах на всё количество строки)
    public double PlasmaTimeHours { get; set; }

    // Сборочная единица 1-го уровня внутри ведомости
    public string AssemblyName { get; set; } = "";

    private double? _thickness;

    // Толщина листа (мм). Не путает цифры из марок стали (09Г2С, Ст3, Сталь20, 12Х18Н10Т) с толщиной.
    public double Thickness
    {
        get => _thickness ?? ParseThickness(SteelGrade, Dimensions);
        set => _thickness = value > 0 ? value : null;
    }

    public static double ParseThickness(string? materialText, string? dimensionsText = null)
    {
        string mat = materialText ?? "";

        // 1. Явное указание "<число> мм" (например "Лист г/к 8мм,09Г2С", "Лист х/к 1,5 мм, Ст3")
        var mmMatch = Regex.Match(mat, @"(?<![А-Яа-яA-Za-z0-9])(\d+(?:[.,]\d+)?)\s*(?:мм|mm)(?![А-Яа-яA-Za-z])", RegexOptions.IgnoreCase);
        if (mmMatch.Success && TryParseDouble(mmMatch.Groups[1].Value, out double tMm) && tMm > 0 && tMm <= 200)
            return tMm;

        // 2. Запись вида "Лист чечевица 4", "Лист г/к 10", "Плита 20" (число отдельно от букв марки стали)
        var sheetMatch = Regex.Match(mat, @"(?:Лист|Плита)(?:\s+(?:г/к|х/к|гк|хк|чечевица|рифл[её]н[а-я]*|оцинк[а-я]*|нерж[а-я]*))*\s+(\d+(?:[.,]\d+)?)(?![А-Яа-яA-Za-z0-9])", RegexOptions.IgnoreCase);
        if (sheetMatch.Success && TryParseDouble(sheetMatch.Groups[1].Value, out double tSheet) && tSheet > 0 && tSheet <= 200)
            return tSheet;

        // 3. Обозначение s8 / S=8 / б8
        string combined = $"{mat} {dimensionsText}";
        var sMatch = Regex.Match(combined, @"(?<![А-Яа-яA-Za-z0-9])[sSбБ]\s*=?\s*(\d+(?:[.,]\d+)?)(?![А-Яа-яA-Za-z0-9])");
        if (sMatch.Success && TryParseDouble(sMatch.Groups[1].Value, out double tS) && tS > 0 && tS <= 200)
            return tS;

        // 4. Чистое число, переданное напрямую в SteelGrade/Thickness
        if (TryParseDouble(mat.Trim(), out double tDirect) && tDirect > 0 && tDirect <= 200)
            return tDirect;

        return 0;
    }

    /// <summary>
    /// Извлекает чистую марку материала для AJANCAM (например "Лист г/к 8мм,09Г2С" -> "09Г2С",
    /// "Лист чечевица 4мм,Ст3" -> "Лист чечевица 4").
    /// </summary>
    public static string ExtractAjanMaterialName(string? rawMaterial, double thickness = 0)
    {
        if (string.IsNullOrWhiteSpace(rawMaterial))
            return "Ст3";

        string s = rawMaterial.Trim();

        if (s.Contains("чечевиц", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("рифл", StringComparison.OrdinalIgnoreCase))
        {
            double t = thickness > 0 ? thickness : ParseThickness(s);
            if (Math.Abs(t - 3.0) < 0.3) return "Лист чечевица 3";
            if (Math.Abs(t - 4.0) < 0.3) return "Лист чечевица 4";
        }

        if (Regex.IsMatch(s, @"09\s*[ГG]\s*2\s*[СC]", RegexOptions.IgnoreCase))
            return "09Г2С";
        if (Regex.IsMatch(s, @"12\s*[ХX]\s*18\s*[НH]\s*10\s*[ТT]", RegexOptions.IgnoreCase))
            return "12Х18Н10Т";
        if (Regex.IsMatch(s, @"10\s*[ХX]\s*[СC]\s*[НH]\s*[ДD]", RegexOptions.IgnoreCase))
            return "10ХСНД";
        if (Regex.IsMatch(s, @"(?:Сталь|[СC][тT]\.?)\s*20\b", RegexOptions.IgnoreCase))
            return "Сталь20";
        if (Regex.IsMatch(s, @"(?:Сталь|[СC][тT]\.?)\s*[3З](?:сп|пс|кп)?\b", RegexOptions.IgnoreCase))
            return "Ст3";

        int commaIdx = s.LastIndexOf(',');
        if (commaIdx >= 0 && commaIdx + 1 < s.Length)
        {
            string tail = s[(commaIdx + 1)..].Trim();
            if (!string.IsNullOrEmpty(tail))
                return tail;
        }

        return s;
    }

    private static bool TryParseDouble(string raw, out double value)
    {
        return double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
