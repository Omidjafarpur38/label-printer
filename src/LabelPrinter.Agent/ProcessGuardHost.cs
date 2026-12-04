using System.Diagnostics;
using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent;

/// <summary>The real machine behind <see cref="UpdateGuard"/>. Windows behaviour (named event, process names, file locks) is only verifiable on Windows.</summary>
internal sealed class ProcessGuardHost(AgentHost host, TimeProvider clock, Action<string> log) : IGuardHost
{
    public DateTimeOffset Now => clock.GetUtcNow();
    public void Sleep(TimeSpan duration) => Thread.Sleep(duration);

    public bool InstallerRunning(string installerName) => Process.GetProcessesByName(installerName).Length > 0;

    public bool AgentRunning() => host.InstanceRunning();

    public HealthReport? ReadHealth() => HealthStore.Read(host.DataDir);

    public bool StopAgent(TimeSpan wait)
    {
        if (!host.InstanceRunning() && !host.IsRunning()) return true;
        host.SignalStop(); // same graceful path as the installer: the agent finishes its current ERP/spooler call, then exits
        var until = Now + wait;
        while (Now < until && (host.InstanceRunning() || host.IsRunning())) Thread.Sleep(250);
        if (!host.InstanceRunning() && !host.IsRunning()) return true;
        // Last resort, only for programs of this installation. A job caught between "submitting" and the spooler's answer becomes
        // UNKNOWN on the next start and is never printed again automatically.
        log("the agent did not stop in time; ending its process");
        foreach (var name in new[] { "LabelPrinterAgentBg", "LabelPrinterAgent" })
            foreach (var p in Process.GetProcessesByName(name))
                using (p) { if (p.Id != Environment.ProcessId) { try { p.Kill(); p.WaitForExit(5000); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } } }
        Thread.Sleep(500);
        return !host.InstanceRunning() && !host.IsRunning();
    }

    public bool StartAgent(string appDir)
    {
        var exe = Path.Combine(appDir, OperatingSystem.IsWindows() ? "LabelPrinterAgentBg.exe" : "LabelPrinterAgentBg");
        if (!File.Exists(exe)) return false;
        try
        {
            var info = new ProcessStartInfo(exe, "--background") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = appDir };
            info.Environment["LPAGENT_DATA_DIR"] = host.DataDir;
            using var p = Process.Start(info);
            return p is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return false; }
    }

    public void Finished()
    {
        if (OperatingSystem.IsWindows()) { try { new WindowsPlatform().SetGuardRunOnce(null); } catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { } }
    }

    public string? InstalledVersion(string appDir)
    {
        // Always the managed assembly: its informational version is exactly what AgentHost.Version reports. The apphost .exe is a native stub whose
        // version resource is not guaranteed to carry it.
        var dll = Path.Combine(appDir, "LabelPrinterAgent.dll");
        try { return FileVersionInfo.GetVersionInfo(dll).ProductVersion?.Split('+')[0]; }
        catch (Exception ex) when (ex is IOException or FileNotFoundException) { return null; }
    }
}
