using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using IxMilia.Dxf;
using IxMilia.Dxf.Entities;
using Microsoft.Data.Sqlite;
using BKMsystem.Models;

namespace BKMsystem.Services.AjanNest;

// ============================================================================
// 1. PROTOBUF / PROTOBUF-NET WIRE WRITER (совместим с AJANCAM V8.0 "PB")
// ============================================================================
internal sealed class PMsg
{
    private readonly MemoryStream _ms = new();

    public byte[] ToArray() => _ms.ToArray();
    public int Length => (int)_ms.Length;

    private void Raw(byte b) => _ms.WriteByte(b);

    private void VarintRaw(ulong v)
    {
        while (v >= 0x80)
        {
            Raw((byte)(v | 0x80));
            v >>= 7;
        }
        Raw((byte)v);
    }

    private void Tag(int field, int wire) => VarintRaw((ulong)((field << 3) | wire));

    public PMsg Int(int field, long value)
    {
        Tag(field, 0);
        VarintRaw(unchecked((ulong)value));
        return this;
    }

    public PMsg Double(int field, double value)
    {
        Tag(field, 1);
        byte[] b = BitConverter.GetBytes(value);
        _ms.Write(b, 0, 8);
        return this;
    }

    public PMsg DoubleNZ(int field, double value)
    {
        if (value == 0.0) return this;
        return Double(field, value);
    }

    public PMsg Bytes(int field, byte[] data)
    {
        Tag(field, 2);
        VarintRaw((ulong)data.Length);
        _ms.Write(data, 0, data.Length);
        return this;
    }

    public PMsg Str(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s ?? ""));
    public PMsg Empty(int field) => Bytes(field, Array.Empty<byte>());
    public PMsg Msg(int field, PMsg m) => Bytes(field, m.ToArray());
}

internal sealed class NetRefs
{
    private int _next = 1;
    private int _stringTypeKey = -1;
    private readonly Dictionary<string, int> _strings = new(StringComparer.Ordinal);

    public int Alloc() => _next++;

    public PMsg NewObj(Func<PMsg> payload)
    {
        int key = Alloc();
        PMsg body = payload();
        return new PMsg().Int(2, key).Msg(10, body);
    }

    public PMsg NewObj(Func<PMsg> payload, out int key)
    {
        key = Alloc();
        PMsg body = payload();
        return new PMsg().Int(2, key).Msg(10, body);
    }

    public static PMsg Ref(int key) => new PMsg().Int(1, key);
    public PMsg EmptyObj() => NewObj(() => new PMsg());
    public PMsg OneObj() => NewObj(() => new PMsg().Int(1, 1));

    public PMsg DynString(string s)
    {
        if (_strings.TryGetValue(s, out int existing))
            return Ref(existing);

        int objKey = Alloc();
        _strings[s] = objKey;
        PMsg m = new PMsg().Int(2, objKey);
        if (_stringTypeKey < 0)
        {
            _stringTypeKey = Alloc();
            m.Int(4, _stringTypeKey);
            m.Str(8, "System.String, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
        }
        else
        {
            m.Int(3, _stringTypeKey);
        }
        m.Str(10, s);
        return m;
    }
}

// ============================================================================
// 2. GEOMETRY & DXF READER (UTF-8/Win1251 + IxMilia.Dxf fallback)
// ============================================================================
internal readonly struct Pt
{
    public readonly double X;
    public readonly double Y;
    public Pt(double x, double y) { X = x; Y = y; }
    public double Dist(Pt o) { double dx = X - o.X, dy = Y - o.Y; return Math.Sqrt(dx * dx + dy * dy); }
}

internal sealed class Seg
{
    public Pt A, B, C;
    public bool IsArc;
    public bool Ccw;

    public static Seg Line(Pt a, Pt b) => new() { A = a, B = b };
    public static Seg Arc(Pt a, Pt b, Pt c, bool ccw) => new() { A = a, B = b, C = c, IsArc = true, Ccw = ccw };

    public double Radius => 0.5 * (A.Dist(C) + B.Dist(C));

    public double SweepRad
    {
        get
        {
            if (!IsArc) return 0.0;
            double r = Radius;
            if (r > 0.1 && A.Dist(B) < Math.Min(0.15, r * 0.08)) return 2.0 * Math.PI;
            double a0 = Math.Atan2(A.Y - C.Y, A.X - C.X);
            double a1 = Math.Atan2(B.Y - C.Y, B.X - C.X);
            double sw = Ccw ? a1 - a0 : a0 - a1;
            while (sw <= 1e-6) sw += 2.0 * Math.PI;
            if (sw > 2.0 * Math.PI) sw -= 2.0 * Math.PI;
            return sw;
        }
    }

    public Seg Transform(Func<Pt, Pt> f, bool mirror)
    {
        var s = new Seg { A = f(A), B = f(B), IsArc = IsArc, Ccw = mirror ? !Ccw : Ccw };
        if (IsArc) s.C = f(C);
        return s;
    }

    public IEnumerable<Pt> Sample()
    {
        yield return A;
        if (IsArc)
        {
            double r = A.Dist(C);
            double a0 = Math.Atan2(A.Y - C.Y, A.X - C.X);
            double sweep = SweepRad;
            const int n = 24;
            for (int i = 1; i < n; i++)
            {
                double a = a0 + (Ccw ? 1.0 : -1.0) * sweep * i / n;
                yield return new Pt(C.X + r * Math.Cos(a), C.Y + r * Math.Sin(a));
            }
        }
        yield return B;
    }
}

internal sealed class BBox
{
    public double MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue;
    public void Add(Pt p)
    {
        if (p.X < MinX) MinX = p.X;
        if (p.Y < MinY) MinY = p.Y;
        if (p.X > MaxX) MaxX = p.X;
        if (p.Y > MaxY) MaxY = p.Y;
    }
    public bool Valid => MaxX >= MinX;
    public double W => MaxX - MinX;
    public double H => MaxY - MinY;
    public double Area => Valid ? W * H : 0;
    public Pt Center => new((MinX + MaxX) / 2.0, (MinY + MaxY) / 2.0);
}

internal sealed class Contour
{
    public List<Seg> Segs = new();
    public bool Closed => Segs.Count > 0 && Segs[0].A.Dist(Segs[^1].B) < 0.15;

    public void CloseExact()
    {
        if (Segs.Count == 0) return;
        for (int i = 1; i < Segs.Count; i++)
        {
            if (Segs[i - 1].B.Dist(Segs[i].A) < 0.08)
                Segs[i].A = Segs[i - 1].B;
        }
        if (Segs[0].A.Dist(Segs[^1].B) < 0.15)
            Segs[^1].B = Segs[0].A;
    }

    public BBox Box()
    {
        var b = new BBox();
        foreach (var s in Segs)
            foreach (var p in s.Sample())
                b.Add(p);
        return b;
    }

    public static Contour Rectangle(double w, double h)
    {
        var c = new Contour();
        var p0 = new Pt(0, 0);
        var p1 = new Pt(w, 0);
        var p2 = new Pt(w, h);
        var p3 = new Pt(0, h);
        c.Segs.Add(Seg.Line(p0, p1));
        c.Segs.Add(Seg.Line(p1, p2));
        c.Segs.Add(Seg.Line(p2, p3));
        c.Segs.Add(Seg.Line(p3, p0));
        return c;
    }
}

internal static class AjanDxfReader
{
    private static readonly HashSet<string> SkipLayers = new(StringComparer.OrdinalIgnoreCase)
    {
        "PLOT", "DISPLAY", "BOM", "DEFPOINTS", "TEXT", "DIM", "DIMENSIONS"
    };

    private static readonly HashSet<string> ScribeLayers = new(StringComparer.OrdinalIgnoreCase)
    {
        "MARK", "SCRIBE"
    };

    public static (List<Contour> CutContours, List<Contour> ScribeContours) ReadWithScribes(string path)
    {
        var (cuts, scribes) = ReadTextDxf(path);
        if (cuts.Count == 0)
            (cuts, scribes) = ReadWithIxMiliaFallback(path);
        return (cuts, scribes);
    }

    public static List<Contour> Read(string path) => ReadWithScribes(path).CutContours;

    private static string ReadDxfTextAutoEncoding(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1251).GetString(bytes);
        }
    }

    private static (List<Contour> Cuts, List<Contour> Scribes) ReadTextDxf(string path)
    {
        string text = ReadDxfTextAutoEncoding(path);
        string[] raw = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var pairs = new List<KeyValuePair<int, string>>(raw.Length / 2);
        for (int i = 0; i + 1 < raw.Length; i += 2)
        {
            if (!int.TryParse(raw[i].Trim(), out int code))
            {
                i--;
                continue;
            }
            pairs.Add(new KeyValuePair<int, string>(code, raw[i + 1].Trim()));
        }

        var cutSegs = new List<Seg>();
        var scribeSegs = new List<Seg>();
        bool inEntities = false;
        int p = 0;
        while (p < pairs.Count)
        {
            var kv = pairs[p];
            if (kv.Key == 2 && kv.Value == "ENTITIES") { inEntities = true; p++; continue; }
            if (kv.Key == 0 && kv.Value == "ENDSEC") inEntities = false;
            if (!inEntities || kv.Key != 0) { p++; continue; }

            string type = kv.Value;
            int q = p + 1;
            while (q < pairs.Count && pairs[q].Key != 0) q++;
            var e = pairs.GetRange(p + 1, q - p - 1);
            string layer = Get(e, 8, "0");
            int color = (int)D(e, 62, 256);
            if (SkipLayers.Contains(layer)) { p = q; continue; }

            // В AJANCAM V8.0 примитивы с цветом 62 = 100 (или на слоях MARK/SCRIBE) — это линии маркировки/разметки
            bool isScribe = color == 100 || ScribeLayers.Contains(layer);
            var segs = isScribe ? scribeSegs : cutSegs;

            switch (type)
            {
                case "LINE":
                {
                    var pa = new Pt(D(e, 10), D(e, 20));
                    var pb = new Pt(D(e, 11), D(e, 21));
                    if (pa.Dist(pb) > 1e-6)
                        segs.Add(Seg.Line(pa, pb));
                    break;
                }
                case "ARC":
                {
                    var c = new Pt(D(e, 10), D(e, 20));
                    double r = D(e, 40), a0 = D(e, 50) * Math.PI / 180.0, a1 = D(e, 51) * Math.PI / 180.0;
                    bool flip = D(e, 230, 1) < 0;
                    if (flip) c = new Pt(-c.X, c.Y);
                    var pa = new Pt(c.X + r * Math.Cos(a0) * (flip ? -1 : 1), c.Y + r * Math.Sin(a0));
                    var pb = new Pt(c.X + r * Math.Cos(a1) * (flip ? -1 : 1), c.Y + r * Math.Sin(a1));
                    if (r > 1e-6)
                        segs.Add(Seg.Arc(pa, pb, c, !flip));
                    break;
                }
                case "CIRCLE":
                {
                    var c = new Pt(D(e, 10), D(e, 20));
                    double r = D(e, 40);
                    if (r > 1e-6)
                    {
                        var s0 = new Pt(c.X + r, c.Y);
                        var s1 = new Pt(c.X - r, c.Y);
                        segs.Add(Seg.Arc(s0, s1, c, true));
                        segs.Add(Seg.Arc(s1, s0, c, true));
                    }
                    break;
                }
                case "LWPOLYLINE":
                {
                    bool closed = (((int)D(e, 70)) & 1) == 1;
                    var pts = new List<Pt>();
                    var bul = new List<double>();
                    for (int k = 0; k < e.Count; k++)
                    {
                        if (e[k].Key == 10) { pts.Add(new Pt(N(e[k].Value), 0)); bul.Add(0); }
                        else if (e[k].Key == 20 && pts.Count > 0) pts[^1] = new Pt(pts[^1].X, N(e[k].Value));
                        else if (e[k].Key == 42 && bul.Count > 0) bul[^1] = N(e[k].Value);
                    }
                    AddPoly(segs, pts, bul, closed);
                    break;
                }
                case "POLYLINE":
                {
                    bool closed = (((int)D(e, 70)) & 1) == 1;
                    var pts = new List<Pt>();
                    var bul = new List<double>();
                    int r = q;
                    while (r < pairs.Count && pairs[r].Value == "VERTEX" && pairs[r].Key == 0)
                    {
                        int s = r + 1;
                        while (s < pairs.Count && pairs[s].Key != 0) s++;
                        var v = pairs.GetRange(r + 1, s - r - 1);
                        pts.Add(new Pt(D(v, 10), D(v, 20)));
                        bul.Add(D(v, 42));
                        r = s;
                    }
                    AddPoly(segs, pts, bul, closed);
                    q = r;
                    break;
                }
            }
            p = q;
        }

        return (Chain(cutSegs), Chain(scribeSegs));
    }

    private static (List<Contour> Cuts, List<Contour> Scribes) ReadWithIxMiliaFallback(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var dxf = DxfFile.Load(fs);
            var cutSegs = new List<Seg>();
            var scribeSegs = new List<Seg>();

            void CollectEntities(IEnumerable<DxfEntity> entities, double ox, double oy)
            {
                foreach (var ent in entities)
                {
                    if (!string.IsNullOrEmpty(ent.Layer) && SkipLayers.Contains(ent.Layer))
                        continue;

                    bool isScribe = ent.Color.RawValue == 100 || (!string.IsNullOrEmpty(ent.Layer) && ScribeLayers.Contains(ent.Layer));
                    var segs = isScribe ? scribeSegs : cutSegs;

                    switch (ent)
                    {
                        case DxfLine ln:
                        {
                            var pa = new Pt(ln.P1.X + ox, ln.P1.Y + oy);
                            var pb = new Pt(ln.P2.X + ox, ln.P2.Y + oy);
                            if (pa.Dist(pb) > 1e-6)
                                segs.Add(Seg.Line(pa, pb));
                            break;
                        }
                        case DxfArc arc:
                        {
                            var c = new Pt(arc.Center.X + ox, arc.Center.Y + oy);
                            double r = arc.Radius;
                            double a0 = arc.StartAngle * Math.PI / 180.0;
                            double a1 = arc.EndAngle * Math.PI / 180.0;
                            if (r > 1e-6)
                                segs.Add(Seg.Arc(
                                    new Pt(c.X + r * Math.Cos(a0), c.Y + r * Math.Sin(a0)),
                                    new Pt(c.X + r * Math.Cos(a1), c.Y + r * Math.Sin(a1)),
                                    c, true));
                            break;
                        }
                        case DxfCircle cir:
                        {
                            var c = new Pt(cir.Center.X + ox, cir.Center.Y + oy);
                            double r = cir.Radius;
                            if (r > 1e-6)
                            {
                                var s0 = new Pt(c.X + r, c.Y);
                                var s1 = new Pt(c.X - r, c.Y);
                                segs.Add(Seg.Arc(s0, s1, c, true));
                                segs.Add(Seg.Arc(s1, s0, c, true));
                            }
                            break;
                        }
                        case DxfLwPolyline lw:
                        {
                            var pts = lw.Vertices.Select(v => new Pt(v.X + ox, v.Y + oy)).ToList();
                            var bul = lw.Vertices.Select(v => v.Bulge).ToList();
                            AddPoly(segs, pts, bul, lw.IsClosed);
                            break;
                        }
                        case DxfPolyline pl:
                        {
                            var pts = pl.Vertices.Select(v => new Pt(v.Location.X + ox, v.Location.Y + oy)).ToList();
                            var bul = pl.Vertices.Select(v => v.Bulge).ToList();
                            AddPoly(segs, pts, bul, pl.IsClosed);
                            break;
                        }
                        case DxfInsert ins:
                        {
                            var blk = dxf.Blocks.FirstOrDefault(b => string.Equals(b.Name, ins.Name, StringComparison.OrdinalIgnoreCase));
                            if (blk != null)
                                CollectEntities(blk.Entities, ox + ins.Location.X, oy + ins.Location.Y);
                            break;
                        }
                    }
                }
            }

            CollectEntities(dxf.Entities, 0, 0);
            return (Chain(cutSegs), Chain(scribeSegs));
        }
        catch
        {
            return (new List<Contour>(), new List<Contour>());
        }
    }

    private static void AddPoly(List<Seg> segs, List<Pt> pts, List<double> bul, bool closed)
    {
        int n = pts.Count;
        if (n < 2) return;
        int m = closed ? n : n - 1;
        for (int i = 0; i < m; i++)
        {
            Pt a = pts[i], b = pts[(i + 1) % n];
            if (a.Dist(b) < 1e-6) continue;
            double bu = i < bul.Count ? bul[i] : 0;
            if (Math.Abs(bu) < 1e-9) { segs.Add(Seg.Line(a, b)); continue; }

            double theta = 4.0 * Math.Atan(bu);
            double chord = a.Dist(b);
            double r = chord / (2.0 * Math.Sin(Math.Abs(theta) / 2.0));
            var mid = new Pt((a.X + b.X) / 2.0, (a.Y + b.Y) / 2.0);
            double h = Math.Sqrt(Math.Max(0, r * r - chord * chord / 4.0));
            double ux = (b.X - a.X) / chord, uy = (b.Y - a.Y) / chord;
            double sgn = (bu > 0 ? 1 : -1) * (Math.Abs(theta) > Math.PI ? -1 : 1);
            var c = new Pt(mid.X - uy * h * sgn, mid.Y + ux * h * sgn);
            segs.Add(Seg.Arc(a, b, c, bu > 0));
        }
    }

    private static List<Contour> Chain(List<Seg> segs)
    {
        const double tol = 0.05;
        var res = new List<Contour>();
        var pool = new List<Seg>(segs.Where(s => s.IsArc || s.A.Dist(s.B) > 1e-6));
        while (pool.Count > 0)
        {
            var c = new Contour();
            c.Segs.Add(pool[0]);
            pool.RemoveAt(0);
            bool grown = true;
            while (grown && !c.Closed)
            {
                grown = false;
                Pt end = c.Segs[^1].B;
                for (int i = 0; i < pool.Count; i++)
                {
                    Seg s = pool[i];
                    if (s.A.Dist(end) < tol) { c.Segs.Add(s); pool.RemoveAt(i); grown = true; break; }
                    if (s.B.Dist(end) < tol) { c.Segs.Add(Reverse(s)); pool.RemoveAt(i); grown = true; break; }
                }
            }
            res.Add(c);
        }
        return res;
    }

    private static Seg Reverse(Seg s) => s.IsArc ? Seg.Arc(s.B, s.A, s.C, !s.Ccw) : Seg.Line(s.B, s.A);

    private static string Get(List<KeyValuePair<int, string>> e, int code, string def)
    {
        foreach (var kv in e) if (kv.Key == code) return kv.Value;
        return def;
    }

    private static double D(List<KeyValuePair<int, string>> e, int code, double def = 0)
    {
        foreach (var kv in e) if (kv.Key == code) return N(kv.Value);
        return def;
    }

    private static double N(string s)
    {
        double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d);
        return d;
    }
}

// ============================================================================
// 3. AJANCNC.db / AjanMaterials.txt CUT CHART RESOLVER
// ============================================================================
internal sealed class CutRow
{
    public int MaterialId;
    public string MaterialName = "";
    public int TypeId;
    public string TypeName = "";
    public int ThicknessId;
    public double Thickness;
    public double Offset;

    public double Amps
    {
        get
        {
            var m = Regex.Match(TypeName ?? "", @"^\s*(\d+(?:[.,]\d+)?)");
            return m.Success && double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double a) ? a : 0;
        }
    }

    public bool IsPlainType => Regex.IsMatch(TypeName ?? "", @"^\s*\d+\s*A\s*$", RegexOptions.IgnoreCase);
}

internal static class AjanMaterialDb
{
    private const string DefaultAjanDbPath = @"C:\Program Files (x86)\AJAN ELECTRONICS\AJANCAM V8.0\Data\AJANCNC.db";
    private static readonly object Sync = new();
    private static List<CutRow> _rows = new();
    private static bool _loaded;

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        { "ms", "MildSteel" }, { "mildsteel", "MildSteel" }, { "steel", "MildSteel" }, { "сталь", "Ст3" },
        { "ст3сп", "Ст3" }, { "ст3пс", "Ст3" }, { "ст3кп", "Ст3" }, { "st3", "Ст3" }, { "ст.3", "Ст3" },
        { "09g2s", "09Г2С" }, { "09г2с", "09Г2С" },
        { "ст20", "Сталь20" }, { "сталь20", "Сталь20" },
        { "ss", "StainlessSteel" }, { "нерж", "12Х18Н10Т" }, { "12х18н10т", "12Х18Н10Т" },
        { "al", "Aluminum" }, { "алюминий", "Aluminum" }
    };

    public static void EnsureLoaded()
    {
        lock (Sync)
        {
            if (_loaded && _rows.Count > 0) return;

            try
            {
                SQLitePCL.Batteries_V2.Init();
                if (File.Exists(DefaultAjanDbPath))
                {
                    _rows = LoadFromSqlite(DefaultAjanDbPath);
                }
            }
            catch
            {
                _rows = new List<CutRow>();
            }

            if (_rows.Count == 0)
            {
                string baseDir = AppContext.BaseDirectory;
                string[] candidateTxt =
                {
                    Path.Combine(baseDir, "Assets", "AjanMaterials.txt"),
                    Path.Combine(baseDir, "AjanMaterials.txt"),
                    Path.Combine(Environment.CurrentDirectory, "Assets", "AjanMaterials.txt")
                };

                foreach (var txt in candidateTxt)
                {
                    if (File.Exists(txt))
                    {
                        _rows = LoadFromText(txt);
                        if (_rows.Count > 0) break;
                    }
                }
            }

            _loaded = true;
        }
    }

    private static List<CutRow> LoadFromSqlite(string dbPath)
    {
        var list = new List<CutRow>();
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        };

        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT mm.MaterialId, mm.MaterialName, mt.MaterialTypeId, mt.MaterialTypeName, mth.MaterialThicknessId, mth.Thickness, mth.Offset
            FROM MaterialMaster mm
            JOIN MaterialType mt ON mt.MaterialId = mm.MaterialId
            JOIN MaterialThickness mth ON mth.MaterialId = mm.MaterialId AND mth.MaterialTypeId = mt.MaterialTypeId
            WHERE mm.MachineId = 1
            ORDER BY mm.MaterialId, mt.MaterialTypeId, mth.Thickness;";

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new CutRow
            {
                MaterialId = Convert.ToInt32(r.GetValue(0)),
                MaterialName = Convert.ToString(r.GetValue(1)) ?? "",
                TypeId = Convert.ToInt32(r.GetValue(2)),
                TypeName = Convert.ToString(r.GetValue(3)) ?? "",
                ThicknessId = Convert.ToInt32(r.GetValue(4)),
                Thickness = Convert.ToDouble(r.GetValue(5), CultureInfo.InvariantCulture),
                Offset = Convert.ToDouble(r.GetValue(6), CultureInfo.InvariantCulture)
            });
        }
        return list;
    }

    private static List<CutRow> LoadFromText(string path)
    {
        var list = new List<CutRow>();
        var rx = new Regex(@"^(\d+) \| (.*?) \| TypeId=(\d+) \((.*?)\) \| ThickId=(\d+) \| T=([\d.,]+) \| Kerf/Offset=([\d.,]+)");
        foreach (string l in File.ReadAllLines(path, Encoding.UTF8))
        {
            var m = rx.Match(l);
            if (!m.Success) continue;
            double.TryParse(m.Groups[6].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double th);
            double.TryParse(m.Groups[7].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double off);
            list.Add(new CutRow
            {
                MaterialId = int.Parse(m.Groups[1].Value),
                MaterialName = m.Groups[2].Value,
                TypeId = int.Parse(m.Groups[3].Value),
                TypeName = m.Groups[4].Value,
                ThicknessId = int.Parse(m.Groups[5].Value),
                Thickness = th,
                Offset = off
            });
        }
        return list;
    }

    private static string Norm(string? s)
    {
        string raw = (s ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            sb.Append(ch switch
            {
                'c' => 'с',
                't' => 'т',
                'x' => 'х',
                'h' => 'н',
                'g' => 'г',
                'o' => 'о',
                'a' => 'а',
                'e' => 'е',
                'p' => 'р',
                _ => ch
            });
        }
        return sb.ToString();
    }

    public static CutRow Resolve(string rawMaterial, double thickness)
    {
        EnsureLoaded();
        if (_rows.Count == 0)
        {
            return new CutRow
            {
                MaterialId = 42,
                MaterialName = "09Г2С",
                TypeId = 113,
                TypeName = "80A",
                ThicknessId = 492,
                Thickness = thickness > 0 ? thickness : 4.0,
                Offset = 1.4
            };
        }

        string cleanMaterial = Detail.ExtractAjanMaterialName(rawMaterial, thickness);
        string n = Norm(cleanMaterial);

        var cand = _rows.Where(r => Norm(r.MaterialName) == n).ToList();
        if (cand.Count == 0 && Aliases.TryGetValue(n, out string? alias))
            cand = _rows.Where(r => Norm(r.MaterialName) == Norm(alias)).ToList();
        if (cand.Count == 0 && n.Length >= 3)
            cand = _rows.Where(r => Norm(r.MaterialName).Contains(n) || n.Contains(Norm(r.MaterialName))).ToList();
        if (cand.Count == 0)
            cand = _rows.Where(r => r.MaterialName.Trim() == "Ст3").ToList();
        if (cand.Count == 0)
            cand = _rows.ToList();

        double targetAmps = thickness <= 1.8 ? 40 : (thickness <= 8.5 ? 80 : (thickness <= 18.5 ? 130 : 260));

        var byAmps = cand.Where(r => Math.Abs(r.Amps - targetAmps) < 0.5).ToList();
        if (byAmps.Count > 0 && byAmps.Any(r => Math.Abs(r.Thickness - thickness) < 0.25))
            cand = byAmps;

        return cand
            .OrderBy(r => Math.Round(Math.Abs(r.Thickness - thickness), 3))
            .ThenBy(r => r.IsPlainType ? 0 : 1)
            .ThenBy(r => Math.Abs(r.Amps - targetAmps))
            .First();
    }
}

// ============================================================================
// 4. NATIVE .SSH + .NEST BUILDER (неразложенные детали со счётчиком количества)
// ============================================================================
internal sealed class UnplacedPartDef
{
    public string Name = "";
    public string Path = "";
    public string Color = "#FF808080";
    public int RequestedQuantity = 1;
    public Contour PreviewOuter = new();
    public List<Contour> PreviewHoles = new();
    public List<Contour> PreviewScribes = new();
    public string PartId7 = "";
    public string PartId11 = "";
    public string OuterId11 = "";
}

internal sealed class UnplacedNestJob
{
    public string StockName = "";
    public CutRow Row = new();
    public double SheetX = 6000.0;
    public double SheetY = 1500.0;
    public double Margin = 6.0;
    public double Spacing = 6.0;
    public List<UnplacedPartDef> Parts = new();
}

internal static class AjanNestWriter
{
    private static readonly Random Rnd = new();

    private static string Id6()
    {
        byte[] b = new byte[4];
        lock (Rnd) Rnd.NextBytes(b);
        return Convert.ToBase64String(b)[..6];
    }

    public static string ColorFor(string s)
    {
        byte[] h = MD5.HashData(Encoding.UTF8.GetBytes("c" + (s ?? "")));
        return $"#FF{40 + h[0] % 200:X2}{40 + h[1] % 200:X2}{40 + h[2] % 200:X2}";
    }

    public static UnplacedPartDef CreatePartDef(string dxfPath, int quantity)
    {
        string partName = Path.GetFileNameWithoutExtension(dxfPath);
        var pd = new UnplacedPartDef
        {
            Name = partName,
            Path = Path.GetFullPath(dxfPath),
            Color = ColorFor(partName),
            RequestedQuantity = Math.Max(1, quantity)
        };

        var (rawCuts, rawScribes) = AjanDxfReader.ReadWithScribes(dxfPath);
        var contours = rawCuts
            .Where(c => c.Segs.Count > 0 && c.Box().Valid && (c.Box().W > 0.05 || c.Box().H > 0.05))
            .ToList();

        foreach (var dc in contours)
            dc.CloseExact();

        if (contours.Count == 0)
        {
            contours.Add(Contour.Rectangle(100, 100));
        }

        var sorted = contours.OrderByDescending(c => c.Box().Area).ToList();
        var outerBox = sorted[0].Box();
        Pt center = outerBox.Center;

        pd.PreviewOuter = ShiftContour(sorted[0], -center.X, -center.Y);
        for (int i = 1; i < sorted.Count; i++)
        {
            pd.PreviewHoles.Add(ShiftContour(sorted[i], -center.X, -center.Y));
        }

        foreach (var sc in rawScribes.Where(s => s.Segs.Count > 0 && s.Box().Valid))
        {
            pd.PreviewScribes.Add(ShiftContour(sc, -center.X, -center.Y));
        }

        return pd;
    }

    private static readonly Dictionary<char, string> TranslitMap = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d",
        ['е'] = "e", ['ё'] = "e", ['ж'] = "zh", ['з'] = "z", ['и'] = "i",
        ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n",
        ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t",
        ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts", ['ч'] = "ch",
        ['ш'] = "sh", ['щ'] = "shch", ['ъ'] = "", ['ы'] = "y", ['ь'] = "",
        ['э'] = "e", ['ю'] = "yu", ['я'] = "ya"
    };

    private static string ToAsciiSlug(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "sheet";

        var sb = new StringBuilder(input.Length);
        foreach (char ch in input.Normalize(NormalizationForm.FormC))
        {
            char lower = char.ToLowerInvariant(ch);
            if (TranslitMap.TryGetValue(lower, out string? mapped))
            {
                sb.Append(char.IsUpper(ch) && mapped.Length > 0
                    ? char.ToUpperInvariant(mapped[0]) + mapped[1..]
                    : mapped);
            }
            else if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
            }
            else if (ch is '_' or '-' or ' ' or '.' or ',')
            {
                sb.Append('_');
            }
        }

        string cleaned = Regex.Replace(sb.ToString(), "_+", "_").Trim('_', '-');
        return string.IsNullOrEmpty(cleaned) ? "sheet" : cleaned;
    }

    public static (string SshPath, string NestPath) Write(UnplacedNestJob job, string stockDir)
    {
        Directory.CreateDirectory(stockDir);

        string safeBaseName = ToAsciiSlug(job.StockName);
        string stock = safeBaseName;
        string sshPath = Path.Combine(stockDir, stock + ".ssh");
        int k = 1;
        while (File.Exists(sshPath))
        {
            stock = $"{safeBaseName}-{k}";
            sshPath = Path.Combine(stockDir, stock + ".ssh");
            k++;
        }
        stock = Path.GetFileNameWithoutExtension(sshPath);

        long ticks = DateTime.Now.Ticks;
        string nestName = ticks + ".nest";
        while (File.Exists(Path.Combine(stockDir, nestName)))
        {
            ticks++;
            nestName = ticks + ".nest";
        }
        string nestPath = Path.Combine(stockDir, nestName);

        byte[] nestBytes = BuildNest(job, nestPath);
        byte[] sshBytes = BuildSsh(job, stock, nestName);

        WritePb(nestPath, nestBytes);
        WritePb(sshPath, sshBytes);

        return (sshPath, nestPath);
    }

    private static void WritePb(string path, byte[] payload)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.WriteByte(0x50); // 'P'
        fs.WriteByte(0x42); // 'B'
        fs.Write(payload, 0, payload.Length);
    }

    private static string SanitizeFileName(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            s = s.Replace(c, '_');
        s = s.Trim();
        return string.IsNullOrEmpty(s) ? "NestJob" : s;
    }

    private static string Fmt(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    private const int PlasmaMachineId = 1;

    private static byte[] BuildSsh(UnplacedNestJob j, string stock, string nestName)
    {
        return new PMsg()
            .Int(1, -1)
            .Str(2, stock)
            .Int(3, j.Row.MaterialId)
            .Str(4, j.Row.MaterialName)
            .Int(5, j.Row.TypeId)
            .Str(6, j.Row.TypeName)
            .Int(7, j.Row.ThicknessId)
            .Double(8, j.Row.Thickness)
            .Double(9, j.SheetY)
            .Double(10, j.SheetX)
            .Int(11, 1)
            .Str(13, nestName)
            .Int(15, PlasmaMachineId)
            .Str(16, "Plasma")
            .ToArray();
    }

   private static byte[] BuildNest(UnplacedNestJob j, string nestPath)
    {
        var R = new NetRefs();
        var root = new PMsg()
            .Int(1, -1)
            .Double(2, j.Spacing)
            .Int(3, 1)
            .Str(5, Guid.NewGuid().ToString("D"))
            .Str(6, nestPath);

        foreach (var pd in j.Parts)
        {
            pd.PartId7 = Id6();
            pd.PartId11 = Id6();
            pd.OuterId11 = Id6();
        }

        var placements = BuildCornerPlacements(j);
        const int layerKey = 1;

        // [7] Слой деталей на листе (PartsLayer, key = 1)
        PMsg layer = R.NewObj(() =>
        {
            PMsg l = new PMsg()
                .Str(1, Guid.NewGuid().ToString("D"));

            foreach (var pl in placements)
            {
                l.Msg(2, PlacedPartEntity(R, pl.Part, pl.OffsetX, pl.OffsetY, layerKey));
            }

            l.Int(3, 1).Int(4, 1).Empty(5).Int(6, 1).Int(8, 1).Int(9, 1);
            return new PMsg().Msg(201, l);
        }, out int actualLayerKey);

        if (actualLayerKey != layerKey)
            throw new InvalidOperationException("PartsLayer NetRefs key must equal 1.");

        root.Msg(7, layer);
        root.Msg(8, R.NewObj(() => new PMsg().Msg(201, new PMsg().Str(1, Guid.NewGuid().ToString("D")).Int(3, 1).Int(4, 1).Empty(5).Int(6, 1).Int(11, 2))));
        root.Msg(9, R.NewObj(() => new PMsg().Msg(201, new PMsg().Str(1, Guid.NewGuid().ToString("D")).Int(3, 1).Int(4, 1).Empty(5).Int(6, 1).Int(11, 3))));
        root.Msg(10, R.NewObj(() => new PMsg().Msg(201, new PMsg().Str(1, Guid.NewGuid().ToString("D")).Int(3, 1).Int(4, 1).Empty(5).Int(6, 1).Int(8, 1).Int(9, 1).Int(11, 6))));
        root.Msg(11, R.NewObj(() => new PMsg().Double(1, j.Margin).Double(2, j.Margin).Double(3, j.Margin).Double(4, j.Margin)));
        root.Msg(14, new PMsg().Str(1, $"{Fmt(j.SheetX)}:{Fmt(j.SheetY)}"));

        // [15] Список деталей раскроя
        foreach (var pd in j.Parts)
        {
            var cur = pd;
            int qty = Math.Max(1, cur.RequestedQuantity);
            int placedCount = placements.Count(p => ReferenceEquals(p.Part, cur));

            root.Msg(15, R.NewObj(() =>
            {
                var e = new PMsg();
                var s203 = new PMsg()
                    .Msg(1, PartEntity(R, cur, cur.PreviewOuter, cur.PreviewHoles, cur.PreviewScribes, Mode.Preview, false))
                    .Int(2, qty);
                e.Msg(203, s203);

                e.Int(2, placedCount > 0 ? 1 : 0)
                .Int(3, qty)
                .Int(4, placedCount)
                .Str(5, cur.Name)
                .Str(6, cur.Color)
                .Str(7, cur.Path);

                BBox tb = cur.PreviewOuter.Box();
                double tx = tb.Valid ? j.Margin - tb.MinX : 0.0;
                double ty = tb.Valid ? j.Margin - tb.MinY : 0.0;
                Contour tplOuter = ShiftContour(cur.PreviewOuter, tx, ty);
                var tplHoles = cur.PreviewHoles.Select(hc => ShiftContour(hc, tx, ty)).ToList();
                var tplScribes = cur.PreviewScribes.Select(sc => ShiftContour(sc, tx, ty)).ToList();

                e.Msg(9, PartEntity(R, cur, tplOuter, tplHoles, tplScribes, Mode.Template, true));
                return new PMsg().Msg(201, e);
            }));
        }

        root.Msg(16, R.OneObj());
        root.Empty(17);
        return root.ToArray();
    }

    private static Contour ShiftContour(Contour c, double dx, double dy)
    {
        var nc = new Contour();
        foreach (var s in c.Segs)
            nc.Segs.Add(s.Transform(p => new Pt(p.X + dx, p.Y + dy), false));
        return nc;
    }

    private enum Mode { Placed, Preview, Template }

    private static PMsg PartEntity(
        NetRefs R,
        UnplacedPartDef pd,
        Contour outer,
        List<Contour> holes,
        List<Contour> scribes,
        Mode mode,
        bool sharedIds,
        int layerRef = 0)
    {
        bool kerfed = mode != Mode.Preview;
        string camSuffix = Id6();
        return R.NewObj(() =>
        {
            int groupKey = 0;
            var p202 = new PMsg();
            p202.Msg(1, R.DynString(pd.Path));
            p202.Str(3, pd.Name).Int(4, 1).Empty(5).Str(8, pd.Color).Int(9, 1)
                .Int(12, -1).Int(13, -1).Int(14, -1)
                .Str(15, "CAM_" + camSuffix)
                .Int(17, -1);

            p202.Msg(19, R.NewObj(() =>
            {
                var g = new PMsg();
                var g203 = new PMsg();
                g203.Msg(1, ContourObj(R, outer, true, kerfed, sharedIds ? pd.OuterId11 : Id6()));
                foreach (var h in holes)
                    g203.Msg(2, ContourObj(R, h, false, kerfed, Id6()));
                foreach (var sc in scribes)
                    g203.Msg(3, ContourObj(R, sc, false, false, Id6()));
                g.Msg(203, g203);
                g.Int(3, -1).Msg(9, R.OneObj()).Int(10, 1);
                if (layerRef > 0)
                    g.Msg(11, NetRefs.Ref(layerRef));
                return g;
            }, out groupKey));

            var body = new PMsg().Msg(202, p202);
            body.Int(1, -1).Msg(2, NetRefs.Ref(groupKey)).Int(3, mode == Mode.Template ? 1 : 0);
            body.Str(7, sharedIds ? pd.PartId7 : Id6());
            if (kerfed) body.Msg(10, R.EmptyObj());
            body.Str(11, mode == Mode.Preview ? Id6() : pd.PartId11);
            body.Msg(12, R.EmptyObj());
            body.Int(22, 10);
            return body;
        });
    }

    private static PMsg Inf() => new PMsg().Double(1, double.PositiveInfinity).Double(2, double.PositiveInfinity);

    private static PMsg ContourObj(NetRefs R, Contour c, bool isOuter, bool kerfed, string id11)
    {
        return R.NewObj(() =>
        {
            var h = new PMsg();
            if (isOuter) h.Int(1, 1);
            h.Msg(6, new PMsg().Int(1, int.MinValue).Msg(2, Inf()).Msg(3, Inf()));
            h.Int(9, 1).Empty(10).Empty(11).Msg(12, Inf()).Int(13, -1);

            var body = new PMsg().Msg(204, h);
            body.Int(1, -1);
            body.Msg(2, R.NewObj(() =>
            {
                var list = new PMsg();
                foreach (var ent in Entities(R, c, kerfed))
                    list.Msg(1, ent);
                return new PMsg().Msg(205, list).Int(3, -1).Msg(9, R.OneObj()).Int(10, 1);
            }));
            body.Int(3, 1).Str(7, Id6());
            if (kerfed) body.Msg(10, R.EmptyObj());
            body.Str(11, id11).Msg(12, R.EmptyObj()).Int(22, 8);
            return body;
        });
    }

    private static PMsg P(Pt p) => new PMsg().DoubleNZ(1, p.X).DoubleNZ(2, p.Y);

    private static double Deg(Pt c, Pt p)
    {
        double a = Math.Atan2(p.Y - c.Y, p.X - c.X) * 180.0 / Math.PI;
        if (a < 0) a += 360.0;
        if (a >= 360.0) a -= 360.0;
        return a;
    }

    private static IEnumerable<PMsg> Entities(NetRefs R, Contour c, bool kerfed)
    {
        if (c.Closed) c.CloseExact();
        var res = new List<PMsg>();

        if (c.Segs.Count > 0 && c.Segs.All(s => s.IsArc))
        {
            Pt c0 = c.Segs[0].C;
            double r0 = c.Segs[0].Radius;
            if (r0 > 0.15 && c.Segs.All(s => s.C.Dist(c0) < 0.05 && Math.Abs(s.Radius - r0) < 0.05) && c.Closed)
            {
                double sweep = c.Segs.Sum(s => s.SweepRad);
                if (Math.Abs(sweep - 2.0 * Math.PI) < 0.08)
                {
                    res.Add(Entity(R, 203, kerfed, 1, () => new PMsg()
                        .Msg(204, new PMsg().Msg(1, P(c0)).Double(2, r0).Int(3, 1))
                        .Int(3, -1).Msg(9, R.OneObj()).Int(10, 1)));
                    return res;
                }
            }
        }

        foreach (var s in c.Segs)
        {
            if (!s.IsArc)
            {
                if (s.A.Dist(s.B) < 1e-6) continue;
                var segCopy = s;
                res.Add(Entity(R, 210, kerfed, 0, () => new PMsg()
                    .Msg(215, new PMsg().Msg(1, P(segCopy.A)).Msg(2, P(segCopy.B)))
                    .Int(3, -1).Msg(9, R.OneObj()).Int(10, 1)));
            }
            else
            {
                if (s.SweepRad >= 2.0 * Math.PI - 0.02 || s.A.Dist(s.B) < Math.Min(0.15, s.Radius * 0.08))
                {
                    var opp = new Pt(2.0 * s.C.X - s.A.X, 2.0 * s.C.Y - s.A.Y);
                    AddArcEntity(R, res, Seg.Arc(s.A, opp, s.C, s.Ccw), kerfed);
                    AddArcEntity(R, res, Seg.Arc(opp, s.A, s.C, s.Ccw), kerfed);
                }
                else
                {
                    AddArcEntity(R, res, s, kerfed);
                }
            }
        }

        return res;
    }

    private static void AddArcEntity(NetRefs R, List<PMsg> res, Seg s, bool kerfed)
    {
        Pt st = s.Ccw ? s.A : s.B;
        Pt en = s.Ccw ? s.B : s.A;
        double r = s.Radius;
        res.Add(Entity(R, 201, kerfed, 2, () => new PMsg()
            .Msg(202, new PMsg()
                .Double(1, r).Msg(2, P(s.C)).Msg(3, P(st)).Msg(4, P(en)).Int(5, 1)
                .Msg(6, new PMsg().Double(1, double.NaN).Double(2, double.NaN))
                .Msg(7, new PMsg().Double(1, double.NaN).Double(2, double.NaN))
                .Msg(8, new PMsg().Double(1, double.NaN).Double(2, double.NaN))
                .DoubleNZ(10, Deg(s.C, st)).DoubleNZ(11, Deg(s.C, en)))
            .Int(3, -1).Int(6, 1).Msg(9, R.OneObj()).Int(10, 1)));
    }

    private static PMsg Entity(NetRefs R, int subtype, bool kerfed, int enumType, Func<PMsg> geom)
    {
        return R.NewObj(() =>
        {
            var e = new PMsg().Empty(subtype).Int(1, -1);
            e.Msg(2, R.NewObj(geom));
            e.Int(3, kerfed ? 1 : 0).Str(7, Id6()).Int(9, 1);
            if (kerfed) e.Msg(10, R.EmptyObj());
            e.Str(11, Id6()).Msg(12, R.EmptyObj());
            if (enumType != 0) e.Int(22, enumType);
            return e;
        });
    }
    private sealed class CornerPlacement
    {
        public UnplacedPartDef Part = null!;
        public int PieceIndex;
        public double OffsetX;
        public double OffsetY;
        public double Width;
        public double Height;
    }

    private static List<CornerPlacement> BuildCornerPlacements(UnplacedNestJob job)
    {
        var placements = new List<CornerPlacement>();
        double cursorX = job.Margin;
        double cursorY = job.Margin;
        double rowHeight = 0.0;

        foreach (var pd in job.Parts)
        {
            int qty = Math.Max(1, pd.RequestedQuantity);
            BBox box = pd.PreviewOuter.Box();
            double w = box.Valid && box.W > 0.01 ? box.W : 100.0;
            double h = box.Valid && box.H > 0.01 ? box.H : 100.0;
            double minX = box.Valid ? box.MinX : 0.0;
            double minY = box.Valid ? box.MinY : 0.0;

            for (int i = 0; i < qty; i++)
            {
                if (cursorX + w > job.SheetX - job.Margin && cursorX > job.Margin)
                {
                    cursorX = job.Margin;
                    cursorY += rowHeight + job.Spacing;
                    rowHeight = 0.0;
                }

                placements.Add(new CornerPlacement
                {
                    Part = pd,
                    PieceIndex = i,
                    OffsetX = cursorX - minX,
                    OffsetY = cursorY - minY,
                    Width = w,
                    Height = h
                });

                cursorX += w + job.Spacing;
                if (h > rowHeight)
                    rowHeight = h;
            }
        }

        return placements;
    }

    private static PMsg PlacedPartEntity(
        NetRefs R,
        UnplacedPartDef pd,
        double dx,
        double dy,
        int layerKey)
    {
        Contour placedOuter = ShiftContour(pd.PreviewOuter, dx, dy);
        var placedHoles = pd.PreviewHoles.Select(hc => ShiftContour(hc, dx, dy)).ToList();
        var placedScribes = pd.PreviewScribes.Select(sc => ShiftContour(sc, dx, dy)).ToList();

        return PartEntity(R, pd, placedOuter, placedHoles, placedScribes, Mode.Placed, sharedIds: true, layerRef: layerKey);
    }
}