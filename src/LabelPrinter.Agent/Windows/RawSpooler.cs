using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LabelPrinter.Agent.Core.Spooling;

namespace LabelPrinter.Agent.Windows;

[SupportedOSPlatform("windows")]
internal static class Winspool
{
    public const int JOB_STATUS_PAUSED = 0x1, JOB_STATUS_ERROR = 0x2, JOB_STATUS_DELETING = 0x4, JOB_STATUS_OFFLINE = 0x20,
        JOB_STATUS_PAPEROUT = 0x40, JOB_STATUS_PRINTED = 0x80, JOB_STATUS_DELETED = 0x100, JOB_STATUS_COMPLETE = 0x1000;
    public const int PRINTER_ENUM_LOCAL = 0x2, PRINTER_ENUM_CONNECTIONS = 0x4;
    public const int ERROR_INSUFFICIENT_BUFFER = 122, ERROR_INVALID_PARAMETER = 87, ERROR_INVALID_PRINTER_NAME = 1801;
    public const int JOB_STATUS_SPOOLING = 0x8, JOB_STATUS_PRINTING = 0x10, JOB_STATUS_BLOCKED_DEVQ = 0x200, JOB_STATUS_RETAINED = 0x2000,
        JOB_STATUS_USER_INTERVENTION = 0x10000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DocInfo1
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string DocName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? OutputFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string Datatype;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PrinterInfo4 { public IntPtr PrinterName; public IntPtr ServerName; public int Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    public struct JobInfo1
    {
        public int JobId; public IntPtr PrinterName, MachineName, UserName, Document, Datatype, StatusText;
        public int Status, Priority, Position, TotalPages, PagesPrinted;
        public long SubmittedLow, SubmittedHigh; // SYSTEMTIME (16 bytes), unused
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool OpenPrinter(string printerName, out IntPtr handle, IntPtr defaults);
    [DllImport("winspool.drv", SetLastError = true)] public static extern bool ClosePrinter(IntPtr handle);
    [DllImport("winspool.drv", EntryPoint = "StartDocPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern int StartDocPrinter(IntPtr handle, int level, ref DocInfo1 doc);
    [DllImport("winspool.drv", SetLastError = true)] public static extern bool EndDocPrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)] public static extern bool StartPagePrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)] public static extern bool EndPagePrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)] public static extern bool AbortPrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)] public static extern bool WritePrinter(IntPtr handle, IntPtr buffer, int count, out int written);
    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool EnumPrinters(int flags, string? name, int level, IntPtr buffer, int size, out int needed, out int returned);
    [DllImport("winspool.drv", EntryPoint = "GetJobW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool GetJob(IntPtr handle, int jobId, int level, IntPtr buffer, int size, out int needed);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool SetJob(IntPtr handle, int jobId, int level, IntPtr jobInfo, int command);
    public const int JOB_CONTROL_DELETE = 5, JOB_CONTROL_RETAIN = 8, JOB_CONTROL_RELEASE = 9;
    [DllImport("winspool.drv", EntryPoint = "GetPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool GetPrinter(IntPtr handle, int level, IntPtr buffer, int size, out int needed);

    /// <summary>Document name every agent job carries; part of the job match (Windows reuses job ids).</summary>
    public static string DocName(Guid jobId) => "LabelPrinterAgent " + jobId.ToString("D");

    /// <summary>
    /// Looks up one job by queue name + Windows job id and checks that it is still our document.
    /// A queue that no longer exists, a missing id, or an id now naming another document is Gone; any other failure is Unavailable.
    /// </summary>
    public static SpoolProbe Probe(string queue, int jobId, string expectedDocument)
    {
        if (!OpenPrinter(queue, out var handle, IntPtr.Zero))
            return Marshal.GetLastWin32Error() == ERROR_INVALID_PRINTER_NAME ? new(SpoolProbeKind.Gone, "queue_removed") : new(SpoolProbeKind.Unavailable);
        try
        {
            if (!GetJob(handle, jobId, 1, IntPtr.Zero, 0, out var needed) && needed == 0)
                return Marshal.GetLastWin32Error() == ERROR_INVALID_PARAMETER ? new(SpoolProbeKind.Gone, "not_listed") : new(SpoolProbeKind.Unavailable);
            var buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetJob(handle, jobId, 1, buffer, needed, out _))
                    return Marshal.GetLastWin32Error() == ERROR_INVALID_PARAMETER ? new(SpoolProbeKind.Gone, "not_listed") : new(SpoolProbeKind.Unavailable);
                var info = Marshal.PtrToStructure<JobInfo1>(buffer);
                if (Marshal.PtrToStringUni(info.Document) != expectedDocument) return new(SpoolProbeKind.Gone, "id_reused");
                return Classify(info.Status);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { ClosePrinter(handle); }
    }

    public static SpoolProbe Classify(int status)
    {
        var hex = "0x" + status.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
        if ((status & (JOB_STATUS_PRINTED | JOB_STATUS_COMPLETE)) != 0) return new(SpoolProbeKind.Completed, "windows job status " + hex);
        var detail = (status & JOB_STATUS_DELETING) != 0 || (status & JOB_STATUS_DELETED) != 0 ? "deleting"
            : (status & JOB_STATUS_OFFLINE) != 0 ? "offline"
            : (status & JOB_STATUS_PAPEROUT) != 0 ? "paper_out"
            : (status & (JOB_STATUS_ERROR | JOB_STATUS_BLOCKED_DEVQ | JOB_STATUS_USER_INTERVENTION)) != 0 ? "error"
            : (status & JOB_STATUS_PAUSED) != 0 ? "paused"
            : (status & JOB_STATUS_PRINTING) != 0 ? "printing"
            : (status & JOB_STATUS_SPOOLING) != 0 ? "spooling" : "queued";
        return new(SpoolProbeKind.Pending, detail);
    }

    public const int PRINTER_STATUS_PAUSED = 0x1, PRINTER_STATUS_ERROR = 0x2, PRINTER_STATUS_PAPER_OUT = 0x10, PRINTER_STATUS_OFFLINE = 0x80,
        PRINTER_STATUS_NOT_AVAILABLE = 0x1000, PRINTER_STATUS_USER_INTERVENTION = 0x100000, PRINTER_STATUS_DOOR_OPEN = 0x400000, PRINTER_STATUS_SERVER_OFFLINE = 0x2000000,
        PRINTER_ATTRIBUTE_WORK_OFFLINE = 0x400;

    /// <summary>
    /// Whether the queue can print now, from PRINTER_INFO_2 Status and Attributes. A USB printer that is off or unplugged shows "Use printer offline"
    /// (WORK_OFFLINE) or OFFLINE / NOT_AVAILABLE. Null when the queue cannot be read.
    /// </summary>
    public static PrinterAvailability? Availability(string queue)
    {
        if (!OpenPrinter(queue, out var handle, IntPtr.Zero)) return null;
        try
        {
            GetPrinter(handle, 2, IntPtr.Zero, 0, out var needed);
            if (needed == 0) return null;
            var buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetPrinter(handle, 2, buffer, needed, out _)) return null;
                int fixedPart = 13 * IntPtr.Size, attributes = Marshal.ReadInt32(buffer, fixedPart), status = Marshal.ReadInt32(buffer, fixedPart + 5 * 4);
                if ((attributes & PRINTER_ATTRIBUTE_WORK_OFFLINE) != 0 || (status & (PRINTER_STATUS_OFFLINE | PRINTER_STATUS_NOT_AVAILABLE | PRINTER_STATUS_SERVER_OFFLINE)) != 0)
                    return PrinterAvailability.Offline;
                if ((status & PRINTER_STATUS_PAPER_OUT) != 0) return PrinterAvailability.PaperOut;
                if ((status & PRINTER_STATUS_PAUSED) != 0) return PrinterAvailability.Paused;
                if ((status & (PRINTER_STATUS_ERROR | PRINTER_STATUS_USER_INTERVENTION | PRINTER_STATUS_DOOR_OPEN)) != 0) return PrinterAvailability.Error;
                return PrinterAvailability.Ready;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { ClosePrinter(handle); }
    }

    /// <summary>Driver name of a queue (PRINTER_INFO_2.pDriverName), or null.</summary>
    public static string? DriverName(string queue)
    {
        if (!OpenPrinter(queue, out var handle, IntPtr.Zero)) return null;
        try
        {
            GetPrinter(handle, 2, IntPtr.Zero, 0, out var needed);
            if (needed == 0) return null;
            var buffer = Marshal.AllocHGlobal(needed);
            try { return GetPrinter(handle, 2, buffer, needed, out _) ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, 4 * IntPtr.Size)) : null; }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { ClosePrinter(handle); }
    }

    /// <summary>
    /// Removes a job we retained: a retained job ignores DELETE until it is released (seen on Windows CI), so release first, then delete.
    /// Returns whether each request was accepted.
    /// </summary>
    public static (bool Released, bool Deleted) ReleaseRetained(string queue, int jobId)
    {
        if (!OpenPrinter(queue, out var handle, IntPtr.Zero)) return (false, false);
        try
        {
            var released = SetJob(handle, jobId, 0, IntPtr.Zero, JOB_CONTROL_RELEASE);
            return (released, SetJob(handle, jobId, 0, IntPtr.Zero, JOB_CONTROL_DELETE));
        }
        finally { ClosePrinter(handle); }
    }

    /// <summary>Asks the spooler to keep a job listed after it prints, so its completion can still be read. False if refused.</summary>
    public static bool Retain(IntPtr printer, int jobId) => SetJob(printer, jobId, 0, IntPtr.Zero, JOB_CONTROL_RETAIN);

    /// <summary>Asks the Windows spooler to delete one job. True if the spooler accepted the request.</summary>
    public static bool DeleteJob(string queue, int jobId)
    {
        if (!OpenPrinter(queue, out var handle, IntPtr.Zero)) return false;
        try { return SetJob(handle, jobId, 0, IntPtr.Zero, JOB_CONTROL_DELETE); }
        finally { ClosePrinter(handle); }
    }

    /// <summary>Queue names visible to this user. The default printer is deliberately not identified.</summary>
    public static IReadOnlyList<string> PrinterNames()
    {
        const int flags = PRINTER_ENUM_LOCAL | PRINTER_ENUM_CONNECTIONS;
        EnumPrinters(flags, null, 4, IntPtr.Zero, 0, out var needed, out _);
        if (needed == 0) return [];
        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!EnumPrinters(flags, null, 4, buffer, needed, out _, out var count)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var names = new List<string>();
            var size = Marshal.SizeOf<PrinterInfo4>();
            for (var i = 0; i < count; i++)
                if (Marshal.PtrToStringUni(Marshal.PtrToStructure<PrinterInfo4>(buffer + i * size).PrinterName) is { } n) names.Add(n);
            return names;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Status flags of a spooler job, or null when the spooler no longer lists it.</summary>
    public static int? JobStatus(string queue, int jobId)
    {
        if (!OpenPrinter(queue, out var handle, IntPtr.Zero)) return null;
        try
        {
            GetJob(handle, jobId, 1, IntPtr.Zero, 0, out var needed);
            if (needed == 0) return null;
            var buffer = Marshal.AllocHGlobal(needed);
            try { return GetJob(handle, jobId, 1, buffer, needed, out _) ? Marshal.PtrToStructure<JobInfo1>(buffer).Status : null; }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { ClosePrinter(handle); }
    }
}

/// <summary>
/// Sends the approved bytes, unchanged and once, as one RAW document to one named Windows print queue.
/// Outcome rules:
/// - queue cannot be opened, or the document cannot be started → RejectedNothingWritten;
/// - every byte written and the document closed → Accepted (with the spooler job id);
/// - anything that fails after the first successful write, or a short write that cannot be completed →
///   Indeterminate (the job becomes Unknown; it is never retried here);
/// - a failure before any byte was written is RejectedNothingWritten only if the document could be aborted.
/// "Accepted" means the Windows spooler holds the job. It does not mean a label came out.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsRawSpooler(string queue, Guid erpPrinterId, Action<string> log, bool retain = true) : ISpooler
{
    private const int Chunk = 64 * 1024;

    /// <summary>Spooler job ids of documents submitted by this process (diagnostics; completion is read from the ledger, see SpoolerWatch).</summary>
    public Dictionary<Guid, int> Submitted { get; } = [];

    public SpoolResult Submit(SpoolRequest request)
    {
        if (request.PrinterId != erpPrinterId) return new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: "PRINTER_NOT_SELECTED");
        if (request.Payload.Length == 0) return new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: "EMPTY_PAYLOAD");

        if (!Winspool.OpenPrinter(queue, out var printer, IntPtr.Zero))
            return Fail(SpoolOutcome.RejectedNothingWritten, "PRINTER_OPEN_FAILED");

        var written = 0;
        var docStarted = false;
        try
        {
            var doc = new Winspool.DocInfo1 { DocName = Winspool.DocName(request.JobId), OutputFile = null, Datatype = "RAW" };
            var spoolJob = Winspool.StartDocPrinter(printer, 1, ref doc);
            if (spoolJob == 0) return Fail(SpoolOutcome.RejectedNothingWritten, "SPOOLER_STARTDOC_FAILED");
            docStarted = true;
            // Before any byte: the job cannot finish and vanish before we read "printed". Refusal only costs evidence (job may end Unknown).
            if (retain && !Winspool.Retain(printer, spoolJob)) log($"spooler: retain refused for job {spoolJob} (win32 {Marshal.GetLastWin32Error()}); completion may not be observable");
            if (!Winspool.StartPagePrinter(printer)) return AbortBeforeWrite(printer, "SPOOLER_STARTPAGE_FAILED");

            using var pin = request.Payload.Pin();
            unsafe
            {
                var start = (IntPtr)pin.Pointer;
                while (written < request.Payload.Length)
                {
                    var count = Math.Min(Chunk, request.Payload.Length - written);
                    if (!Winspool.WritePrinter(printer, start + written, count, out var done) || done <= 0)
                        return written == 0 ? AbortBeforeWrite(printer, "SPOOLER_WRITE_FAILED") : Fail(SpoolOutcome.Indeterminate, "SPOOLER_PARTIAL_WRITE");
                    written += done; // a short write is continued from where it stopped
                }
            }

            if (!Winspool.EndPagePrinter(printer)) return Fail(SpoolOutcome.Indeterminate, "SPOOLER_ENDPAGE_FAILED");
            docStarted = false;
            if (!Winspool.EndDocPrinter(printer)) return Fail(SpoolOutcome.Indeterminate, "SPOOLER_ENDDOC_FAILED");
            Submitted[request.JobId] = spoolJob;
            return new SpoolResult(SpoolOutcome.Accepted, spoolJob.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            if (docStarted && written > 0) Winspool.EndDocPrinter(printer); // release the handle state; outcome is already Indeterminate
            Winspool.ClosePrinter(printer);
        }
    }

    private SpoolResult AbortBeforeWrite(IntPtr printer, string code) =>
        Winspool.AbortPrinter(printer) ? Fail(SpoolOutcome.RejectedNothingWritten, code) : Fail(SpoolOutcome.Indeterminate, code + "_ABORT_FAILED");

    private SpoolResult Fail(SpoolOutcome outcome, string code)
    {
        log($"spooler: {code} (win32 {Marshal.GetLastWin32Error()}) → {outcome}");
        return new SpoolResult(outcome, ErrorCode: code);
    }
}
