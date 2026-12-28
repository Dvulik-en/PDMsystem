using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace BKMsystem.Services;

/// <summary>
/// Нормализация конструкторских шифров КД, марок материалов и точное сопоставление с именами DXF-файлов
/// (перенесено и адаптировано из DxfOrganizer).
/// </summary>
public static class BomCodeNormalizer
{
    public static string NormalizeCleanCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string trimmed = raw.Trim();
        // Сохраняем префикс BKM. (латиница) / БКМ. (кириллица), чтобы 'B' в BKM не превращалась в кириллическую 'В' ("ВКМ.")
        bool isLatinBkm = Regex.IsMatch(trimmed, @"^B[KК][MМ]\.", RegexOptions.IgnoreCase);

        string s = ReplaceLookalikeChars(trimmed);
        if (isLatinBkm && s.StartsWith("ВКМ.", StringComparison.OrdinalIgnoreCase))
            s = "BKM." + s[4..];

        s = s.Replace(',', '.');

        s = Regex.Replace(s, @"\s*\.\s*", ".");
        s = Regex.Replace(s, @"\s*-\s*", "-");
        s = Regex.Replace(s, @"\.{2,}", ".");

        s = Regex.Replace(s, @"^КВ-РМ-", "КВ-Рм-", RegexOptions.IgnoreCase);

        // Унифицируем суффикс частей: "03ч1", ".03-ч1", "01-Ч2" -> "03-Ч1", "01-Ч2"
        s = Regex.Replace(s, @"(\.\d{2,3})[\.\-]?[чЧ](\d+)\b", "$1-Ч$2");

        // Унифицируем суффикс ТО: "00.00.ТО1", "00.00-ТО1", "00.00ТО1" -> "00.00ТО1"
        s = Regex.Replace(s, @"(\.\d{2})[\.\-]?[тТ][оО](\d+(?:-\d+)?)\b", "$1ТО$2");

        s = Regex.Replace(s, @"\s+", "");
        return s.Trim('.', ' ');
    }

    public static string NormalizeMaterial(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string s = raw.Trim(' ', '.', ',', ';', ':', '-', '_', '—', '|', '„', '‚');
        if (s == "—" || s == "-")
            return string.Empty;

        var m = Regex.Match(
            s,
            @"(?:[лЛтТ]ист|[иИ]ст|[лЛ]ат)\s*(?:[гГrRмМиИтТ]/[кКkK]|[иИмМ]к|гк)\s*(\d+(?:[\.,]\d+)?)\s*м\s*м[\s\.,]*[сСcC][тТtT][3Зз]",
            RegexOptions.IgnoreCase);
        if (m.Success)
        {
            string thick = m.Groups[1].Value.Replace('.', ',');
            return $"Лист г/к {thick}мм,Ст3";
        }

        s = Regex.Replace(s, @"[сСcC][тТtT][Зз3]", "Ст3");
        s = Regex.Replace(s, @"мм\s*[\.,]\s*", "мм,");
        return s;
    }

    /// <summary>
    /// Канонический ключ сборочной единицы (склеивает .А.Г. и .А.Д. для одного и того же узла котла).
    /// </summary>
    public static string GetCanonicalAssemblyKey(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return string.Empty;

        string norm = NormalizeCleanCode(code).ToUpperInvariant();
        norm = Regex.Replace(norm, @"^(КВ-РМ-\d+\.\d+Т\.А\.)[ГД]\.", "$1*.");
        return norm;
    }

    public static string ExtractNumericCore(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return string.Empty;

        string norm = NormalizeCleanCode(code);
        if (Regex.IsMatch(norm, @"^КВ-", RegexOptions.IgnoreCase))
            return string.Empty;

        var m = Regex.Match(
            norm,
            @"(\d{3}\.\d{2}\.\d{2}\.\d{2}\.\d{2}(?:(?:-Ч\d+)|(?:-\d{2,3})|(?:ТО\d+(?:-\d+)?))?)",
            RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    public static string[] GetCodeSearchVariants(string? code)
    {
        string clean = NormalizeCleanCode(code);
        if (string.IsNullOrEmpty(clean))
            return Array.Empty<string>();

        var variants = new List<string> { clean };

        // Кросс-транслитерация BKM.2U21 <-> БКМ.2У21 (в части ведомостей шифр набран латиницей BKM.2U21, а DXF на диске может быть кириллицей БКМ.2У21 и наоборот)
        if (clean.StartsWith("BKM.", StringComparison.OrdinalIgnoreCase))
        {
            string cyr = "БКМ." + Regex.Replace(clean[4..], @"(?<=\d)[Uu](?=\d)", "У");
            if (!variants.Contains(cyr, StringComparer.OrdinalIgnoreCase))
                variants.Add(cyr);
        }
        else if (clean.StartsWith("БКМ.", StringComparison.OrdinalIgnoreCase))
        {
            string lat = "BKM." + Regex.Replace(clean[4..], @"(?<=\d)[Уу](?=\d)", "U");
            if (!variants.Contains(lat, StringComparer.OrdinalIgnoreCase))
                variants.Add(lat);
        }

        // БКМ.1Д12.004-08 <-> БКМ.1.Д.12.004-08 (и 2У21 <-> 2.У.21 / BKM.2U21 <-> BKM.2.U.21)
        foreach (var v in variants.ToArray())
        {
            var bkmCompact = Regex.Match(v, @"^((?:БКМ|BKM)\.\d+)([А-ЯA-Z])(\d+\..*)$", RegexOptions.IgnoreCase);
            if (bkmCompact.Success)
            {
                string dotted = $"{bkmCompact.Groups[1].Value}.{bkmCompact.Groups[2].Value}.{bkmCompact.Groups[3].Value}";
                if (!variants.Contains(dotted, StringComparer.OrdinalIgnoreCase))
                    variants.Add(dotted);
            }
            else
            {
                var bkmDotted = Regex.Match(v, @"^((?:БКМ|BKM)\.\d+)\.([А-ЯA-Z])\.(\d+\..*)$", RegexOptions.IgnoreCase);
                if (bkmDotted.Success)
                {
                    string compact = $"{bkmDotted.Groups[1].Value}{bkmDotted.Groups[2].Value}{bkmDotted.Groups[3].Value}";
                    if (!variants.Contains(compact, StringComparer.OrdinalIgnoreCase))
                        variants.Add(compact);
                }
            }
        }

        return variants.ToArray();
    }

    /// <summary>
    /// Проверяет, соответствует ли имя DXF-файла (без расширения) искомому шифру детали,
    /// исключая ложные срабатывания на чужие исполнения (-01, -02, ТО1 и т.д.).
    /// </summary>
    public static bool IsMatchingDxfFileName(string? fileNameWithoutExt, string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(fileNameWithoutExt))
            return false;

        foreach (var variant in GetCodeSearchVariants(code))
        {
            if (IsMatchingNormalized(fileNameWithoutExt, variant))
                return true;
        }

        string cleanCode = NormalizeCleanCode(code);
        if (!string.Equals(code, cleanCode, StringComparison.OrdinalIgnoreCase) &&
            IsMatchingNormalized(fileNameWithoutExt, code))
        {
            return true;
        }

        string numericCore = ExtractNumericCore(cleanCode);
        if (!string.IsNullOrEmpty(numericCore) && numericCore.Length >= 14)
        {
            if (IsMatchingNormalized(fileNameWithoutExt, numericCore))
                return true;
        }

        return false;
    }

    public static string StripQuantitySuffix(string fileNameWithoutExt)
    {
        if (string.IsNullOrWhiteSpace(fileNameWithoutExt))
            return string.Empty;
        return Regex.Replace(fileNameWithoutExt, @"\s*\(\s*\d+[\.,]?\d*\s*шт\.?\s*\)\s*$", "", RegexOptions.IgnoreCase).Trim();
    }

    private static bool IsMatchingNormalized(string fileNameWithoutExt, string code)
    {
        string fileCodePart = ExtractFileCodePortion(fileNameWithoutExt);
        string fnClean = NormalizeCleanCode(fileCodePart).ToLowerInvariant();
        string fnFullRaw = NormalizeCleanCode(fileNameWithoutExt).ToLowerInvariant();
        string codeNorm = NormalizeCleanCode(code).ToLowerInvariant();

        return CheckSubstringMatch(fnClean, codeNorm) || CheckSubstringMatch(fnFullRaw, codeNorm);
    }

    private static string ExtractFileCodePortion(string fileNameWithoutExt)
    {
        int dashSpaceIdx = fileNameWithoutExt.IndexOf(" - ", StringComparison.Ordinal);
        if (dashSpaceIdx > 0)
            return fileNameWithoutExt[..dashSpaceIdx].Trim();
        return fileNameWithoutExt;
    }

    private static bool CheckSubstringMatch(string fnNorm, string codeNorm)
    {
        if (string.IsNullOrEmpty(fnNorm) || string.IsNullOrEmpty(codeNorm))
            return false;

        int pos = 0;
        while (true)
        {
            int idx = fnNorm.IndexOf(codeNorm, pos, StringComparison.Ordinal);
            if (idx == -1) return false;

            if (idx > 0 && char.IsLetterOrDigit(fnNorm[idx - 1]))
            {
                pos = idx + 1;
                continue;
            }

            int endIdx = idx + codeNorm.Length;
            if (endIdx == fnNorm.Length) return true;

            string rest = fnNorm[endIdx..];

            // Разрешаем суффикс составной части детали (-Ч1/-Ч2), если в ведомости деталь указана целиком
            if (!codeNorm.Contains("-ч") && Regex.IsMatch(rest, @"^[\.\-]?ч\d+(?![а-яa-z0-9])"))
                return true;

            // Защита от чужих исполнений (-01, -08, -28), чужих ТО (ТО1) и продолжений шифра (.01)
            if (Regex.IsMatch(rest, @"^[\.\-][а-яa-z0-9]"))
            {
                pos = idx + 1;
                continue;
            }

            if (char.IsLetterOrDigit(rest[0]))
            {
                pos = idx + 1;
                continue;
            }

            return true;
        }
    }

    /// <summary>
    /// Убирает визуальные префиксы ("Заказ:", "Продукция:", "Изделие:", "Узел:") и эмодзи,
    /// приводя ключ к чистому каноническому виду для хранения и сравнения в БД.
    /// </summary>
    public static string CleanHierarchyKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string s = raw.Trim();
        s = Regex.Replace(s, @"^[\p{So}\p{Cs}\uFE0F\u200D\s]+", "").Trim();

        string[] prefixes = { "Заказ:", "Продукция:", "Изделие:", "Ведомость:", "Узел:", "Сборка:", "Лист:" };
        bool stripped = true;
        while (stripped)
        {
            stripped = false;
            foreach (var p in prefixes)
            {
                if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                {
                    s = s[p.Length..].Trim();
                    s = Regex.Replace(s, @"^[\p{So}\p{Cs}\uFE0F\u200D\s]+", "").Trim();
                    stripped = true;
                }
            }
        }
        return s;
    }

    private static string ReplaceLookalikeChars(string input)
    {
        char[] chars = input.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = chars[i] switch
            {
                'A' or 'a' or 'Α' => 'А',
                'B' or 'Β' => 'В',
                'C' or 'c' => 'С',
                'E' or 'e' or 'Ε' => 'Е',
                'H' or 'Η' => 'Н',
                'K' or 'k' or 'Κ' => 'К',
                'M' or 'm' or 'Μ' => 'М',
                'O' or 'o' or 'Ο' => 'О',
                'P' or 'p' or 'Ρ' => 'Р',
                'T' or 't' or 'Τ' => 'Т',
                'X' or 'x' or 'Χ' => 'Х',
                'Γ' => 'Г',
                // Обе стороны сравнения (Excel и имя DXF) нормализуются одинаково, поэтому
                // оставшиеся латинские буквы (например 'U' в BKM.2U21) сравниваются корректно.
                _ => chars[i]
            };
        }
        return new string(chars);
    }
}
