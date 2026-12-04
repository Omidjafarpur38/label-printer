using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabelPrinter.Agent.Core.Updates;

/// <summary>Everything the guard needs from the machine, so the decision logic can be tested without processes or Windows.</summary>
public interface IGuardHost
{
    DateTimeOffset Now { get; }
    void Sleep(TimeSpan duration);
    bool InstallerRunning(string installerName);
    bool AgentRunning();
    HealthReport? ReadHealth();
    /// <summary>Asks the program to stop and waits. True when no program process remains.</summary>
    bool StopAgent(TimeSpan wait);
    bool StartAgent(string appDir);
    /// <summary>Version of the program files currently in <paramref name="appDir"/>; null if unreadable.</summary>
    string? InstalledVersion(string appDir);
    /// <summary>Called once when the guard's work is finished (any final state): removes whatever was registered to resume it after a reboot.</summary>
    void Finished();
}

public sealed record GuardOptions(
    TimeSpan Poll, TimeSpan InstallerWait, TimeSpan HealthWindow, TimeSpan StaleAfter, int RequiredCycles,
    TimeSpan StopWait, int RestoreAttempts, TimeSpan RestoreDelay, TimeSpan StartGrace, TimeSpan CleanExitPoll, TimeSpan MaxWatch)
{
    public static GuardOptions Production => new(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), 6, TimeSpan.FromSeconds(45), 20, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromHours(24));
}

/// <summary>What the control window shows after an update did not stick. Plain data; no addresses, no secrets.</summary>
public sealed record UpdateOutcome(UpdateState State, string FromVersion, string ToVersion, string Reason, DateTimeOffset At);

public static class UpdateOutcomes
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private static string OutcomePath(string dataDir) => Path.Combine(TransactionStore.Dir(dataDir), "last-outcome.json");
    private static string BlockedPath(string dataDir) => Path.Combine(TransactionStore.Dir(dataDir), "blocked-versions.json");

    public static void Write(string dataDir, UpdateOutcome o)
    {
        Directory.CreateDirectory(TransactionStore.Dir(dataDir));
        File.WriteAllBytes(OutcomePath(dataDir), JsonSerializer.SerializeToUtf8Bytes(o, Json));
    }

    public static UpdateOutcome? Read(string dataDir)
    {
        try { return File.Exists(OutcomePath(dataDir)) ? JsonSerializer.Deserialize<UpdateOutcome>(File.ReadAllBytes(OutcomePath(dataDir)), Json) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Versions that were installed and rolled back. They are never offered again, otherwise the program would loop update → rollback.</summary>
    public static IReadOnlyList<string> Blocked(string dataDir)
    {
        try { return File.Exists(BlockedPath(dataDir)) ? JsonSerializer.Deserialize<List<string>>(File.ReadAllBytes(BlockedPath(dataDir))) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public static void Block(string dataDir, string version)
    {
        var list = Blocked(dataDir).ToList();
        if (!list.Contains(version, StringComparer.Ordinal)) list.Add(version);
        Directory.CreateDirectory(TransactionStore.Dir(dataDir));
        File.WriteAllBytes(BlockedPath(dataDir), JsonSerializer.SerializeToUtf8Bytes(list));
    }
}

/// <summary>
/// The supervisor of one update. It is started by the OLD program from the backed-up copy of the old files, so a new version
/// that cannot even start still gets rolled back. It never touches the data directory except its own update/ folder: the print journal
/// and payloads stay exactly as the programs left them (a rollback must not restore an older ledger).
/// Rollback is refused (state RollbackBlocked, nothing changed) when the previous version could not read the journal as it now is.
/// </summary>
public sealed class UpdateGuard(string dataDir, IGuardHost host, GuardOptions options, Action<string> log)
{
    private string JournalPath => Path.Combine(dataDir, "journal.lpj");

    public UpdateState Run()
    {
        var final = RunCore();
        if (final is UpdateState.Healthy or UpdateState.RolledBack or UpdateState.RollbackBlocked or UpdateState.Abandoned) host.Finished();
        return final;
    }

    private UpdateState RunCore()
    {
        if (TransactionStore.Load(dataDir) is not { IsTerminal: false } txn) return TransactionStore.Load(dataDir)?.State ?? UpdateState.Abandoned;
        if (txn.State == UpdateState.RollingBack) return Rollback(txn, txn.Reason ?? "RESUMED");
        if (txn.State == UpdateState.Staged && WaitForInstaller(txn) is { } early) return early;
        // A guard that starts (or restarts, e.g. after a reboot) gives the new version a fresh window instead of judging it by an old deadline.
        TransactionStore.Update(dataDir, t => t.State == UpdateState.Installed ? t with { DeadlineAt = host.Now + options.HealthWindow } : null);
        return Watch();
    }

    /// <summary>Returns a final state when the update ended here, null when the new version is installed and should be watched.</summary>
    private UpdateState? WaitForInstaller(UpdateTransaction txn)
    {
        // The guard is started just BEFORE the installer, so "not running" at the first look means "not started yet", not "finished".
        // It only concludes the installer is done after seeing it run, or after seeing the new files, or after a grace period.
        var until = host.Now + options.InstallerWait;
        var seen = false;
        while (host.Now < until)
        {
            if (host.InstallerRunning(txn.InstallerName)) seen = true;
            else if (seen || host.InstalledVersion(txn.AppDir) == txn.ToVersion || host.Now - txn.StartedAt >= options.StartGrace) break;
            host.Sleep(options.Poll);
        }
        if (host.InstallerRunning(txn.InstallerName)) { log("the installer is still running after the wait limit; the guard does nothing"); return TransactionStore.Load(dataDir)?.State ?? txn.State; }

        if (host.InstalledVersion(txn.AppDir) == txn.ToVersion)
        {
            var now = host.Now;
            TransactionStore.Transition(dataDir, UpdateState.Installed, also: t => t with { InstalledAt = t.InstalledAt ?? now, DeadlineAt = now + options.HealthWindow });
            log($"version {txn.ToVersion} is installed; watching it for {options.HealthWindow.TotalSeconds:F0}s");
            return null;
        }
        // The installer ended and the new version is not there: either it never changed anything, or it stopped half way.
        var manifest = ProgramBackup.ReadManifest(txn.BackupDir);
        var diff = manifest is null ? ["backup manifest unreadable"] : ProgramBackup.Diff(txn.AppDir, manifest);
        if (diff.Count == 0)
        {
            TransactionStore.Transition(dataDir, UpdateState.Abandoned, "INSTALLER_DID_NOT_CHANGE_ANYTHING");
            if (txn.AgentWasRunning && !host.AgentRunning()) host.StartAgent(txn.AppDir); // the installer had stopped it
            log("the installer ended without replacing anything; the previous version continues");
            return UpdateState.Abandoned;
        }
        return Rollback(txn, "INSTALLER_FAILED");
    }

    private UpdateState Watch()
    {
        var startAttempted = false;
        var sawCleanExit = false;
        while (true)
        {
            if (TransactionStore.Load(dataDir) is not { } txn) return UpdateState.Abandoned;
            if (txn.State == UpdateState.Healthy) { CleanBackup(txn); return UpdateState.Healthy; }
            if (txn.State != UpdateState.Installed && txn.State != UpdateState.Staged) return txn.State;
            if (txn.State == UpdateState.Staged && host.InstalledVersion(txn.AppDir) == txn.ToVersion)
                txn = TransactionStore.Transition(dataDir, UpdateState.Installed, also: t => t with { InstalledAt = host.Now, DeadlineAt = t.DeadlineAt ?? host.Now + options.HealthWindow }) ?? txn;

            var report = host.ReadHealth();
            var running = host.AgentRunning();
            // The installer normally starts the new program. If nothing is running and nothing has reported after a grace period, start it
            // once ourselves; a failure to run is then judged like any other (no report by the deadline).
            if (!startAttempted && !running && (report is null || report.Version != txn.ToVersion) && txn.InstalledAt is { } at && host.Now - at >= options.StartGrace)
            {
                startAttempted = true;
                log("the new version was not started by the installer; starting it once");
                host.StartAgent(txn.AppDir);
            }
            var verdict = HealthEvaluator.Evaluate(report, txn, host.Now, running, options.StaleAfter, options.RequiredCycles);
            if (sawCleanExit && verdict.Verdict != HealthVerdict.CleanExit)
            {
                // The program was started again after a normal exit: it gets a fresh window.
                sawCleanExit = false;
                var fresh = host.Now + options.HealthWindow;
                txn = TransactionStore.Update(dataDir, t => t with { DeadlineAt = fresh }) ?? txn;
                verdict = HealthEvaluator.Evaluate(report, txn, host.Now, running, options.StaleAfter, options.RequiredCycles);
            }
            switch (verdict.Verdict)
            {
                case HealthVerdict.Healthy:
                    if (TransactionStore.Transition(dataDir, UpdateState.Healthy, "HEALTHY", clock: null) is not null) { CleanBackup(txn); return UpdateState.Healthy; }
                    break; // lost a race with a rollback that someone else started: re-read
                case HealthVerdict.CleanExit:
                    // Closed normally before health was proven: not a failure. Keep the backup and keep watching (slowly) for the next start.
                    if (!sawCleanExit) log(verdict.Reason + "; waiting for the next start");
                    sawCleanExit = true;
                    if (txn.InstalledAt is { } ia && host.Now - ia > options.MaxWatch) { log("watch limit reached; the backup is kept"); return UpdateState.Installed; }
                    host.Sleep(options.CleanExitPoll);
                    continue;
                case HealthVerdict.Unhealthy:
                    log($"the new version is not healthy: {verdict.Reason}");
                    return Rollback(txn, verdict.Reason);
            }
            host.Sleep(options.Poll);
        }
    }

    private UpdateState Rollback(UpdateTransaction txn, string reason)
    {
        // Refuses (null) if the program already proved itself in the meantime.
        var rolling = txn.State == UpdateState.RollingBack ? txn : TransactionStore.Transition(dataDir, UpdateState.RollingBack, reason);
        if (rolling is null) return TransactionStore.Load(dataDir)?.State ?? UpdateState.Healthy;

        // restartInstalled: the guard may have stopped the program; when the files are untouched the installed (new) version is the only one
        // that can read the journal, so it is started again rather than leaving the PC with no agent. After a failed restore the folder may be
        // mixed, so nothing is started.
        UpdateState Blocked(string why, bool restartInstalled = true)
        {
            TransactionStore.Transition(dataDir, UpdateState.RollbackBlocked, why);
            UpdateOutcomes.Write(dataDir, new(UpdateState.RollbackBlocked, txn.FromVersion, txn.ToVersion, why, host.Now));
            log("rollback blocked: " + why + " (the data directory was not touched; the backup is kept)");
            if (restartInstalled && txn.AgentWasRunning && !host.AgentRunning()) host.StartAgent(txn.AppDir);
            return UpdateState.RollbackBlocked;
        }

        if (!host.StopAgent(options.StopWait) && !host.StopAgent(options.StopWait)) return Blocked("AGENT_WOULD_NOT_STOP");

        // The previous version must be able to read the journal as it is NOW (the new version may have written to it, or changed its format).
        var probe = JournalProbe.Check(JournalPath);
        if (probe is JournalHealth.UnsupportedFormat) return Blocked("JOURNAL_NEWER_THAN_PREVIOUS_VERSION");
        if (probe is JournalHealth.Corrupt) return Blocked("JOURNAL_UNREADABLE_BY_BOTH_VERSIONS");
        if (probe is JournalHealth.Locked) return Blocked("JOURNAL_LOCKED");

        try { ProgramBackup.Restore(txn.BackupDir, txn.AppDir, options.RestoreAttempts, options.RestoreDelay, host.Sleep); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Blocked("RESTORE_FAILED: " + ex.Message, restartInstalled: false); }

        if (txn.AgentWasRunning) host.StartAgent(txn.AppDir);
        UpdateOutcomes.Block(dataDir, txn.ToVersion);
        UpdateOutcomes.Write(dataDir, new(UpdateState.RolledBack, txn.FromVersion, txn.ToVersion, reason, host.Now));
        TransactionStore.Transition(dataDir, UpdateState.RolledBack, reason);
        CleanBackup(txn);
        log($"rolled back to {txn.FromVersion} ({reason}); {txn.ToVersion} will not be offered again");
        return UpdateState.RolledBack;
    }

    private void CleanBackup(UpdateTransaction txn)
    {
        try { if (Directory.Exists(txn.BackupDir)) Directory.Delete(txn.BackupDir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("backup folder could not be removed: " + ex.Message); }
    }
}
