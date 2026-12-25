using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PrinterChooser.Platform;

/// <summary>Windows: renders the PDF onto the printer's device context with PDFium.</summary>
internal sealed unsafe partial class WindowsPrintSystem : PrintSystem
{
    protected override IEnumerable<string> ListAll()
    {
        const uint localAndConnected = 0x2 | 0x4;
        EnumPrinters(localAndConnected, null, 4, null, 0, out var size, out _);
        if (size == 0) return [];
        var buffer = new byte[size];
        fixed (byte* p = buffer)
        {
            if (!EnumPrinters(localAndConnected, null, 4, p, size, out _, out var count)) throw new Win32Exception();
            var names = new List<string>();
            var info = (PrinterInfo4*)p;
            for (var i = 0; i < count; i++) names.Add(new string(info[i].Name));
            return names;
        }
    }

    /// <summary>The job that the spooler is sending to the virtual printer; nulls if there is none.</summary>
    public static (string? Title, string? Owner) GetCurrentJob()
    {
        if (!OpenPrinter(Program.QueueName, out var printer, 0)) return default;
        try
        {
            EnumJobs(printer, 0, 100, 1, null, 0, out var size, out _);
            if (size == 0) return default;
            var buffer = new byte[size];
            fixed (byte* p = buffer)
            {
                if (!EnumJobs(printer, 0, 100, 1, p, size, out _, out var count)) return default;
                var info = (JobInfo1*)p;
                const uint printing = 0x10;
                for (var i = 0; i < count; i++)
                    if ((info[i].Status & printing) != 0 && info[i].Document != null)
                        return (new string(info[i].Document), info[i].User == null ? null : new string(info[i].User));
                return default;
            }
        }
        finally
        {
            ClosePrinter(printer);
        }
    }

    public static void SetDefault(string printer)
    {
        if (!SetDefaultPrinter(printer)) throw new Win32Exception();
    }

    private static readonly Lock PdfiumLock = new(); // PDFium is not thread-safe
    private static bool _pdfiumReady;

    public override void Print(PrintJob job, PrintChoice choice)
    {
        lock (PdfiumLock)
        {
            if (!_pdfiumReady) FPDF_InitLibrary();
            _pdfiumReady = true;

            var data = File.ReadAllBytes(job.FilePath);
            fixed (byte* bytes = data)
            {
                var document = FPDF_LoadMemDocument64(bytes, (nuint)data.Length, null);
                if (document == 0) throw new InvalidOperationException("The document could not be opened as a PDF.");
                try { PrintDocument(document, job, choice); }
                finally { FPDF_CloseDocument(document); }
            }
        }
    }

    private static void PrintDocument(nint document, PrintJob job, PrintChoice choice)
    {
        var devMode = GetDevMode(choice.Printer);
        fixed (byte* raw = devMode)
        {
            var mode = (DevMode*)raw;
            // Not every driver can make copies on its own.
            var driverCopies = choice.Copies > 1 &&
                DeviceCapabilities(choice.Printer, null, 18 /* DC_COPIES */, null, raw) >= choice.Copies;
            mode->Copies = (short)(driverCopies ? choice.Copies : 1);
            mode->Collate = 1;
            mode->Fields |= DmCopies | DmCollate;
            if (choice.Duplex != Duplex.PrinterDefault)
            {
                mode->Duplex = choice.Duplex switch { Duplex.LongEdge => 2, Duplex.ShortEdge => 3, _ => 1 };
                mode->Fields |= DmDuplex;
            }
            if (choice.Color != ColorMode.PrinterDefault)
            {
                mode->Color = (short)(choice.Color == ColorMode.Color ? 2 : 1);
                mode->Fields |= DmColor;
            }

            var pageCount = FPDF_GetPageCount(document);
            if (pageCount < 1) throw new InvalidOperationException("The document has no pages.");
            FPDF_GetPageSizeByIndex(document, 0, out var width, out var height);
            SetPaper(mode, width, height);

            var dc = CreateDC("WINSPOOL", choice.Printer, null, raw);
            if (dc == 0) throw new Win32Exception();
            try
            {
                fixed (char* title = job.Title)
                {
                    var info = new DocInfo { Size = sizeof(DocInfo), Name = title };
                    if (StartDoc(dc, &info) <= 0) throw new Win32Exception();
                }
                try
                {
                    var rounds = driverCopies ? 1 : choice.Copies;
                    for (var round = 0; round < rounds; round++)
                        for (var i = 0; i < pageCount; i++)
                            PrintPage(dc, document, i, mode);
                    if (EndDoc(dc) <= 0) throw new Win32Exception();
                }
                catch
                {
                    AbortDoc(dc);
                    throw;
                }
            }
            finally
            {
                DeleteDC(dc);
            }
        }
    }

    private static void PrintPage(nint dc, nint document, int index, DevMode* mode)
    {
        var page = FPDF_LoadPage(document, index);
        if (page == 0) throw new InvalidOperationException($"Page {index + 1} could not be read.");
        try
        {
            FPDF_GetPageSizeByIndex(document, index, out var width, out var height);
            // Some drivers start a new sheet on ResetDC, so only call it when something changed.
            if (SetPaper(mode, width, height) && ResetDC(dc, mode) == 0) throw new Win32Exception();

            if (StartPage(dc) <= 0) throw new Win32Exception();

            const int logPixelsX = 88, logPixelsY = 90, physicalWidth = 110, physicalHeight = 111, offsetX = 112, offsetY = 113;
            double paperWidth = GetDeviceCaps(dc, physicalWidth), paperHeight = GetDeviceCaps(dc, physicalHeight);
            var pixelWidth = width / 72 * GetDeviceCaps(dc, logPixelsX);
            var pixelHeight = height / 72 * GetDeviceCaps(dc, logPixelsY);
            // Actual size, centred on the paper; shrink only if it does not fit.
            var scale = Math.Min(1, Math.Min(paperWidth / pixelWidth, paperHeight / pixelHeight));
            pixelWidth *= scale;
            pixelHeight *= scale;

            const int annotations = 0x01, forPrinting = 0x800;
            FPDF_RenderPage(dc, page,
                (int)Math.Round((paperWidth - pixelWidth) / 2) - GetDeviceCaps(dc, offsetX),
                (int)Math.Round((paperHeight - pixelHeight) / 2) - GetDeviceCaps(dc, offsetY),
                (int)Math.Round(pixelWidth), (int)Math.Round(pixelHeight), 0, annotations | forPrinting);

            if (EndPage(dc) <= 0) throw new Win32Exception();
        }
        finally
        {
            FPDF_ClosePage(page);
        }
    }

    /// <summary>Selects orientation and, for common sizes, the paper. Returns whether anything changed.</summary>
    private static bool SetPaper(DevMode* mode, double width, double height)
    {
        var orientation = (short)(width > height ? 2 : 1);
        var (shortSide, longSide) = (Math.Min(width, height), Math.Max(width, height));
        // Sizes in points and their DMPAPER_* numbers.
        ReadOnlySpan<(double Short, double Long, short Paper)> papers =
            [(595, 842, 9), (612, 792, 1), (842, 1191, 8), (420, 595, 11), (612, 1008, 5), (792, 1224, 3)];
        var paper = mode->PaperSize;
        foreach (var known in papers)
            if (Math.Abs(known.Short - shortSide) < 4 && Math.Abs(known.Long - longSide) < 4) paper = known.Paper;

        var changed = mode->Orientation != orientation || mode->PaperSize != paper;
        if (mode->PaperSize != paper)
        {
            // An explicit length or width would override the paper size.
            mode->Fields = (mode->Fields & ~(DmPaperLength | DmPaperWidth | DmFormName)) | DmPaperSize;
            mode->PaperSize = paper;
        }
        mode->Orientation = orientation;
        mode->Fields |= DmOrientation;
        return changed;
    }

    /// <summary>The user's default settings for a printer, including the driver's private part.</summary>
    private static byte[] GetDevMode(string printerName)
    {
        if (!OpenPrinter(printerName, out var printer, 0)) throw new Win32Exception();
        try
        {
            var size = DocumentProperties(0, printer, printerName, null, null, 0);
            if (size < sizeof(DevMode)) throw new InvalidOperationException($"Cannot read the settings of {printerName}.");
            var buffer = new byte[size];
            fixed (byte* p = buffer)
                if (DocumentProperties(0, printer, printerName, p, null, 2 /* DM_OUT_BUFFER */) < 0) throw new Win32Exception();
            return buffer;
        }
        finally
        {
            ClosePrinter(printer);
        }
    }

    private const uint DmOrientation = 0x1, DmPaperSize = 0x2, DmPaperLength = 0x4, DmPaperWidth = 0x8, DmCopies = 0x100,
        DmColor = 0x800, DmDuplex = 0x1000, DmCollate = 0x8000, DmFormName = 0x10000;

    /// <summary>DEVMODEW up to the last field used here; drivers append more.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DevMode
    {
        [FieldOffset(72)] public uint Fields;
        [FieldOffset(76)] public short Orientation;
        [FieldOffset(78)] public short PaperSize;
        [FieldOffset(86)] public short Copies;
        [FieldOffset(92)] public short Color;
        [FieldOffset(94)] public short Duplex;
        [FieldOffset(100)] public short Collate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo4
    {
        public char* Name;
        public char* Server;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobInfo1
    {
        public uint JobId;
        public char* Printer, Machine, User, Document, DataType, StatusText;
        public uint Status, Priority, Position, TotalPages, PagesPrinted;
        public fixed ushort Submitted[8];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DocInfo
    {
        public int Size;
        public char* Name;
        public char* Output;
        public char* DataType;
        public uint Type;
    }

    [LibraryImport("winspool.drv", EntryPoint = "EnumPrintersW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumPrinters(uint flags, string? name, uint level, byte* buffer, uint size, out uint needed, out uint count);

    [LibraryImport("winspool.drv", EntryPoint = "EnumJobsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumJobs(nint printer, uint first, uint count, uint level, byte* buffer, uint size, out uint needed, out uint returned);

    [LibraryImport("winspool.drv", EntryPoint = "OpenPrinterW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenPrinter(string name, out nint printer, nint defaults);

    [LibraryImport("winspool.drv")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClosePrinter(nint printer);

    [LibraryImport("winspool.drv", EntryPoint = "SetDefaultPrinterW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultPrinter(string name);

    [LibraryImport("winspool.drv", EntryPoint = "DocumentPropertiesW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int DocumentProperties(nint window, nint printer, string name, byte* output, byte* input, uint mode);

    [LibraryImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeviceCapabilities(string printer, string? port, ushort capability, char* output, byte* devMode);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateDCW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateDC(string driver, string device, string? port, byte* devMode);

    [LibraryImport("gdi32.dll", EntryPoint = "ResetDCW", SetLastError = true)]
    private static partial nint ResetDC(nint dc, DevMode* devMode);

    [LibraryImport("gdi32.dll")]
    private static partial int GetDeviceCaps(nint dc, int index);

    [LibraryImport("gdi32.dll", EntryPoint = "StartDocW", SetLastError = true)]
    private static partial int StartDoc(nint dc, DocInfo* info);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial int StartPage(nint dc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial int EndPage(nint dc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial int EndDoc(nint dc);

    [LibraryImport("gdi32.dll")]
    private static partial int AbortDoc(nint dc);

    [LibraryImport("gdi32.dll")]
    private static partial int DeleteDC(nint dc);

    [LibraryImport("pdfium")]
    private static partial void FPDF_InitLibrary();

    [LibraryImport("pdfium")]
    private static partial nint FPDF_LoadMemDocument64(byte* data, nuint size, byte* password);

    [LibraryImport("pdfium")]
    private static partial void FPDF_CloseDocument(nint document);

    [LibraryImport("pdfium")]
    private static partial int FPDF_GetPageCount(nint document);

    [LibraryImport("pdfium")]
    private static partial int FPDF_GetPageSizeByIndex(nint document, int index, out double width, out double height);

    [LibraryImport("pdfium")]
    private static partial nint FPDF_LoadPage(nint document, int index);

    [LibraryImport("pdfium")]
    private static partial void FPDF_ClosePage(nint page);

    [LibraryImport("pdfium")]
    private static partial void FPDF_RenderPage(nint dc, nint page, int x, int y, int width, int height, int rotate, int flags);
}
