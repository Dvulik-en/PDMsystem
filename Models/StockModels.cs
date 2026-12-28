using System;
using System.Collections.Generic;
using System.Globalization;
using BKMsystem.ViewModels;

namespace BKMsystem.Models;

/// <summary>
/// Узел (вершина в мм) контура делового остатка.
/// </summary>
public class RemnantPointDto
{
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>
/// Ребро контура делового остатка (прямая линия или дуга с прогибом Bulge).
/// </summary>
public class RemnantEdgeDto
{
    public int FromIndex { get; set; }
    public int ToIndex { get; set; }

    /// <summary>0 — прямая линия; не 0 — дуга (стандартный DXF bulge = tan(angle / 4), напр. ±0.4142 для 90°).</summary>
    public double Bulge { get; set; }
}

public class RemnantGeometryPayload
{
    public List<RemnantPointDto> Points { get; set; } = new();
    public List<RemnantEdgeDto> Edges { get; set; } = new();
}

/// <summary>
/// Карточка делового остатка листового металла на складе.
/// </summary>
public class StockRemnantItem : ViewModelBase
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string SteelGrade { get; set; } = "09Г2С";
    public double ThicknessMm { get; set; } = 4.0;
    public int Quantity { get; set; } = 1;
    public string StorageLocation { get; set; } = "";
    public string SourceOrder { get; set; } = "";
    public string Status { get; set; } = "Доступен";
    public string Comment { get; set; } = "";
    public double BoundingWidthMm { get; set; }
    public double BoundingHeightMm { get; set; }
    public double AreaM2 { get; set; }
    public double WeightKg { get; set; }
    public string GeometryJson { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public string CreatedAt { get; set; } = "";

    public string TitleText => $"{Code} · s={ThicknessMm.ToString("0.##", CultureInfo.InvariantCulture)} мм · {SteelGrade}";
    public string DimensionsText => $"{BoundingWidthMm:0} × {BoundingHeightMm:0} мм  ({AreaM2:0.00} м² · {WeightKg:F1} кг/шт)";
    public string QuantityBadgeText => $"×{Quantity} шт.";
    public string LocationBadgeText => string.IsNullOrWhiteSpace(StorageLocation) ? "Место не указано" : $"📍 {StorageLocation}";

    public string StatusColor => Status switch
    {
        "В резерве" => "#FFB300",
        "Списан" => "#757575",
        _ => "#4CAF50"
    };
}
