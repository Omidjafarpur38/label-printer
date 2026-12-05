namespace LabelPrinter.Agent.Core.Printing;

public sealed record Resolution(string? Queue, string? ErrorCode)
{
    public bool Ok => Queue is not null;
}

/// <summary>
/// Picks the queue for a job: the job's own printer, else the machine default. A named printer that is not installed
/// or not reported usable is an error; there is deliberately no fallback to another queue, because a label on the
/// wrong printer is worse than a failed job.
/// </summary>
public static class PrinterResolver
{
    public static Resolution Resolve(string? requested, string? machineDefault, IReadOnlyCollection<string> installed, Func<string, bool>? isUsable = null)
    {
        var name = string.IsNullOrWhiteSpace(requested) ? machineDefault : requested;
        if (string.IsNullOrWhiteSpace(name)) return new Resolution(null, "PRINTER_NOT_SELECTED");
        var match = installed.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        if (match is null) return new Resolution(null, "PRINTER_NOT_INSTALLED");
        if (isUsable is not null && !isUsable(match)) return new Resolution(null, "PRINTER_UNAVAILABLE");
        return new Resolution(match, null);
    }
}
