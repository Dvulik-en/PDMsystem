using System;
using System.Collections.Generic;
using System.Globalization;
using Npgsql;

namespace BKMsystem.Services;

/// <summary>
/// Запросы к плану (PlannedTasks), используемые вкладкой ПДО для скрытия уже запланированных позиций
/// (как целых сборочных единиц, так и отдельных листов внутри сборочной единицы).
/// </summary>
public static class PlanQueryService
{
    public static string NormalizeThicknessKey(double thickness) =>
        Math.Round(thickness, 2).ToString("0.##", CultureInfo.InvariantCulture);

    public static string NormalizeThicknessKey(string? thicknessText)
    {
        if (string.IsNullOrWhiteSpace(thicknessText)) return "";
        if (double.TryParse(thicknessText.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double th) && th > 0)
            return NormalizeThicknessKey(th);
        return thicknessText.Trim();
    }

    public static HashSet<string> GetPlannedKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT OrderName, ProductName, UnitName, TargetThickness, TargetSteelGrade
                FROM PlannedTasks
                WHERE COALESCE(IsNormalPlan, 1) = 1;";
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    AddHierarchyKey(
                        keys,
                        r.IsDBNull(0) ? "" : r.GetString(0),
                        r.IsDBNull(1) ? "" : r.GetString(1),
                        r.IsDBNull(2) ? "" : r.GetString(2),
                        r.IsDBNull(3) ? null : r.GetDouble(3),
                        r.IsDBNull(4) ? "" : r.GetString(4));
                }
            }

            // Добавляем подтверждённые мастером узлы «вырезано без УП», чтобы они не возвращались в «Не запланировано»
            using var mcaCmd = conn.CreateCommand();
            mcaCmd.CommandText = @"
                SELECT OrderName, ProductName, UnitName, TargetThickness, TargetSteelGrade
                FROM manual_cut_approvals
                WHERE Status = 'Approved';";
            using (var rm = mcaCmd.ExecuteReader())
            {
                while (rm.Read())
                {
                    AddHierarchyKey(
                        keys,
                        rm.IsDBNull(0) ? "" : rm.GetString(0),
                        rm.IsDBNull(1) ? "" : rm.GetString(1),
                        rm.IsDBNull(2) ? "" : rm.GetString(2),
                        rm.IsDBNull(3) ? null : rm.GetDouble(3),
                        rm.IsDBNull(4) ? "" : rm.GetString(4));
                }
            }
        }
        catch
        {
            // оффлайн или таблицы ещё нет — не фильтруем
        }
        return keys;
    }

    public static HashSet<string> GetManualCutKeysByStatus(string status)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT OrderName, ProductName, UnitName, TargetThickness, TargetSteelGrade
                FROM manual_cut_approvals
                WHERE Status = @st;";
            cmd.Parameters.AddWithValue("@st", status);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                AddHierarchyKey(
                    keys,
                    r.IsDBNull(0) ? "" : r.GetString(0),
                    r.IsDBNull(1) ? "" : r.GetString(1),
                    r.IsDBNull(2) ? "" : r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetDouble(3),
                    r.IsDBNull(4) ? "" : r.GetString(4));
            }
        }
        catch { }
        return keys;
    }

    private static void AddHierarchyKey(
        HashSet<string> keys,
        string rawOrder, string rawProduct, string rawUnit,
        double? targetTh, string rawSteel)
    {
        string o = BomCodeNormalizer.CleanHierarchyKey(rawOrder);
        string p = BomCodeNormalizer.CleanHierarchyKey(rawProduct);
        string u = BomCodeNormalizer.CleanHierarchyKey(rawUnit);
        string targetSteel = (rawSteel ?? "").Trim();

        if (string.IsNullOrEmpty(o)) return;

        if (string.IsNullOrEmpty(p) || p.Equals("Все изделия", StringComparison.OrdinalIgnoreCase))
        {
            keys.Add($"{o}|*|");
        }
        else if (string.IsNullOrEmpty(u) || u.Equals("Весь узел", StringComparison.OrdinalIgnoreCase))
        {
            keys.Add($"{o}|{p}|*");
        }
        else if (targetTh.HasValue && targetTh.Value > 0)
        {
            string thKey = NormalizeThicknessKey(targetTh.Value);
            if (string.IsNullOrEmpty(targetSteel))
                keys.Add($"{o}|{p}|{u}|{thKey}|*");
            else
                keys.Add($"{o}|{p}|{u}|{thKey}|{targetSteel}");
        }
        else
        {
            keys.Add($"{o}|{p}|{u}");
        }
    }

    public static bool IsPlanned(HashSet<string> keys, string order, string? product = null, string? unit = null)
    {
        order = BomCodeNormalizer.CleanHierarchyKey(order);
        if (keys.Contains($"{order}|*|")) return true;
        if (product == null) return false;
        product = BomCodeNormalizer.CleanHierarchyKey(product);
        if (keys.Contains($"{order}|{product}|*")) return true;
        if (unit == null) return false;
        unit = BomCodeNormalizer.CleanHierarchyKey(unit);
        return keys.Contains($"{order}|{product}|{unit}");
    }

    public static bool IsSheetPlanned(HashSet<string> keys, string order, string product, string unit, string thicknessText, string? steelGrade)
    {
        if (IsPlanned(keys, order, product, unit)) return true;

        string o = BomCodeNormalizer.CleanHierarchyKey(order);
        string p = BomCodeNormalizer.CleanHierarchyKey(product);
        string u = BomCodeNormalizer.CleanHierarchyKey(unit);
        string thKey = NormalizeThicknessKey(thicknessText);
        if (string.IsNullOrEmpty(thKey)) return false;

        if (keys.Contains($"{o}|{p}|{u}|{thKey}|*")) return true;

        string st = (steelGrade ?? "").Trim();
        return !string.IsNullOrEmpty(st) && keys.Contains($"{o}|{p}|{u}|{thKey}|{st}");
    }
}
