using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Avalonia;

namespace BKMsystem.Services;

public class MpgSegment
{
    public Point From, To;
    public bool IsCut;
    public bool IsScribe;
    public bool IsArc;
    public double I, J;
    public double Sweep;
    public double Length;
}

public class MpgPathResult
{
    public List<MpgSegment> Segments { get; } = new();
    public double SheetW, SheetH;
    public double MinX = double.MaxValue, MinY = double.MaxValue;
    public double MaxX = double.MinValue, MaxY = double.MinValue;
    public void Extend(double x, double y)
    {
        MinX = Math.Min(MinX, x); MaxX = Math.Max(MaxX, x);
        MinY = Math.Min(MinY, y); MaxY = Math.Max(MaxY, y);
    }
}

/// <summary>
/// AJANCAM .MPG (ESSI, координаты в 0.1 мм):
///   3..4 — комментарий (в шапке Sheet / Origin),
///   5..6 — холостой подход к точке врезки,
///   7..8 — рез плазмой (ОТНОСИТЕЛЬНЫЕ шаги),
///   9..10 — маркировка (ОТНОСИТЕЛЬНЫЕ шаги).
/// Строка дуги содержит 4 числа и замыкающий знак '+' (CCW) или '-' (CW) без цифр после него.
/// Подход после "5" в разных файлах закодирован по-разному:
///   (А) все якоря абсолютные от Origin,
///   (Б) первый якорь абсолютный, дальше — инкременты (стандартный AJANCAM V8.0).
/// Парсер строит ОБЕ интерпретации и выбирает ту, где больше точек реза внутри листа
/// (при равенстве — инкрементальный ESSI).
/// </summary>
public static class AjanMpgParser
{
    private readonly struct RawMove
    {
        public readonly double[] Nums;
        public readonly char TrailingSign;
        public readonly bool IsScribe;
        public RawMove(double[] nums, char trailingSign, bool isScribe)
        {
            Nums = nums;
            TrailingSign = trailingSign;
            IsScribe = isScribe;
        }
    }

    private sealed class RawBlock
    {
        public List<Point> Anchors = new();
        public List<RawMove> Steps = new();
    }

    public static MpgPathResult Parse(string path)
    {
        double originX = 0, originY = 0, sheetW = 0, sheetH = 0;
        var blocks = new List<RawBlock>();
        RawBlock? cur = null;
        int mode = 0;
        bool inComment = false;

        foreach (var raw in File.ReadLines(path))
        {
            string t = raw.Trim();
            if (t.Length == 0) continue;

            if (t == "3")
            {
                inComment = true;
                continue;
            }
            if (t == "4")
            {
                inComment = false;
                continue;
            }

            if (inComment)
            {
                if (t.StartsWith("Sheet ", StringComparison.OrdinalIgnoreCase))
                {
                    var m = Regex.Match(t, @"Sheet\s+(\d+(?:[.,]\d+)?)[XxХх](\d+(?:[.,]\d+)?)");
                    if (m.Success) { sheetW = P(m.Groups[1].Value); sheetH = P(m.Groups[2].Value); }
                }
                else if (t.StartsWith("Origin ", StringComparison.OrdinalIgnoreCase))
                {
                    var p = t[7..].Split('|');
                    if (p.Length == 2) { originX = P(p[0]); originY = P(p[1]); }
                }
                continue;
            }

            if (t == "5")
            {
                mode = 5;
                cur = new RawBlock();
                blocks.Add(cur);
                continue;
            }
            if (t == "6") { mode = 0; continue; }
            if (t == "7") { mode = 7; cur ??= NewBlock(blocks); continue; }
            if (t == "9") { mode = 9; cur ??= NewBlock(blocks); continue; }
            if (t is "8" or "10") { mode = 0; cur = null; continue; }

            if (mode == 0 || !TryParseMove(t, out var nums, out char trailingSign))
                continue;

            if (mode == 5 && nums.Length >= 2)
            {
                cur ??= NewBlock(blocks);
                cur.Anchors.Add(new Point(nums[0], nums[1]));
            }
            else if (mode is 7 or 9)
            {
                cur ??= NewBlock(blocks);
                cur.Steps.Add(new RawMove(nums, trailingSign, isScribe: mode == 9));
            }
        }

        // Две интерпретации подхода: (А) все якоря абсолютные, (Б) первый абсолютный, дальше — инкременты
        var resA = Build(blocks, originX, originY, deltas: false);
        var resB = Build(blocks, originX, originY, deltas: true);
        resA.SheetW = resB.SheetW = sheetW;
        resA.SheetH = resB.SheetH = sheetH;

        double scoreA = InsideScore(resA, sheetW, sheetH);
        double scoreB = InsideScore(resB, sheetW, sheetH);
        var best = (Math.Abs(scoreB - scoreA) < 1e-6 || scoreB > scoreA) ? resB : resA;

        best.Extend(0, 0);
        if (best.SheetW > 0) best.Extend(best.SheetW, best.SheetH);
        return best;
    }

    private static bool TryParseMove(string line, out double[] nums, out char trailingSign)
    {
        var list = new List<double>(4);
        trailingSign = '\0';
        int p = 0;
        int len = line.Length;

        while (p < len)
        {
            char c = line[p];
            if (c is '+' or '-')
            {
                int q = p + 1;
                while (q < len && (char.IsDigit(line[q]) || line[q] is '.' or ',')) q++;
                if (q == p + 1)
                {
                    trailingSign = c;
                    p = q;
                    continue;
                }
                list.Add(P(line.Substring(p, q - p)) * 0.1); // 0.1 мм -> мм
                p = q;
            }
            else if (char.IsDigit(c))
            {
                int q = p;
                while (q < len && (char.IsDigit(line[q]) || line[q] is '.' or ',')) q++;
                list.Add(P(line.Substring(p, q - p)) * 0.1); // 0.1 мм -> мм
                p = q;
            }
            else
            {
                p++;
            }
        }

        nums = list.ToArray();
        return nums.Length >= 2;
    }

    private static RawBlock NewBlock(List<RawBlock> blocks)
    {
        var b = new RawBlock();
        blocks.Add(b);
        return b;
    }

    private static MpgPathResult Build(List<RawBlock> blocks, double ox, double oy, bool deltas)
    {
        var r = new MpgPathResult();
        var cur = new Point(ox, oy);
        bool firstAnchor = true;

        foreach (var b in blocks)
        {
            foreach (var anchor in b.Anchors)
            {
                // Первый подход всегда абсолютный от Origin (резак стартует из машинного нуля),
                // дальше — либо все абсолютные (режим А), либо инкременты (режим Б)
                Point target = (!deltas || firstAnchor)
                    ? new Point(ox + anchor.X, oy + anchor.Y)
                    : new Point(cur.X + anchor.X, cur.Y + anchor.Y);
                firstAnchor = false;

                if (Dist(cur, target) > 0.001)
                    AddLine(r, cur, target, cut: false, scribe: false);
                cur = target;
            }

            foreach (var step in b.Steps)
            {
                var nums = step.Nums;
                if (nums.Length == 2)
                {
                    var to = new Point(cur.X + nums[0], cur.Y + nums[1]);
                    if (Dist(cur, to) > 0.001) AddLine(r, cur, to, cut: true, scribe: step.IsScribe);
                    cur = to;
                }
                else if (nums.Length >= 4)
                {
                    double dx = nums[0], dy = nums[1], ci = nums[2], cj = nums[3];
                    // В ESSI AJANCAM замыкающий знак: '-' = по часовой (CW), '+' или отсутствует = против часовой (CCW)
                    bool ccw = step.TrailingSign != '-';

                    double r1 = Math.Sqrt(ci * ci + cj * cj);
                    double r2 = Math.Sqrt((dx - ci) * (dx - ci) + (dy - cj) * (dy - cj));
                    var to = new Point(cur.X + dx, cur.Y + dy);

                    if (r1 > 0.005 && (Math.Abs(r1 - r2) / r1 < 0.15 || Math.Abs(r1 - r2) < 0.25))
                    {
                        double sweep;
                        if (Dist(cur, to) < Math.Min(0.05, r1 * 0.02))
                        {
                            sweep = ccw ? 2 * Math.PI : -2 * Math.PI;
                        }
                        else
                        {
                            double a0 = Math.Atan2(-cj, -ci);
                            double a1 = Math.Atan2(dy - cj, dx - ci);
                            sweep = a1 - a0;
                            if (ccw) { if (sweep <= 1e-6) sweep += 2 * Math.PI; }
                            else     { if (sweep >= -1e-6) sweep -= 2 * Math.PI; }
                        }

                        var seg = new MpgSegment
                        {
                            From = cur, To = to, IsCut = true, IsScribe = step.IsScribe, IsArc = true,
                            I = ci, J = cj, Sweep = sweep, Length = Math.Abs(sweep) * r1
                        };
                        r.Segments.Add(seg);
                        for (int k = 0; k <= 24; k++)
                        {
                            var pt = Interpolate(seg, k / 24.0);
                            r.Extend(pt.X, pt.Y);
                        }
                    }
                    else if (Dist(cur, to) > 0.001)
                    {
                        AddLine(r, cur, to, cut: true, scribe: step.IsScribe);
                    }
                    cur = to;
                }
            }
        }
        return r;
    }

    /// <summary>Доля середин резовых сегментов, попадающих внутрь листа (с запасом 10%).</summary>
    private static double InsideScore(MpgPathResult r, double w, double h)
    {
        int cut = 0, inside = 0;
        double x0 = -0.1 * (w > 0 ? w : 1), y0 = -0.1 * (h > 0 ? h : 1);
        double x1 = w > 0 ? w * 1.1 : double.MaxValue;
        double y1 = h > 0 ? h * 1.1 : double.MaxValue;

        foreach (var s in r.Segments)
        {
            if (!s.IsCut) continue;
            cut++;
            double mx = (s.From.X + s.To.X) / 2, my = (s.From.Y + s.To.Y) / 2;
            if (mx >= x0 && mx <= x1 && my >= y0 && my <= y1) inside++;
        }
        return cut == 0 ? 0 : (double)inside / cut;
    }

    public static Point Interpolate(MpgSegment s, double t)
    {
        if (!s.IsArc)
            return new Point(s.From.X + (s.To.X - s.From.X) * t,
                             s.From.Y + (s.To.Y - s.From.Y) * t);
        double cx = s.From.X + s.I, cy = s.From.Y + s.J;
        double r = Math.Sqrt(s.I * s.I + s.J * s.J);
        double a0 = Math.Atan2(-s.J, -s.I);
        double a = a0 + s.Sweep * t;
        return new Point(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
    }

    private static void AddLine(MpgPathResult r, Point a, Point b, bool cut, bool scribe)
    {
        r.Segments.Add(new MpgSegment { From = a, To = b, IsCut = cut, IsScribe = scribe, Length = Dist(a, b) });
        r.Extend(a.X, a.Y); r.Extend(b.X, b.Y);
    }
    private static double Dist(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static double P(string s) =>
        double.TryParse(s.Replace(',', '.'), NumberStyles.Any,
            CultureInfo.InvariantCulture, out double v) ? v : 0;
}
