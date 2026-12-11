using System.Security.Cryptography;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Jobs;
using LabelPrinter.Agent.Core.Runtime;
using LabelPrinter.Agent.Core.Journal;
using LabelPrinter.Agent.Core.Tests.Fakes;
using LabelPrinter.Agent.Core.Tests.Harness;
using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent.Core.Tests;

/// <summary>
/// A temporary installation (program folder with a version file) next to a data directory, plus the real backup / transaction / guard
/// code over real files. Everything that needs Windows (process control, the installer, DPAPI, file locks held by a live exe) is replaced
/// by <see cref="FakeGuardHost"/>; those parts are NOT proven by these tests.
/// </summary>
internal sealed class UpdateBench : IDisposable
{
    private sealed class Plain : ISecretProtector
    {
        public byte[] Protect(ReadOnlySpan<byte> plain) => plain.ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> protectedBytes) => protectedBytes.ToArray();
    }

    public readonly string Root = Path.Combine(Path.GetTempPath(), "lp-upd-" + Guid.NewGuid().ToString("N"));
    public string Data => Path.Combine(Root, "data");
    public string App => Path.Combine(Root, "app");
    public string Journal => Path.Combine(Data, "journal.lpj");
    public readonly ManualClock Clock;
    public readonly TestPlatform Platform = new();
    public readonly AgentHost Host;
    public readonly FileLog Log;

    public UpdateBench(DateTimeOffset? start = null)
    {
        Clock = new ManualClock(start ?? Rig.T0);
        Directory.CreateDirectory(Data); Directory.CreateDirectory(App);
        Host = new AgentHost(Data, new Plain());
        Log = new FileLog(Data, echo: false);
        File.WriteAllText(Path.Combine(App, "unins000.exe"), "uninstaller written by the installer"); // not part of any version
        WriteVersion("1.0.0");
    }

    /// <summary>Writes the files of a version the way an installer would: overwrites shared files, adds and removes some.</summary>
    public void WriteVersion(string v)
    {
        File.WriteAllText(Path.Combine(App, "VERSION"), v);
        File.WriteAllText(Path.Combine(App, UpdateRecovery.GuardExeName), "agent " + v);
        File.WriteAllText(Path.Combine(App, "LabelPrinterAgentBg"), "background " + v);
        File.WriteAllText(Path.Combine(App, "Core.dll"), "core " + v);
        Directory.CreateDirectory(Path.Combine(App, "lib"));
        var old = Path.Combine(App, "lib", "x.dll"); var added = Path.Combine(App, "new.dll");
        if (v.StartsWith('1')) { File.WriteAllText(old, "x " + v); File.Delete(added); }
        else { File.Delete(old); File.WriteAllText(added, "new " + v); }
    }

    public Dictionary<string, string> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.Ordinal))
            .ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f))));

    public UpdateOptions Options(string current = "1.0.0", Func<string, long>? free = null) =>
        new(new Uri("https://updates.invalid"), [], current, TimeSpan.FromHours(1), TimeSpan.FromHours(1), AppDir: App, FreeBytes: free ?? (_ => long.MaxValue));

    /// <summary>The real "before the installer" step: backup, transaction, guard launch.</summary>
    public (ActionResult Result, string Installer) Prepare(string to, string from = "1.0.0")
    {
        var installer = Path.Combine(Root, $"LabelPrinterAgent-{to}-win-x64-setup.exe");
        File.WriteAllText(installer, "installer " + to);
        var offer = new UpdateOffer(to, Path.GetFileName(installer), 10, new string('a', 64), Clock.Now, "");
        return (UpdateRecovery.Prepare(Host, Platform, Log, offer, installer, Options(from), Clock), installer);
    }

    public HealthReport Report(string version, int cycles, Func<HealthReport, HealthReport>? edit = null, string? exit = null)
    {
        var r = new HealthReport
        {
            Version = version, Pid = 4242, At = Clock.Now, StartedAt = Clock.Now - TimeSpan.FromSeconds(cycles * 5), Journal = JournalHealth.Ok, SettingsReadable = true,
            Credential = CredentialStoreHealth.Ok, Ui = UiHealth.Ok, Worker = "Running", Printer = PrinterHealth.Ok, ErpReachable = true, OkCycles = cycles, Exit = exit,
        };
        return edit?.Invoke(r) ?? r;
    }

    public GuardOptions Guard => new(TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), 6, TimeSpan.FromSeconds(45), 3,
        TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromHours(24));

    public UpdateGuard NewGuard(FakeGuardHost h) => new(Data, h, Guard, m => Log.Write("guard: " + m));

    // ---- print jobs, in the real journal and payload store of the data directory ----
    public static readonly Guid Accepted = Rig.JobId(1), Submitted = Rig.JobId(2), Unknown = Rig.JobId(3);

    private JobLedger OpenLedger() => JobLedger.Open(new FileJournalStore(Journal), new FileBlobStore(Path.Combine(Data, "payloads")), Rig.Agent, "https://erp.test", new ManualClock(Rig.T0), new SequentialIds().Next, out _);

    /// <summary>One job never submitted, one handed to the spooler, one whose outcome is unknown.</summary>
    public void CreateJobs()
    {
        using var ledger = OpenLedger();
        var spooler = new FakeSpooler();
        foreach (var n in new[] { 1, 2, 3 }) { var p = Rig.Payload(n); Check.Equal(AcceptOutcome.AcceptedNew, ledger.Accept(Rig.Envelope(p, n), p).Outcome, "fixture job " + n); }
        Check.Equal(SubmitOutcome.SpoolerInvoked, ledger.Submit(Submitted, spooler).Outcome, "job 2 reaches the spooler");
        Check.Equal(SubmitOutcome.SpoolerInvoked, ledger.Submit(Unknown, spooler).Outcome, "job 3 reaches the spooler");
        ledger.MarkUnknown(Unknown, "TEST_OUTCOME_UNKNOWN");
        Check.Equal(2, spooler.Submissions.Count, "two jobs were submitted before the update");
    }

    public JobLedger Reopen() => OpenLedger();

    /// <summary>What a later start would find: states, owed acknowledgements and whether the payload of the never-submitted job survived.</summary>
    public string JobSummary()
    {
        using var ledger = OpenLedger();
        var states = string.Join(",", ledger.Jobs().OrderBy(j => j.Key.JobId).Select(j => $"{j.Key.JobId.ToString("N")[..8]}={j.State}"));
        return $"{states}; accepts owed {ledger.PendingAccepts().Count}; events owed {ledger.PendingEvents().Count}";
    }

    public byte[] JournalBytes() => File.ReadAllBytes(Journal);
    public Dictionary<string, string> PayloadSnapshot() => Directory.Exists(Path.Combine(Data, "payloads")) ? Snapshot(Path.Combine(Data, "payloads")) : [];

    public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch (IOException) { } }
}

internal sealed class FakeGuardHost(UpdateBench b) : IGuardHost
{
    private readonly DateTimeOffset _start = b.Clock.Now;
    public int InstallerBusyPolls;
    public Action? OnInstallerFinished;
    public bool AgentRunningFlag;
    public List<string> Started = [];
    public int StopCalls, FinishedCalls;
    public bool StopSucceeds = true;
    public Func<DateTimeOffset, HealthReport?> Health = _ => null;
    public Action<DateTimeOffset>? OnSleep;

    public DateTimeOffset Now => b.Clock.Now;
    public void Sleep(TimeSpan d)
    {
        b.Clock.Advance(d);
        if (b.Clock.Now - _start > TimeSpan.FromHours(48)) throw new InvalidOperationException("the guard did not finish: test would loop forever");
        OnSleep?.Invoke(b.Clock.Now);
    }
    /// <summary>When set, each call to InstallerRunning returns the next value; once exhausted the installer is done.</summary>
    public Queue<bool>? InstallerSequence;
    public bool InstallerRunning(string installerName)
    {
        if (InstallerSequence is not null)
        {
            if (InstallerSequence.Count > 0) return InstallerSequence.Dequeue();
            OnInstallerFinished?.Invoke(); OnInstallerFinished = null;
            return false;
        }
        if (InstallerBusyPolls > 0) { InstallerBusyPolls--; if (InstallerBusyPolls == 0) { OnInstallerFinished?.Invoke(); OnInstallerFinished = null; } return InstallerBusyPolls > 0; }
        OnInstallerFinished?.Invoke(); OnInstallerFinished = null;
        return false;
    }
    public bool AgentRunning() => AgentRunningFlag;
    public HealthReport? ReadHealth() => Health(Now);
    public bool StopAgent(TimeSpan wait) { StopCalls++; if (StopSucceeds) AgentRunningFlag = false; return StopSucceeds; }
    public bool StartAgent(string appDir) { Started.Add(InstalledVersion(appDir) ?? "?"); AgentRunningFlag = true; return true; }
    public string? InstalledVersion(string appDir) => File.Exists(Path.Combine(appDir, "VERSION")) ? File.ReadAllText(Path.Combine(appDir, "VERSION")) : null;
    public void Finished() => FinishedCalls++;
}

public sealed class ProgramBackupTests
{
    [Test] public void BackupAndRestoreRoundTripRemovesFilesTheNewVersionAdded()
    {
        using var b = new UpdateBench();
        var before = b.Snapshot(b.App);
        var manifest = ProgramBackup.Create(b.App, Path.Combine(b.Root, "bk"), "1.0.0");
        Check.Equal(0, ProgramBackup.Verify(Path.Combine(b.Root, "bk")).Count, "a fresh backup verifies");
        Check.True(manifest.Files.Count == before.Count && manifest.Files.All(f => before[f.Path] == f.Sha256), "manifest hashes equal the files");
        b.WriteVersion("2.0.0");
        Check.True(File.Exists(Path.Combine(b.App, "new.dll")) && !File.Exists(Path.Combine(b.App, "lib", "x.dll")), "the 'installer' changed the set of files");
        ProgramBackup.Restore(Path.Combine(b.Root, "bk"), b.App, 3, TimeSpan.Zero);
        var after = b.Snapshot(b.App);
        Check.True(before.Count == after.Count && before.All(kv => after.TryGetValue(kv.Key, out var h) && h == kv.Value), "every file is back, byte for byte");
        Check.True(!File.Exists(Path.Combine(b.App, "new.dll")), "a file only the new version had is gone");
    }

    [Test] public void InstallerOwnedUninstallerFilesAreNeverBackedUpOrTouched()
    {
        using var b = new UpdateBench();
        var manifest = ProgramBackup.Create(b.App, Path.Combine(b.Root, "bk"), "1.0.0");
        Check.True(!manifest.Files.Any(f => f.Path.StartsWith("unins", StringComparison.Ordinal)), "unins* is not in the backup");
        File.WriteAllText(Path.Combine(b.App, "unins000.exe"), "uninstaller of the NEW version");
        b.WriteVersion("2.0.0");
        ProgramBackup.Restore(Path.Combine(b.Root, "bk"), b.App, 3, TimeSpan.Zero);
        Check.Equal("uninstaller of the NEW version", File.ReadAllText(Path.Combine(b.App, "unins000.exe")), "the installer's own file was left alone");
    }

    [Test] public void ATamperedBackupIsRefusedBeforeAnythingIsChanged()
    {
        using var b = new UpdateBench();
        var bk = Path.Combine(b.Root, "bk");
        ProgramBackup.Create(b.App, bk, "1.0.0");
        b.WriteVersion("2.0.0");
        var current = b.Snapshot(b.App);
        File.WriteAllText(Path.Combine(bk, "files", "Core.dll"), "tampered");
        var threw = false;
        try { ProgramBackup.Restore(bk, b.App, 3, TimeSpan.Zero); } catch (BackupInvalidException) { threw = true; }
        Check.True(threw, "restore refuses a backup that does not verify");
        var now = b.Snapshot(b.App);
        Check.True(current.Count == now.Count && current.All(kv => now[kv.Key] == kv.Value), "the program folder was not touched");
    }

    [Test] public void AnInterruptedBackupNeverCountsAsABackup()
    {
        using var b = new UpdateBench();
        var bk = Path.Combine(b.Root, "bk");
        // File.Copy must fail half way through. A standard Windows account may not create symbolic links (no SeCreateSymbolicLinkPrivilege),
        // so on Windows a file held open without sharing is used; elsewhere a dangling symbolic link.
        FileStream? held = null;
        if (OperatingSystem.IsWindows()) held = new FileStream(Path.Combine(b.App, "locked.dll"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        else File.CreateSymbolicLink(Path.Combine(b.App, "dangling.dll"), Path.Combine(b.Root, "does-not-exist"));
        var threw = false;
        try { ProgramBackup.Create(b.App, bk, "1.0.0"); } catch (IOException) { threw = true; }
        finally { held?.Dispose(); }
        Check.True(threw, "creating the backup failed");
        Check.True(!Directory.Exists(bk), "no backup folder appears for a failed backup (only a .partial folder, which nothing reads)");
        Check.True(ProgramBackup.Verify(bk).Count > 0, "and a missing backup does not verify");
    }

    [Test] public void ARestoreThatCannotFinishThrowsInsteadOfClaimingSuccess()
    {
        using var b = new UpdateBench();
        var bk = Path.Combine(b.Root, "bk");
        ProgramBackup.Create(b.App, bk, "1.0.0");
        b.WriteVersion("2.0.0");
        var blocker = Path.Combine(b.App, "lib", "x.dll"); Directory.CreateDirectory(blocker); File.WriteAllText(Path.Combine(blocker, "occupied"), "x"); // a path the restore cannot replace
        var threw = false;
        try { ProgramBackup.Restore(bk, b.App, 3, TimeSpan.Zero); } catch (IOException) { threw = true; }
        Check.True(threw, "an error, not a silent partial restore");
    }
}

public sealed class UpdateTransactionTests
{
    private static UpdateTransaction New(string dir, UpdateState s = UpdateState.Staged) =>
        new(Guid.NewGuid(), "1.0.0", "2.0.0", "setup", dir, Path.Combine(dir, "bk"), true, s, Rig.T0);

    [Test] public void TransitionsFollowTheTableAndAFinalStateCannotBeUndone()
    {
        using var b = new UpdateBench();
        Check.True(TransactionStore.TryCreate(b.Data, New(b.App)), "created");
        Check.True(!TransactionStore.TryCreate(b.Data, New(b.App)), "a second attempt is refused while one is open");
        Check.True(TransactionStore.Transition(b.Data, UpdateState.Healthy) is null, "Staged cannot jump to Healthy");
        Check.True(TransactionStore.Transition(b.Data, UpdateState.Installed) is not null, "Staged -> Installed");
        Check.True(TransactionStore.Transition(b.Data, UpdateState.Healthy, "HEALTHY") is { FinishedAt: not null }, "Installed -> Healthy stamps the end");
        Check.True(TransactionStore.Transition(b.Data, UpdateState.RollingBack) is null, "Healthy can never be rolled back");
        Check.True(TransactionStore.TryCreate(b.Data, New(b.App)), "after a final state a new attempt may start");
    }

    [Test] public void HealthyAndRollingBackRaceHasExactlyOneWinner()
    {
        for (var i = 0; i < 40; i++)
        {
            using var b = new UpdateBench();
            TransactionStore.TryCreate(b.Data, New(b.App, UpdateState.Installed));
            UpdateTransaction? healthy = null, rolling = null;
            var t1 = Task.Run(() => healthy = TransactionStore.Transition(b.Data, UpdateState.Healthy));
            var t2 = Task.Run(() => rolling = TransactionStore.Transition(b.Data, UpdateState.RollingBack, "X"));
            Task.WaitAll(t1, t2);
            Check.True((healthy is null) != (rolling is null), $"exactly one of Healthy/RollingBack won (iteration {i})");
            Check.Equal(healthy is not null ? UpdateState.Healthy : UpdateState.RollingBack, TransactionStore.Load(b.Data)!.State, "the stored state is the winner's");
        }
    }

    [Test] public void AnUnreadableTransactionFileIsNeverAReasonToAct()
    {
        using var b = new UpdateBench();
        Directory.CreateDirectory(TransactionStore.Dir(b.Data));
        File.WriteAllText(TransactionStore.FilePath(b.Data), "{ not json");
        Check.True(TransactionStore.Load(b.Data) is null, "treated as no transaction");
        var host = new FakeGuardHost(b);
        Check.Equal(UpdateState.Abandoned, b.NewGuard(host).Run(), "the guard does nothing");
        Check.True(host.StopCalls == 0 && host.Started.Count == 0, "it stopped and started nothing");
    }
}

public sealed class HealthEvaluationTests
{
    private static readonly UpdateTransaction Txn = new(Guid.NewGuid(), "1.0.0", "2.0.0", "setup", "/app", "/bk", true, UpdateState.Installed, Rig.T0)
    { InstalledAt = Rig.T0, DeadlineAt = Rig.T0.AddMinutes(5) };

    private static HealthReport R(Func<HealthReport, HealthReport>? edit = null, int cycles = 6)
    {
        var r = new HealthReport { Version = "2.0.0", Pid = 1, At = Rig.T0.AddMinutes(1), StartedAt = Rig.T0, Journal = JournalHealth.Ok, Credential = CredentialStoreHealth.Ok, Ui = UiHealth.Ok, OkCycles = cycles };
        return edit?.Invoke(r) ?? r;
    }

    private static HealthResult Eval(HealthReport? r, double minutes = 1, bool running = true) =>
        HealthEvaluator.Evaluate(r, Txn, Rig.T0.AddMinutes(minutes), running, TimeSpan.FromSeconds(30), 6);

    [Test] public void AnOfflinePrinterAnErpOutageAndARefusedCredentialAreNeverBinaryFaults()
    {
        var environments = new (string Name, Func<HealthReport, HealthReport> Edit)[]
        {
            ("printer missing", r => new HealthReport { Version = r.Version, Pid = r.Pid, At = r.At, OkCycles = r.OkCycles, Journal = r.Journal, Credential = r.Credential, Ui = r.Ui, Printer = PrinterHealth.Missing, Worker = "PrinterMissing" }),
            ("no printer selected", r => new HealthReport { Version = r.Version, Pid = r.Pid, At = r.At, OkCycles = r.OkCycles, Journal = r.Journal, Credential = r.Credential, Ui = r.Ui, Printer = PrinterHealth.NotSelected }),
            ("ERP unreachable", r => new HealthReport { Version = r.Version, Pid = r.Pid, At = r.At, OkCycles = r.OkCycles, Journal = r.Journal, Credential = r.Credential, Ui = r.Ui, ErpReachable = false }),
            ("credential refused by the ERP", r => new HealthReport { Version = r.Version, Pid = r.Pid, At = r.At, OkCycles = r.OkCycles, Journal = r.Journal, Credential = r.Credential, Ui = r.Ui, CredentialRejected = true }),
            ("not paired yet", r => new HealthReport { Version = r.Version, Pid = r.Pid, At = r.At, OkCycles = r.OkCycles, Journal = JournalHealth.NotPresent, Credential = CredentialStoreHealth.NotPaired, Ui = r.Ui }),
            ("journal held by another instance", r => new HealthReport { Version = r.Version, Pid = r.Pid, At = r.At, OkCycles = r.OkCycles, Journal = JournalHealth.Locked, Credential = r.Credential, Ui = r.Ui }),
        };
        foreach (var (name, edit) in environments)
        {
            Check.Equal(0, HealthEvaluator.BinaryFaults(R(edit)).Count, name + ": no binary fault");
            Check.Equal(HealthVerdict.Healthy, Eval(R(edit)).Verdict, name + ": still healthy once enough cycles passed");
            Check.Equal(HealthVerdict.Pending, Eval(R(edit, cycles: 2)).Verdict, name + ": while counting cycles it is pending, never unhealthy");
        }
    }

    [Test] public void EveryBinaryFaultIsUnhealthyWithItsOwnCode()
    {
        void Case(string code, Func<HealthReport, HealthReport> edit)
        {
            var res = Eval(R(edit, cycles: 6));
            Check.Equal(HealthVerdict.Unhealthy, res.Verdict, code + " verdict");
            Check.Equal(code, res.Reason, code + " reason");
        }
        HealthReport With(HealthReport r, JournalHealth? j = null, bool? settings = null, CredentialStoreHealth? c = null, UiHealth? ui = null, bool? worker = null) => new()
        {
            Version = r.Version, Pid = r.Pid, At = r.At, OkCycles = r.OkCycles, Journal = j ?? r.Journal, SettingsReadable = settings ?? r.SettingsReadable,
            Credential = c ?? r.Credential, Ui = ui ?? r.Ui, WorkerFailed = worker ?? r.WorkerFailed,
        };
        Case("JOURNAL_UNREADABLE", r => With(r, j: JournalHealth.Corrupt));
        Case("JOURNAL_FORMAT_UNSUPPORTED", r => With(r, j: JournalHealth.UnsupportedFormat));
        Case("SETTINGS_UNREADABLE", r => With(r, settings: false));
        Case("CREDENTIAL_STORE_UNREADABLE", r => With(r, c: CredentialStoreHealth.Unreadable));
        Case("UI_FAILED", r => With(r, ui: UiHealth.Failed));
        Case("WORKER_FAILED", r => With(r, worker: true));
    }

    [Test] public void MissingStaleAndFinishedReportsAreJudgedByTheirOwnRules()
    {
        Check.Equal(HealthVerdict.Pending, Eval(null, 1).Verdict, "no report yet, inside the window");
        Check.True(Eval(null, 6) is { Verdict: HealthVerdict.Unhealthy, Reason: "NO_HEALTH_REPORT" }, "no report at the deadline");
        Check.True(Eval(R(r => new HealthReport { Version = "1.0.0", At = r.At, OkCycles = 99 }), 6) is { Verdict: HealthVerdict.Unhealthy, Reason: "NO_HEALTH_REPORT" }, "a report of the OLD version proves nothing about the new one");
        Check.True(Eval(R(cycles: 2), minutes: 3, running: false) is { Verdict: HealthVerdict.Unhealthy, Reason: "PROCESS_EXITED" }, "report stale and no process: it crashed");
        Check.Equal(HealthVerdict.Pending, Eval(R(cycles: 2), minutes: 3, running: true).Verdict, "stale but the process is alive: wait");
        Check.Equal(HealthVerdict.CleanExit, Eval(R(r => new HealthReport { Version = "2.0.0", At = r.At, OkCycles = 2, Exit = "clean" }, 2), 3, running: false).Verdict, "a normal quit is not a crash");
        Check.True(Eval(R(cycles: 2), minutes: 6, running: true) is { Verdict: HealthVerdict.Unhealthy, Reason: "NOT_HEALTHY_BY_DEADLINE" }, "alive but never got healthy");
    }
}
