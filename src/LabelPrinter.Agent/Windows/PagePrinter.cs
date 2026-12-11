using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LabelPrinter.Agent.Core.Printing;
using LabelPrinter.Agent.Core.Spooling;

namespace LabelPrinter.Agent.Windows;

/// <summary>
/// A4/A5 through the printer's own Windows driver (GDI). Paper size is requested only if the driver lists it (DeviceCapabilities DC_PAPERS);
/// the printable area and resolution are read back from the driver (HORZRES/VERTRES/LOGPIXELS), and print quality is left at the driver default.
/// Outcome rules match the raw spooler: refused before StartDoc → RejectedNothingWritten; failure after → Indeterminate.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class PagePrinter
{
    private const short DMPAPER_A4 = 9, DMPAPER_A5 = 11, DMORIENT_PORTRAIT = 1;
    private const int DM_ORIENTATION = 0x1, DM_PAPERSIZE = 0x2, DM_PAPERLENGTH = 0x4, DM_PAPERWIDTH = 0x8;
    private const int DM_OUT_BUFFER = 2, DM_IN_BUFFER = 8, DC_PAPERS = 2;
    private const int HORZRES = 8, VERTRES = 10, LOGPIXELSX = 88, LOGPIXELSY = 90, NULL_BRUSH = 5, PHYSICALWIDTH = 110, PHYSICALHEIGHT = 111;
    // DEVMODEW: 32 WCHAR device name (64 bytes), then spec/driver version, size, driver extra (2 bytes each), fields (4), orientation, paper size.
    private const int OffFields = 72, OffOrientation = 76, OffPaperSize = 78;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfo { public int Size; public string DocName; public string? Output; public string? Datatype; public int Type; }

    [DllImport("winspool.drv", EntryPoint = "DocumentPropertiesW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int DocumentProperties(IntPtr hwnd, IntPtr printer, string device, IntPtr outMode, IntPtr inMode, int mode);
    [DllImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int DeviceCapabilities(string device, string? port, int capability, IntPtr output, IntPtr devMode);
    [DllImport("gdi32.dll", EntryPoint = "CreateDCW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDC(string driver, string device, string? output, IntPtr devMode);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("gdi32.dll", EntryPoint = "StartDocW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int StartDoc(IntPtr dc, ref DocInfo doc);
    [DllImport("gdi32.dll")] private static extern int StartPage(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int EndPage(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int EndDoc(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int AbortDoc(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool Rectangle(IntPtr dc, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll", EntryPoint = "TextOutW", CharSet = CharSet.Unicode)]
    private static extern bool TextOut(IntPtr dc, int x, int y, string text, int length);

    /// <summary>
    /// The driver's resolution and the whole page it is set to (PHYSICALWIDTH/HEIGHT, i.e. the label stock in the driver's settings),
    /// read from a device context with the queue's default settings. Nothing is printed. Null if the driver cannot be asked.
    /// </summary>
    public static DriverPage? DriverPage(string queue)
    {
        var dc = CreateDC("WINSPOOL", queue, null, IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        try
        {
            int dx = GetDeviceCaps(dc, LOGPIXELSX), dy = GetDeviceCaps(dc, LOGPIXELSY), w = GetDeviceCaps(dc, PHYSICALWIDTH), h = GetDeviceCaps(dc, PHYSICALHEIGHT);
            if (dx <= 0 || dy <= 0 || w <= 0 || h <= 0) return null;
            return new DriverPage(dy, Math.Round(w * 25.4 / dx, 1), Math.Round(h * 25.4 / dy, 1));
        }
        finally { DeleteDC(dc); }
    }

    /// <summary>Whether the driver lists the paper size. Null if the driver could not be asked.</summary>
    public static bool? Supports(string queue, string paper)
    {
        var want = paper == PaperSizes.A5 ? DMPAPER_A5 : DMPAPER_A4;
        var count = DeviceCapabilities(queue, null, DC_PAPERS, IntPtr.Zero, IntPtr.Zero);
        if (count <= 0) return null;
        var buffer = Marshal.AllocHGlobal(count * 2);
        try
        {
            if (DeviceCapabilities(queue, null, DC_PAPERS, buffer, IntPtr.Zero) <= 0) return null;
            for (var i = 0; i < count; i++) if (Marshal.ReadInt16(buffer, i * 2) == want) return true;
            return false;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>One calibration page: a frame on the printable-area edge and the measured area in mm.</summary>
    public static SpoolResult PrintTestPage(string queue, string paper, Guid jobId, Action<string> log)
    {
        if (Supports(queue, paper) is false) return new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "PAPER_NOT_SUPPORTED_BY_DRIVER");
        if (!Winspool.OpenPrinter(queue, out var printer, IntPtr.Zero)) return new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "PRINTER_OPEN_FAILED");
        IntPtr mode = IntPtr.Zero, dc = IntPtr.Zero;
        try
        {
            var size = DocumentProperties(IntPtr.Zero, printer, queue, IntPtr.Zero, IntPtr.Zero, 0);
            if (size <= 0) return new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "DRIVER_SETTINGS_UNREADABLE");
            mode = Marshal.AllocHGlobal(size);
            if (DocumentProperties(IntPtr.Zero, printer, queue, mode, IntPtr.Zero, DM_OUT_BUFFER) < 0) return new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "DRIVER_SETTINGS_UNREADABLE");
            // Only paper and orientation change; quality, resolution and everything else stay the driver's defaults.
            var fields = Marshal.ReadInt32(mode, OffFields);
            Marshal.WriteInt32(mode, OffFields, (fields | DM_PAPERSIZE | DM_ORIENTATION) & ~(DM_PAPERLENGTH | DM_PAPERWIDTH));
            Marshal.WriteInt16(mode, OffPaperSize, paper == PaperSizes.A5 ? DMPAPER_A5 : DMPAPER_A4);
            Marshal.WriteInt16(mode, OffOrientation, DMORIENT_PORTRAIT);
            if (DocumentProperties(IntPtr.Zero, printer, queue, mode, mode, DM_IN_BUFFER | DM_OUT_BUFFER) < 0) return new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "DRIVER_REFUSED_PAPER");

            dc = CreateDC("WINSPOOL", queue, null, mode);
            if (dc == IntPtr.Zero) return new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "PRINTER_DC_FAILED");
            int w = GetDeviceCaps(dc, HORZRES), h = GetDeviceCaps(dc, VERTRES), dx = GetDeviceCaps(dc, LOGPIXELSX), dy = GetDeviceCaps(dc, LOGPIXELSY);
            if (w <= 0 || h <= 0 || dx <= 0 || dy <= 0) return new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "PRINTABLE_AREA_UNKNOWN");

            var doc = new DocInfo { Size = Marshal.SizeOf<DocInfo>(), DocName = Winspool.DocName(jobId) };
            var spoolJob = StartDoc(dc, ref doc);
            if (spoolJob <= 0) return new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "SPOOLER_STARTDOC_FAILED");
            var ok = StartPage(dc) > 0;
            if (ok)
            {
                SelectObject(dc, GetStockObject(NULL_BRUSH));
                Rectangle(dc, 0, 0, w, h);
                var lines = new[]
                {
                    "FLOW PRINT TEST " + paper.ToUpperInvariant(),
                    FormattableString.Invariant($"printable area {w * 25.4 / dx:0.0} x {h * 25.4 / dy:0.0} mm, {dx}x{dy} dpi (driver default)"),
                };
                for (var i = 0; i < lines.Length; i++) TextOut(dc, dx / 4, dy / 4 + i * dy / 4, lines[i], lines[i].Length);
                ok = EndPage(dc) > 0;
            }
            if (!ok) { AbortDoc(dc); log($"page printer: page failed for job {spoolJob}"); return new(SpoolOutcome.Indeterminate, ErrorCode: "PAGE_FAILED"); }
            if (EndDoc(dc) <= 0) return new(SpoolOutcome.Indeterminate, ErrorCode: "SPOOLER_ENDDOC_FAILED");
            return new(SpoolOutcome.Accepted, spoolJob.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            if (dc != IntPtr.Zero) DeleteDC(dc);
            if (mode != IntPtr.Zero) Marshal.FreeHGlobal(mode);
            Winspool.ClosePrinter(printer);
        }
    }
}
