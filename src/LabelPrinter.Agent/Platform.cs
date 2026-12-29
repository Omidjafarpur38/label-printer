using System.Diagnostics;
using System.Runtime.Versioning;
using LabelPrinter.Agent.Core;
using LabelPrinter.Agent.Core.Printing;
using LabelPrinter.Agent.Core.Runtime;
using LabelPrinter.Agent.Core.Spooling;
using LabelPrinter.Agent.Windows;
using Microsoft.Win32;

namespace LabelPrinter.Agent;

/// <summary>Everything that touches the operating system, so that the service and the UI can be tested without it.</summary>
/// <summary>What the Windows driver says about the printer: its resolution (dots per inch) and the page size it is set to, in mm.</summary>
internal sealed record DriverPage(int Dpi, double WidthMm, double HeightMm);

/// <summary>What the Windows queue says about the printer itself (not about one job).</summary>
internal enum PrinterAvailability { Ready, Offline, PaperOut, Paused, Error }

internal interface IPlatform
{
    /// <summary>False only for the development stand-in, which has no real queues to check.</summary>
    bool RequiresExistingQueue { get; }
    IReadOnlyList<string> Queues();
    /// <param name="retain">Keep the job listed after it prints so completion can be read (ledger jobs); false for test prints.</param>
    ISpooler CreateSpooler(PrinterSelection printer, Guid erpPrinterId, Action<string> log, bool retain = true);
    /// <summary>Read access to the OS queue for completion/disappearance (see SpoolerWatch).</summary>
    ISpoolerQueue SpoolerQueue { get; }
    /// <summary>Asks the OS queue to delete one job, matched by queue, OS job id and our document name. A request, not a confirmation.</summary>
    bool DeleteSpoolerJob(string queue, string spoolerRef, Guid jobId);
    /// <summary>One calibration page through the page printer's driver (A4/A5).</summary>
    SpoolResult PrintTestPage(PrinterSelection printer, Guid jobId, Action<string> log);
    /// <summary>The queue's driver name, for a language guess. May block on a network queue: call off the request thread.</summary>
    string? DriverName(string queue);
    /// <summary>The driver's own resolution and current page (label) size, or null if the driver cannot be asked. Off the request thread.</summary>
    DriverPage? DriverPage(string queue);
    /// <summary>Whether the queue can print right now (printer on and connected). Null when unknown. May block: call off the request thread.</summary>
    PrinterAvailability? Availability(string queue);
    bool AutostartEnabled { get; }
    void SetAutostart(bool enabled);
    void OpenWindow(string url, string profileDir);
    /// <summary>Starts an already verified installer and returns at once (the installer stops this program itself).</summary>
    bool LaunchInstaller(string path, string arguments);
    /// <summary>Starts the update guard (a copy of the previous version's program) detached, so it outlives this program. False if it could not be started.</summary>
    bool LaunchGuard(string exePath, string arguments);
    /// <summary>Registers (or, with null, removes) a one-shot command that resumes the guard at the next logon if a reboot interrupts an update.</summary>
    void SetGuardRunOnce(string? commandLine);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsPlatform : IPlatform
{
    public bool RequiresExistingQueue => true;
    public IReadOnlyList<string> Queues() => Winspool.PrinterNames();

    public ISpooler CreateSpooler(PrinterSelection printer, Guid erpPrinterId, Action<string> log, bool retain = true) =>
        new WindowsRawSpooler(printer.Queue, erpPrinterId, log, retain);

    public ISpoolerQueue SpoolerQueue { get; } = new WindowsSpoolerQueue();

    /// <summary>Deletes only after re-reading the job: same queue, same id, our document name, not yet complete (no reused id is ever hit).</summary>
    public bool DeleteSpoolerJob(string queue, string spoolerRef, Guid jobId) =>
        int.TryParse(spoolerRef, out var id) && Winspool.Probe(queue, id, Winspool.DocName(jobId)).Kind == SpoolProbeKind.Pending && Winspool.DeleteJob(queue, id);

    public SpoolResult PrintTestPage(PrinterSelection printer, Guid jobId, Action<string> log) =>
        PagePrinter.PrintTestPage(printer.Queue, printer.Paper ?? PaperSizes.A4, jobId, log);

    public string? DriverName(string queue) => Winspool.DriverName(queue);
    public DriverPage? DriverPage(string queue) => PagePrinter.DriverPage(queue);
    public PrinterAvailability? Availability(string queue) => Winspool.Availability(queue);

    private sealed class WindowsSpoolerQueue : ISpoolerQueue
    {
        public SpoolProbe Probe(string queue, string spoolerRef, Guid jobId) =>
            int.TryParse(spoolerRef, out var id) ? Winspool.Probe(queue, id, Winspool.DocName(jobId)) : new(SpoolProbeKind.Gone, "no_windows_job_id");

        public void Release(string queue, string spoolerRef, Guid jobId)
        {
            // Only a job retained by us after it printed; the probe re-checks the document name first.
            if (int.TryParse(spoolerRef, out var id) && Winspool.Probe(queue, id, Winspool.DocName(jobId)).Kind == SpoolProbeKind.Completed) Winspool.ReleaseRetained(queue, id);
        }
    }

    public bool AutostartEnabled => Autostart.Current() is not null;

    public void SetAutostart(bool enabled)
    {
        if (!enabled) { Autostart.Disable(); return; }
        var exe = Path.Combine(AppContext.BaseDirectory, "LabelPrinterAgentBg.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("background program not found", exe);
        Autostart.Enable(exe);
    }

    /// <summary>
    /// Opens the page in an app-mode browser window (no address bar, own taskbar entry, own profile), preferring
    /// Microsoft Edge, which ships with Windows 10/11. Falls back to Chrome, then to the default browser.
    /// </summary>
    public bool LaunchInstaller(string path, string arguments)
    {
        try
        {
            // The installer was verified (size + SHA-256 against the signed manifest) by UpdateService just before.
            var info = new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)! };
            using var p = Process.Start(info);
            return p is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return false; }
    }

    public bool LaunchGuard(string exePath, string arguments)
    {
        try
        {
            var info = new ProcessStartInfo(exePath, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exePath)! };
            using var p = Process.Start(info);
            return p is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return false; }
    }

    public const string GuardRunOnceValue = "LabelPrinterAgentUpdateGuard";

    public void SetGuardRunOnce(string? commandLine)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce");
        if (commandLine is null) key.DeleteValue(GuardRunOnceValue, throwOnMissingValue: false);
        else key.SetValue(GuardRunOnceValue, commandLine);
    }

    public void OpenWindow(string url, string profileDir)
    {
        var browser = FindBrowser();
        if (browser is null)
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return;
        }
        var psi = new ProcessStartInfo(browser) { UseShellExecute = false };
        psi.ArgumentList.Add("--app=" + url);
        psi.ArgumentList.Add("--user-data-dir=" + profileDir);
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        psi.ArgumentList.Add("--disable-features=Translate");
        psi.ArgumentList.Add("--disable-translate");
        psi.ArgumentList.Add("--disable-infobars");
        psi.ArgumentList.Add("--disable-extensions");
        psi.ArgumentList.Add($"--window-size={PanelWindow.Width},{PanelWindow.Height}");
        var existing = PanelWindow.VisiblePanels();
        using var launch = Process.Start(psi);
        if (launch != null) PanelWindow.FitNewPanel(existing);
    }

    private static string? FindBrowser()
    {
        foreach (var exe in new[] { "msedge.exe", "chrome.exe" })
        {
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
                if (key?.GetValue(null) is string path && File.Exists(path)) return path;
            }
        }
        foreach (var path in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
        })
            if (File.Exists(path)) return path;
        return null;
    }
}

/// <summary>Stand-in for development off Windows (LPAGENT_DEV_INSECURE=1): fake queue, discarding spooler.</summary>
internal sealed class DevPlatform : IPlatform
{
    private bool _autostart;
    public bool RequiresExistingQueue => false;
    public IReadOnlyList<string> Queues() => ["Dev Queue"];
    public ISpooler CreateSpooler(PrinterSelection printer, Guid erpPrinterId, Action<string> log, bool retain = true) => new DevDiscardSpooler(log);
    public ISpoolerQueue SpoolerQueue { get; } = new NoQueue();
    public bool DeleteSpoolerJob(string queue, string spoolerRef, Guid jobId) => false;
    public SpoolResult PrintTestPage(PrinterSelection printer, Guid jobId, Action<string> log) => new(SpoolOutcome.RejectedNothingWritten, ErrorCode: "NO_PAGE_PRINTER_OFF_WINDOWS");
    public string? DriverName(string queue) => null;
    public DriverPage? DriverPage(string queue) => null;
    public PrinterAvailability? Availability(string queue) => PrinterAvailability.Ready;

    /// <summary>The discarding dev spooler keeps nothing, so its jobs are never listed: they stay "in the queue" (no evidence either way).</summary>
    private sealed class NoQueue : ISpoolerQueue
    {
        public SpoolProbe Probe(string queue, string spoolerRef, Guid jobId) => new(SpoolProbeKind.Unavailable);
        public void Release(string queue, string spoolerRef, Guid jobId) { }
    }
    public bool AutostartEnabled => _autostart;
    public void SetAutostart(bool enabled) => _autostart = enabled;
    public void OpenWindow(string url, string profileDir) => Console.WriteLine("open " + url);
    public bool LaunchInstaller(string path, string arguments) => false;
    public bool LaunchGuard(string exePath, string arguments) => false;
    public void SetGuardRunOnce(string? commandLine) { }
}
