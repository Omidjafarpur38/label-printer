using System.Text.Json;
using System.Text.Json.Serialization;
using LabelPrinter.Agent.Core.Journal;

namespace LabelPrinter.Agent.Core.Updates;

public enum JournalHealth { Ok, NotPresent, Locked, Corrupt, UnsupportedFormat }
public enum CredentialStoreHealth { Ok, NotPaired, Unreadable }
public enum UiHealth { NotApplicable, Ok, Failed }
public enum PrinterHealth { Ok, NotSelected, Missing, Unknown }

/// <summary>
/// What a running program tells the guard. Two groups, and the split is the whole point:
/// <list type="bullet">
/// <item><b>Binary health</b> (can the new program read its own data and run?): journal, settings, credential store, UI, worker crash.
/// A failure here is evidence that the NEW FILES are bad, so the guard may roll back.</item>
/// <item><b>Environment</b> (printer, ERP, whether the ERP accepts the credential): informational. Never a reason to roll back,
/// because the previous version would see exactly the same offline printer or ERP outage.</item>
/// </list>
/// </summary>
public sealed class HealthReport
{
    public int Schema { get; init; } = 1;
    public string Version { get; init; } = "";
    public int Pid { get; init; }
    public DateTimeOffset At { get; init; }
    public DateTimeOffset StartedAt { get; init; }

    // binary health
    public JournalHealth Journal { get; init; }
    public bool SettingsReadable { get; init; } = true;
    public CredentialStoreHealth Credential { get; init; }
    public UiHealth Ui { get; init; }
    public bool WorkerFailed { get; init; }

    // environment (informational)
    public string Worker { get; init; } = "";
    public PrinterHealth Printer { get; init; }
    public bool ErpReachable { get; init; }
    public bool CredentialRejected { get; init; }

    /// <summary>Consecutive reporting ticks in which no binary fault was seen.</summary>
    public int OkCycles { get; init; }
    /// <summary>"clean" when the program was asked to quit and did so; absent after a crash.</summary>
    public string? Exit { get; init; }
}

public enum HealthVerdict { Pending, Healthy, Unhealthy, CleanExit }

public sealed record HealthResult(HealthVerdict Verdict, string Reason);

public static class HealthStore
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    public static string FilePath(string dataDir) => Path.Combine(TransactionStore.Dir(dataDir), "health.json");

    public static void Write(string dataDir, HealthReport report)
    {
        Directory.CreateDirectory(TransactionStore.Dir(dataDir));
        var path = FilePath(dataDir);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(report, Json));
        File.Move(tmp, path, overwrite: true);
    }

    public static HealthReport? Read(string dataDir)
    {
        try { return File.Exists(FilePath(dataDir)) ? JsonSerializer.Deserialize<HealthReport>(File.ReadAllBytes(FilePath(dataDir)), Json) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
}

public static class HealthEvaluator
{
    /// <summary>Stable codes for binary faults only. Printer, ERP and credential acceptance can never appear here.</summary>
    public static IReadOnlyList<string> BinaryFaults(HealthReport r)
    {
        var faults = new List<string>();
        if (r.Journal == JournalHealth.Corrupt) faults.Add("JOURNAL_UNREADABLE");
        if (r.Journal == JournalHealth.UnsupportedFormat) faults.Add("JOURNAL_FORMAT_UNSUPPORTED");
        if (!r.SettingsReadable) faults.Add("SETTINGS_UNREADABLE");
        if (r.Credential == CredentialStoreHealth.Unreadable) faults.Add("CREDENTIAL_STORE_UNREADABLE");
        if (r.Ui == UiHealth.Failed) faults.Add("UI_FAILED");
        if (r.WorkerFailed) faults.Add("WORKER_FAILED");
        return faults;
    }

    /// <summary>
    /// The guard's judgement. <paramref name="agentRunning"/> is whether the program process exists; <paramref name="staleAfter"/> how long a
    /// report may be silent while it does.
    /// </summary>
    public static HealthResult Evaluate(HealthReport? report, UpdateTransaction txn, DateTimeOffset now, bool agentRunning, TimeSpan staleAfter, int requiredCycles)
    {
        var deadlinePassed = txn.DeadlineAt is { } d && now >= d;
        if (report is null || report.Version != txn.ToVersion)
            return deadlinePassed ? new(HealthVerdict.Unhealthy, "NO_HEALTH_REPORT") : new(HealthVerdict.Pending, "waiting for the new version's first report");

        if (BinaryFaults(report) is { Count: > 0 } faults) return new(HealthVerdict.Unhealthy, faults[0]);
        if (report.Exit == "clean") return new(HealthVerdict.CleanExit, "the program was closed normally before health was proven");
        if (report.OkCycles >= requiredCycles) return new(HealthVerdict.Healthy, "healthy");
        if (!agentRunning && now - report.At > staleAfter) return new(HealthVerdict.Unhealthy, "PROCESS_EXITED");
        return deadlinePassed ? new(HealthVerdict.Unhealthy, "NOT_HEALTHY_BY_DEADLINE") : new(HealthVerdict.Pending, "collecting healthy cycles");
    }
}

/// <summary>Read-only look at the journal, used to decide whether a rollback is safe. Never writes, never takes an exclusive lock.</summary>
public static class JournalProbe
{
    public static JournalHealth Check(string journalPath)
    {
        if (!File.Exists(journalPath)) return JournalHealth.NotPresent;
        byte[] data;
        try
        {
            using var fs = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            data = new byte[fs.Length];
            fs.ReadExactly(data);
        }
        catch (IOException) { return JournalHealth.Locked; }
        try { JournalCodec.Decode(data); return JournalHealth.Ok; }
        catch (JournalCorruptException ex) { return ex.UnsupportedVersion ? JournalHealth.UnsupportedFormat : JournalHealth.Corrupt; }
    }
}
