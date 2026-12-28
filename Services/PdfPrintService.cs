using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig;

namespace BKMsystem.Services;

public sealed record PdfPrintJob(string DocumentName, byte[] PdfBytes, List<int> PageIndices);

/// <summary>
/// Нативный сервис печати PDF-документов через Windows Print Spooler + GDI (без сторонних программ).
/// Поддерживает выбор любого установленного принтера, печать произвольного набора выбранных страниц/листов,
/// автоповорот и автоподгонку под область печати.
/// </summary>
public static class PdfPrintService
{
    public static int GetPdfPageCount(byte[] pdfBytes)
    {
        if (pdfBytes == null || pdfBytes.Length == 0) return 0;
        try
        {
            using var doc = PdfDocument.Open(pdfBytes);
            return doc.NumberOfPages;
        }
        catch
        {
            return 0;
        }
    }

    public static int GetPdfPageCount(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return 0;
        try
        {
            using var doc = PdfDocument.Open(filePath);
            return doc.NumberOfPages;
        }
        catch
        {
            return 0;
        }
    }

    public static (List<string> Printers, string DefaultPrinter) GetInstalledPrinters()
    {
        var list = new List<string>();
        string defPrinter = GetDefaultPrinterName();

        try
        {
            uint flags = PRINTER_ENUM_LOCAL | PRINTER_ENUM_CONNECTIONS;
            EnumPrintersW(flags, null, 2, IntPtr.Zero, 0, out uint needed, out uint returned);
            if (needed > 0)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (EnumPrintersW(flags, null, 2, buffer, needed, out _, out returned))
                    {
                        int structSize = Marshal.SizeOf<PRINTER_INFO_2>();
                        for (int i = 0; i < returned; i++)
                        {
                            IntPtr ptr = IntPtr.Add(buffer, i * structSize);
                            var info = Marshal.PtrToStructure<PRINTER_INFO_2>(ptr);
                            if (!string.IsNullOrWhiteSpace(info.pPrinterName) && !list.Contains(info.pPrinterName))
                                list.Add(info.pPrinterName);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(defPrinter) && !list.Contains(defPrinter))
            list.Insert(0, defPrinter);

        return (list, defPrinter);
    }

    private static string GetDefaultPrinterName()
    {
        try
        {
            int len = 0;
            GetDefaultPrinterW(null, ref len);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(len);
            if (GetDefaultPrinterW(sb, ref len))
                return sb.ToString();
        }
        catch { }
        return string.Empty;
    }

    public static void PrintPdf(
        byte[] pdfBytes,
        string printerName,
        string documentName,
        int copies = 1,
        IReadOnlyCollection<int>? pageIndices = null)
    {
        int totalPages = GetPdfPageCount(pdfBytes);
        if (totalPages <= 0)
            throw new InvalidOperationException("В PDF не найдено страниц для печати.");

        List<int> pages = pageIndices != null && pageIndices.Count > 0
            ? pageIndices.Where(p => p >= 0 && p < totalPages).Distinct().OrderBy(p => p).ToList()
            : Enumerable.Range(0, totalPages).ToList();

        if (pages.Count == 0)
            throw new InvalidOperationException("Не выбрано ни одной корректной страницы для печати.");

        PrintBatch(new[] { new PdfPrintJob(documentName, pdfBytes, pages) }, printerName, copies);
    }

    /// <summary>
    /// Печатает сразу несколько PDF-документов и выбранных страниц в одном задании Windows Spooler.
    /// </summary>
    public static int PrintBatch(IReadOnlyList<PdfPrintJob> jobs, string printerName, int copies = 1)
    {
        if (jobs == null || jobs.Count == 0)
            throw new InvalidOperationException("Нет листов для печати.");
        if (string.IsNullOrWhiteSpace(printerName))
            throw new InvalidOperationException("Не выбран принтер.");

        copies = Math.Clamp(copies, 1, 50);

        IntPtr hdc = CreateDCW("WINSPOOL", printerName, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero)
            throw new InvalidOperationException($"Не удалось подключиться к принтеру «{printerName}».");

        int printedPagesTotal = 0;
        try
        {
            int pageW = GetDeviceCaps(hdc, HORZRES);
            int pageH = GetDeviceCaps(hdc, VERTRES);
            if (pageW <= 0 || pageH <= 0)
                throw new InvalidOperationException("Принтер вернул нулевой размер области печати.");

            string jobTitle = jobs.Count == 1
                ? (string.IsNullOrWhiteSpace(jobs[0].DocumentName) ? "CutFlow PDF" : jobs[0].DocumentName)
                : $"CutFlow — Пакет карт ({jobs.Count} док.)";

            var docInfo = new DOCINFOW
            {
                cbSize = Marshal.SizeOf<DOCINFOW>(),
                lpszDocName = jobTitle
            };

            if (StartDocW(hdc, ref docInfo) <= 0)
                throw new InvalidOperationException("Не удалось создать задание печати в Windows Spooler.");

            try
            {
                for (int copy = 0; copy < copies; copy++)
                {
                    foreach (var job in jobs)
                    {
                        if (job.PdfBytes == null || job.PdfBytes.Length == 0 || job.PageIndices.Count == 0)
                            continue;

                        foreach (int pageIdx in job.PageIndices.Distinct().OrderBy(p => p))
                        {
                            using var bmp = RenderPageToBgraBitmap(job.PdfBytes, pageIdx, dpi: 240);
                            if (bmp == null) continue;

                            bool imgLandscape = bmp.Width > bmp.Height;
                            bool paperLandscape = pageW > pageH;
                            using var printBmp = (imgLandscape != paperLandscape) ? Rotate90(bmp) : null;
                            var src = printBmp ?? bmp;

                            if (StartPage(hdc) <= 0)
                                throw new InvalidOperationException("Ошибка запуска страницы печати.");

                            try
                            {
                                double scale = Math.Min((double)pageW / src.Width, (double)pageH / src.Height);
                                int destW = Math.Max(1, (int)Math.Round(src.Width * scale));
                                int destH = Math.Max(1, (int)Math.Round(src.Height * scale));
                                int destX = (pageW - destW) / 2;
                                int destY = (pageH - destH) / 2;

                                var bmi = new BITMAPINFO
                                {
                                    bmiHeader = new BITMAPINFOHEADER
                                    {
                                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                                        biWidth = src.Width,
                                        biHeight = -src.Height,
                                        biPlanes = 1,
                                        biBitCount = 32,
                                        biCompression = 0
                                    }
                                };

                                SetStretchBltMode(hdc, HALFTONE);
                                IntPtr pixels = src.GetPixels();
                                StretchDIBits(
                                    hdc,
                                    destX, destY, destW, destH,
                                    0, 0, src.Width, src.Height,
                                    pixels, ref bmi, DIB_RGB_COLORS, SRCCOPY);
                                printedPagesTotal++;
                            }
                            finally
                            {
                                EndPage(hdc);
                            }
                        }
                    }
                }
            }
            finally
            {
                EndDoc(hdc);
            }
        }
        finally
        {
            DeleteDC(hdc);
        }

        return printedPagesTotal;
    }

    private static SKBitmap? RenderPageToBgraBitmap(byte[] pdfBytes, int pageIndex, int dpi)
    {
        using var ms = new MemoryStream(pdfBytes);
#pragma warning disable CA1416
        using var decoded = Conversion.ToImage(ms, page: pageIndex, options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416
        if (decoded == null) return null;

        var bgra = new SKBitmap(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bgra);
        canvas.Clear(SKColors.White);
        using var img = SKImage.FromBitmap(decoded);
        canvas.DrawImage(img, new SKRect(0, 0, decoded.Width, decoded.Height), new SKSamplingOptions(SKFilterMode.Linear));
        return bgra;
    }

    private static SKBitmap Rotate90(SKBitmap src)
    {
        var rotated = new SKBitmap(src.Height, src.Width, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(rotated);
        canvas.Clear(SKColors.White);
        canvas.Translate(rotated.Width, 0);
        canvas.RotateDegrees(90);
        using var img = SKImage.FromBitmap(src);
        canvas.DrawImage(img, new SKRect(0, 0, src.Width, src.Height), new SKSamplingOptions(SKFilterMode.Linear));
        return rotated;
    }

    private const uint PRINTER_ENUM_LOCAL = 0x00000002;
    private const uint PRINTER_ENUM_CONNECTIONS = 0x00000004;
    private const int HORZRES = 8;
    private const int VERTRES = 10;
    private const int HALFTONE = 4;
    private const uint DIB_RGB_COLORS = 0;
    private const uint SRCCOPY = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTER_INFO_2
    {
        public string? pServerName;
        public string? pPrinterName;
        public string? pShareName;
        public string? pPortName;
        public string? pDriverName;
        public string? pComment;
        public string? pLocation;
        public IntPtr pDevMode;
        public string? pSepFile;
        public string? pPrintProcessor;
        public string? pDatatype;
        public string? pParameters;
        public IntPtr pSecurityDescriptor;
        public uint Attributes;
        public uint Priority;
        public uint DefaultPriority;
        public uint StartTime;
        public uint UntilTime;
        public uint Status;
        public uint cJobs;
        public uint AveragePPM;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DOCINFOW
    {
        public int cbSize;
        public string? lpszDocName;
        public string? lpszOutput;
        public string? lpszDatatype;
        public uint fwType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumPrintersW(uint Flags, string? Name, uint Level, IntPtr pPrinterEnum, uint cbBuf, out uint pcbNeeded, out uint pcReturned);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDefaultPrinterW(StringBuilder? pszBuffer, ref int pcchBuffer);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDCW(string? pwszDriver, string? pwszDevice, string? pszPort, IntPtr pdm);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int StartDocW(IntPtr hdc, ref DOCINFOW lpdi);

    [DllImport("gdi32.dll")]
    private static extern int EndDoc(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern int StartPage(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern int EndPage(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern int StretchDIBits(
        IntPtr hdc, int xDest, int yDest, int DestWidth, int DestHeight,
        int xSrc, int ySrc, int SrcWidth, int SrcHeight,
        IntPtr lpBits, ref BITMAPINFO lpbmi, uint iUsage, uint rop);
}
