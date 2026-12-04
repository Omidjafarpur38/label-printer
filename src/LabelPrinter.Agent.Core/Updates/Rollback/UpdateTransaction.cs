using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabelPrinter.Agent.Core.Updates;

public enum UpdateState
{
    /// <summary>Backup of the running version exists and the guard was started; the installer is about to run / running.</summary>
    Staged,
    /// <summary>The new version's files are in place and it has been started; its health is being watched.</summary>
    Installed,
    /// <summary>The new version proved itself. Terminal; the backup is deleted.</summary>
    Healthy,
    /// <summary>The guard decided to restore the previous version and is doing it.</summary>
    RollingBack,
    /// <summary>The previous version is back. Terminal.</summary>
    RolledBack,
    /// <summary>Rollback was needed but is unsafe or failed (journal in a newer format, agent will not stop, restore error). Nothing is hidden: needs a person.</summary>
    RollbackBlocked,
    /// <summary>The installer never changed anything. Terminal.</summary>
    Abandoned,
}

/// <summary>One update attempt, persisted in the data directory so that the guard, the new program and the old program agree on it.</summary>
public sealed record UpdateTransaction(
    Guid Id, string FromVersion, string ToVersion, string InstallerName, string AppDir, string BackupDir,
    bool AgentWasRunning, UpdateState State, DateTimeOffset StartedAt)
{
    public int Schema { get; init; } = 1;
    public DateTimeOffset? InstalledAt { get; init; }
    public DateTimeOffset? DeadlineAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public string? Reason { get; init; }

    public bool IsTerminal => State is UpdateState.Healthy or UpdateState.RolledBack or UpdateState.RollbackBlocked or UpdateState.Abandoned;
}

/// <summary>
/// The transaction file with a lock file around every read-modify-write. The program and the guard are different processes
/// and both may change the state; the transition table decides who wins (e.g. "Healthy" and "RollingBack" cannot both happen).
/// </summary>
public static class TransactionStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private static readonly Dictionary<UpdateState, UpdateState[]> Allowed = new()
    {
        [UpdateState.Staged] = [UpdateState.Installed, UpdateState.Abandoned, UpdateState.RollingBack],
        [UpdateState.Installed] = [UpdateState.Healthy, UpdateState.RollingBack],
        [UpdateState.RollingBack] = [UpdateState.RolledBack, UpdateState.RollbackBlocked, UpdateState.RollingBack],
        [UpdateState.Healthy] = [],
        [UpdateState.RolledBack] = [],
        [UpdateState.RollbackBlocked] = [],
        [UpdateState.Abandoned] = [],
    };

    public static string Dir(string dataDir) => Path.Combine(dataDir, "update");
    public static string FilePath(string dataDir) => Path.Combine(Dir(dataDir), "transaction.json");
    private static string LockPath(string dataDir) => Path.Combine(Dir(dataDir), "transaction.lock");

    /// <summary>Null when there is none or it cannot be read (an unreadable file is never a reason to act).</summary>
    public static UpdateTransaction? Load(string dataDir)
    {
        try { return File.Exists(FilePath(dataDir)) ? JsonSerializer.Deserialize<UpdateTransaction>(File.ReadAllBytes(FilePath(dataDir)), Json) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static FileStream Lock(string dataDir)
    {
        Directory.CreateDirectory(Dir(dataDir));
        for (var i = 0; ; i++)
        {
            try { return new FileStream(LockPath(dataDir), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1); }
            catch (IOException) when (i < 100) { Thread.Sleep(20); }
        }
    }

    private static void Write(string dataDir, UpdateTransaction t)
    {
        var path = FilePath(dataDir);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(JsonSerializer.SerializeToUtf8Bytes(t, Json));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Starts a new transaction. Refused while another one is still open.</summary>
    public static bool TryCreate(string dataDir, UpdateTransaction t)
    {
        using var _ = Lock(dataDir);
        if (Load(dataDir) is { IsTerminal: false }) return false;
        Write(dataDir, t);
        return true;
    }

    /// <summary>
    /// Applies <paramref name="change"/> under the lock. Returns the stored transaction, or null if there is none or the change was
    /// refused (not allowed by the transition table, or <paramref name="change"/> returned null).
    /// </summary>
    public static UpdateTransaction? Update(string dataDir, Func<UpdateTransaction, UpdateTransaction?> change)
    {
        using var _ = Lock(dataDir);
        if (Load(dataDir) is not { } current) return null;
        var next = change(current);
        if (next is null) return null;
        if (next.State != current.State && !Allowed[current.State].Contains(next.State)) return null;
        if (next.State == current.State && current.IsTerminal) return null;
        Write(dataDir, next);
        return next;
    }

    public static UpdateTransaction? Transition(string dataDir, UpdateState to, string? reason = null, Func<UpdateTransaction, UpdateTransaction>? also = null, TimeProvider? clock = null) =>
        Update(dataDir, t =>
        {
            var n = also is null ? t : also(t);
            n = n with { State = to, Reason = reason ?? n.Reason };
            return n.IsTerminal ? n with { FinishedAt = (clock ?? TimeProvider.System).GetUtcNow() } : n;
        });
}
