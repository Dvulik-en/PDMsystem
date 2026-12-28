using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BKMsystem.Models;
using IxMilia.Dxf;
using IxMilia.Dxf.Entities;
using Npgsql;

namespace BKMsystem.Services;

/// <summary>
/// Хранилище деловых остатков склада (PostgreSQL + локальный оффлайн-кэш + экспорт контура в DXF для AJANCAM).
/// </summary>
public class StockRepository
{
    private static bool _tableEnsured;
    private static readonly object _tableLock = new();

    public void EnsureTable()
    {
        lock (_tableLock)
        {
            if (_tableEnsured) return;
        }

        try
        {
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS stock_remnants (
                    Id BIGSERIAL PRIMARY KEY,
                    Code TEXT NOT NULL,
                    SteelGrade TEXT NOT NULL,
                    ThicknessMm DOUBLE PRECISION NOT NULL,
                    Quantity INTEGER NOT NULL DEFAULT 1,
                    StorageLocation TEXT,
                    SourceOrder TEXT,
                    Status TEXT NOT NULL DEFAULT 'Доступен',
                    Comment TEXT,
                    BoundingWidthMm DOUBLE PRECISION NOT NULL DEFAULT 0,
                    BoundingHeightMm DOUBLE PRECISION NOT NULL DEFAULT 0,
                    AreaM2 DOUBLE PRECISION NOT NULL DEFAULT 0,
                    WeightKg DOUBLE PRECISION NOT NULL DEFAULT 0,
                    GeometryJson TEXT NOT NULL,
                    CreatedBy TEXT,
                    CreatedAt TIMESTAMP DEFAULT now()
                );
                CREATE INDEX IF NOT EXISTS idx_stock_remnants_filter ON stock_remnants (Status, ThicknessMm, SteelGrade);

                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_stock_remnants') THEN
                        CREATE TRIGGER trg_notify_stock_remnants AFTER INSERT OR UPDATE OR DELETE ON stock_remnants
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                END $$;";
            cmd.ExecuteNonQuery();

            lock (_tableLock)
            {
                _tableEnsured = true;
            }
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
    }

    public string GenerateNextCode(double thicknessMm)
    {
        string prefix = $"ДО-{thicknessMm:0.##}-";
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(Id), 0) + 1 FROM stock_remnants;";
            long nextId = Convert.ToInt64(cmd.ExecuteScalar());
            return $"{prefix}{nextId:D4}";
        }
        catch
        {
            return $"{prefix}{DateTime.Now:HHmm}";
        }
    }

    public List<StockRemnantItem> GetAll()
    {
        var list = new List<StockRemnantItem>();
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT Id, Code, SteelGrade, ThicknessMm, Quantity, StorageLocation, SourceOrder,
                       Status, Comment, BoundingWidthMm, BoundingHeightMm, AreaM2, WeightKg,
                       GeometryJson, CreatedBy, TO_CHAR(CreatedAt, 'DD.MM.YYYY HH24:MI')
                FROM stock_remnants
                ORDER BY
                    CASE WHEN Status = 'Доступен' THEN 0 WHEN Status = 'В резерве' THEN 1 ELSE 2 END,
                    ThicknessMm, Id DESC;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new StockRemnantItem
                {
                    Id = Convert.ToInt32(r.GetValue(0)),
                    Code = r.IsDBNull(1) ? "" : r.GetString(1),
                    SteelGrade = r.IsDBNull(2) ? "" : r.GetString(2),
                    ThicknessMm = r.IsDBNull(3) ? 0 : r.GetDouble(3),
                    Quantity = r.IsDBNull(4) ? 1 : r.GetInt32(4),
                    StorageLocation = r.IsDBNull(5) ? "" : r.GetString(5),
                    SourceOrder = r.IsDBNull(6) ? "" : r.GetString(6),
                    Status = r.IsDBNull(7) ? "Доступен" : r.GetString(7),
                    Comment = r.IsDBNull(8) ? "" : r.GetString(8),
                    BoundingWidthMm = r.IsDBNull(9) ? 0 : r.GetDouble(9),
                    BoundingHeightMm = r.IsDBNull(10) ? 0 : r.GetDouble(10),
                    AreaM2 = r.IsDBNull(11) ? 0 : r.GetDouble(11),
                    WeightKg = r.IsDBNull(12) ? 0 : r.GetDouble(12),
                    GeometryJson = r.IsDBNull(13) ? "" : r.GetString(13),
                    CreatedBy = r.IsDBNull(14) ? "" : r.GetString(14),
                    CreatedAt = r.IsDBNull(15) ? "" : r.GetString(15)
                });
            }

            OfflineSyncService.SetOnline(true);
            _ = System.Threading.Tasks.Task.Run(() => OfflineSyncService.SaveSnapshot("stock_remnants", list));
            return list;
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            return OfflineSyncService.LoadSnapshot<List<StockRemnantItem>>("stock_remnants") ?? list;
        }
    }

    public int SaveOrUpdate(StockRemnantItem item)
    {
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();

            if (item.Id > 0)
            {
                cmd.CommandText = @"
                UPDATE stock_remnants
                SET Code = @code,
                    SteelGrade = @steel,
                    ThicknessMm = @th,
                    Quantity = @qty,
                    StorageLocation = @loc,
                    SourceOrder = @src,
                    Status = @status,
                    Comment = @comment,
                    BoundingWidthMm = @bw,
                    BoundingHeightMm = @bh,
                    AreaM2 = @area,
                    WeightKg = @weight,
                    GeometryJson = @geo
                WHERE Id = @id
                RETURNING Id;";
                cmd.Parameters.AddWithValue("@id", item.Id);
            }
            else
            {
                cmd.CommandText = @"
                INSERT INTO stock_remnants (
                    Code, SteelGrade, ThicknessMm, Quantity, StorageLocation, SourceOrder,
                    Status, Comment, BoundingWidthMm, BoundingHeightMm, AreaM2, WeightKg,
                    GeometryJson, CreatedBy
                )
                VALUES (
                    @code, @steel, @th, @qty, @loc, @src,
                    @status, @comment, @bw, @bh, @area, @weight,
                    @geo, @by
                )
                RETURNING Id;";
                cmd.Parameters.AddWithValue("@by", item.CreatedBy ?? "");
            }

            cmd.Parameters.AddWithValue("@code", string.IsNullOrWhiteSpace(item.Code) ? GenerateNextCode(item.ThicknessMm) : item.Code.Trim());
            cmd.Parameters.AddWithValue("@steel", item.SteelGrade?.Trim() ?? "09Г2С");
            cmd.Parameters.AddWithValue("@th", item.ThicknessMm);
            cmd.Parameters.AddWithValue("@qty", Math.Max(1, item.Quantity));
            cmd.Parameters.AddWithValue("@loc", item.StorageLocation?.Trim() ?? "");
            cmd.Parameters.AddWithValue("@src", item.SourceOrder?.Trim() ?? "");
            cmd.Parameters.AddWithValue("@status", string.IsNullOrWhiteSpace(item.Status) ? "Доступен" : item.Status);
            cmd.Parameters.AddWithValue("@comment", item.Comment?.Trim() ?? "");
            cmd.Parameters.AddWithValue("@bw", item.BoundingWidthMm);
            cmd.Parameters.AddWithValue("@bh", item.BoundingHeightMm);
            cmd.Parameters.AddWithValue("@area", item.AreaM2);
            cmd.Parameters.AddWithValue("@weight", item.WeightKg);
            cmd.Parameters.AddWithValue("@geo", item.GeometryJson ?? "");

            int savedId = Convert.ToInt32(cmd.ExecuteScalar());
            DatabaseService.NotifyDatabaseUpdated("stock_remnants");
            AuditLogService.Log("Склад", item.Id > 0 ? "Обновление остатка" : "Добавление остатка", $"{item.Code} · {item.ThicknessMm:0.#}мм {item.SteelGrade} · {item.WeightKg:F1} кг");
            return savedId;
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            return 0;
        }
    }

    public void UpdateStatus(int id, string status)
    {
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE stock_remnants SET Status = @s WHERE Id = @id;";
            cmd.Parameters.AddWithValue("@s", status);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
            DatabaseService.NotifyDatabaseUpdated("stock_remnants");
            AuditLogService.Log("Склад", "Смена статуса остатка", $"ID {id} → {status}");
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
    }

    public void Delete(int id)
    {
        try
        {
            EnsureTable();
            using var conn = new NpgsqlConnection(DatabaseService.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM stock_remnants WHERE Id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
            DatabaseService.NotifyDatabaseUpdated("stock_remnants");
            AuditLogService.Log("Склад", "Удаление остатка", $"ID {id}");
        }
        catch (Exception ex) when (DatabaseService.IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
    }

    /// <summary>
    /// Экспортирует контур делового остатка в стандартный .DXF (координаты в мм, ось Y вверх),
    /// чтобы технолог мог сразу подгрузить этот деловой лист в AJANCAM или любую другую CAM-систему.
    /// </summary>
    public static void ExportToDxf(RemnantGeometryPayload payload, string outputPath)
    {
        var dxf = new DxfFile();
        if (payload.Points.Count == 0 || payload.Edges.Count == 0)
        {
            dxf.Save(outputPath);
            return;
        }

        double minX = payload.Points.Min(p => p.X);
        double maxY = payload.Points.Max(p => p.Y);

        // Переводим из экранной системы (Y вниз) в чертёжную WCS (Y вверх, левый нижний угол в 0,0)
        DxfPoint ToDxfPoint(RemnantPointDto pt) => new(pt.X - minX, maxY - pt.Y, 0);

        foreach (var edge in payload.Edges)
        {
            if (edge.FromIndex < 0 || edge.FromIndex >= payload.Points.Count ||
                edge.ToIndex < 0 || edge.ToIndex >= payload.Points.Count)
                continue;

            var p1 = payload.Points[edge.FromIndex];
            var p2 = payload.Points[edge.ToIndex];

            if (Math.Abs(edge.Bulge) < 1e-6)
            {
                dxf.Entities.Add(new DxfLine(ToDxfPoint(p1), ToDxfPoint(p2)));
            }
            else
            {
                // LWPOLYLINE из 2 вершин с инверсией знака bulge (т.к. ось Y отражена)
                var verts = new List<DxfLwPolylineVertex>
                {
                    new() { X = p1.X - minX, Y = maxY - p1.Y, Bulge = -edge.Bulge },
                    new() { X = p2.X - minX, Y = maxY - p2.Y, Bulge = 0 }
                };
                var poly = new DxfLwPolyline(verts) { IsClosed = false };
                dxf.Entities.Add(poly);
            }
        }

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
        dxf.Save(fs);
    }

    public static string SerializeGeometry(RemnantGeometryPayload payload) =>
        JsonSerializer.Serialize(payload);

    public static RemnantGeometryPayload DeserializeGeometry(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new RemnantGeometryPayload();
        try
        {
            return JsonSerializer.Deserialize<RemnantGeometryPayload>(json) ?? new RemnantGeometryPayload();
        }
        catch
        {
            return new RemnantGeometryPayload();
        }
    }
}
