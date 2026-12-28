using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BKMsystem.Models;
using BKMsystem.Services.AjanNest;

namespace BKMsystem.Services;

public class NestPartItem
{
    public string DxfPath { get; set; } = string.Empty;
    public string PartId { get; set; } = string.Empty;
    public int Quantity { get; set; } = 1;
}

public class NestGroupRequest
{
    public string StockName { get; set; } = "";
    public double Thickness { get; set; }
    public string SteelGrade { get; set; } = "";
    public string SheetFormat { get; set; } = "1500 x 6000 мм";
    public List<NestPartItem> Parts { get; set; } = new();
    public bool PlaceInCorner { get; set; } = true;
}

public class GeneratedNestProgram
{
    public string StockName { get; set; } = "";
    public string SshPath { get; set; } = "";
    public string NestPath { get; set; } = "";
    public string MaterialName { get; set; } = "";
    public string Amperage { get; set; } = "";
    public double Thickness { get; set; }
    public int UniquePartsCount { get; set; }
    public int TotalPiecesCount { get; set; }
    
}

public class NestGeneratorService
{
    public string GetAjanStockHoldingDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string targetDir = Path.Combine(localAppData, @"AJANCAM V8.0\SheetStockHolding");

        if (!Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        return targetDir;
    }

    /// <summary>
    /// Удаляет старые .ssh и .nest программы в корневой папке SheetStockHolding,
    /// чтобы перед формированием нового комплекта в списке AJANCAM не оставалось старых раскроев.
    /// </summary>
    public int ClearOldStockHoldingPrograms(string? overrideDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(overrideDir) ? GetAjanStockHoldingDirectory() : overrideDir;
        if (!Directory.Exists(dir))
            return 0;

        int deleted = 0;
        foreach (string pattern in new[] { "*.ssh", "*.nest" })
        {
            foreach (string file in Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch
                {
                    // Если файл в данный момент открыт в AJANCAM — пропускаем без падения
                }
            }
        }
        return deleted;
    }

    /// <summary>
    /// Очищает корневую папку SheetStockHolding и генерирует по одной паре (.ssh + .nest)
    /// на каждую группу толщины/материала с неразложенными на листе деталями и их количеством.
    /// </summary>
    public List<GeneratedNestProgram> GenerateUnplacedPrograms(
        IEnumerable<NestGroupRequest> groups,
        string? overrideDir = null,
        bool clearOldFirst = true)
    {
        string stockDir = string.IsNullOrWhiteSpace(overrideDir) ? GetAjanStockHoldingDirectory() : overrideDir;
        Directory.CreateDirectory(stockDir);

        if (clearOldFirst)
        {
            ClearOldStockHoldingPrograms(stockDir);
        }

        var generated = new List<GeneratedNestProgram>();

        foreach (var grp in groups)
        {
            var validParts = grp.Parts
                .Where(p => !string.IsNullOrWhiteSpace(p.DxfPath) && File.Exists(p.DxfPath))
                .ToList();

            if (validParts.Count == 0)
                continue;

            var cutRow = AjanMaterialDb.Resolve(grp.SteelGrade, grp.Thickness);
            var (sheetX, sheetY) = ParseSheetDimensions(grp.SheetFormat);

            string stockTitle = !string.IsNullOrWhiteSpace(grp.StockName)
                ? grp.StockName
                : $"{grp.Thickness.ToString("0.##", CultureInfo.InvariantCulture)}мм_{cutRow.MaterialName}";

            var job = new UnplacedNestJob
            {
                StockName = stockTitle,
                Row = cutRow,
                SheetX = sheetX,
                SheetY = sheetY,
                Margin = 6.0,
                Spacing = 6.0
            };

            foreach (var p in validParts)
            {
                job.Parts.Add(AjanNestWriter.CreatePartDef(p.DxfPath, p.Quantity));
            }

            var (sshPath, nestPath) = AjanNestWriter.Write(job, stockDir);
            generated.Add(new GeneratedNestProgram
            {
                StockName = Path.GetFileNameWithoutExtension(sshPath),
                SshPath = sshPath,
                NestPath = nestPath,
                MaterialName = cutRow.MaterialName,
                Amperage = cutRow.TypeName,
                Thickness = cutRow.Thickness,
                UniquePartsCount = validParts.Count,
                TotalPiecesCount = validParts.Sum(p => Math.Max(1, p.Quantity))
            });
        }

        return generated;
    }

    public static (double SheetX, double SheetY) ParseSheetDimensions(string? sheetFormat)
    {
        if (!string.IsNullOrWhiteSpace(sheetFormat))
        {
            var matches = Regex.Matches(sheetFormat, @"\d+(?:[.,]\d+)?");
            if (matches.Count >= 2 &&
                double.TryParse(matches[0].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d1) &&
                double.TryParse(matches[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d2) &&
                d1 >= 100 && d2 >= 100)
            {
                // В AJANCAM SheetX — длина листа по горизонтали (обычно 6000), SheetY — ширина/высота (обычно 1500 или 2000)
                return (Math.Max(d1, d2), Math.Min(d1, d2));
            }
        }
        return (6000.0, 1500.0);
    }
}
