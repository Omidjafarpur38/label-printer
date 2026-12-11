using System.Text.Json;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Jobs;
using LabelPrinter.Agent.Core.Runtime;
using LabelPrinter.Agent.Core.Journal;
using LabelPrinter.Agent.Core.Tests.Fakes;
using LabelPrinter.Agent.Core.Tests.Harness;
using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent.Core.Tests;

/// <summary>
/// The update guard against real files and the real print journal, with the machine (processes, installer, clock) scripted.
/// What these prove: the decisions, the restore, and that the data directory is never rolled back. What they cannot prove: real process
/// control, a real installer, locked files, DPAPI, autostart: see docs/flow-print/update-rollback.md "Needs a real Windows device".
/// </summary>
public sealed class RollbackGuardTests
{
    /// <summary>Prepare (real), let the "installer" replace the files with <paramref name="to"/>, and return the host that scripts the rest.</summary>
    private static FakeGuardHost Staged(UpdateBench b, string to = "2.0.0")
    {
        var (res, _) = b.Prepare(to);
        Check.True(res.Ok, "prepare: " + res.Message);
        var host = new FakeGuardHost(b) { AgentRunningFlag = true, InstallerBusyPolls = 2 };
        host.OnInstallerFinished = () => { b.WriteVersion(to); host.AgentRunningFlag = false; }; // the installer stops the old program and replaces the files
        return host;
    }

    private static void AssertProgramIs(UpdateBench b, Dictionary<string, string> expected, string what)
    {
        var now = b.Snapshot(b.App);
        Check.True(now.Count == expected.Count && expected.All(kv => now.TryGetValue(kv.Key, out var h) && h == kv.Value), what);
    }

    [Test] public void AHealthyUpdateWithAnOfflinePrinterAndNoErpIsNotRolledBack()
    {
        using var b = new UpdateBench();
        b.CreateJobs();
        var host = Staged(b);
        DateTimeOffset? installedAt = null;
        host.Health = now =>
        {
            installedAt ??= now;
            var cycles = (int)((now - installedAt.Value).TotalSeconds / 5);
            // The new program is fine; the printer is gone and the ERP cannot be reached the whole time.
            return cycles == 0 ? null : b.Report("2.0.0", cycles, r => new HealthReport
            {
                Version = r.Version, Pid = r.Pid, At = r.At, StartedAt = r.StartedAt, Journal = JournalHealth.Ok, Credential = CredentialStoreHealth.Ok, Ui = UiHealth.Ok, OkCycles = r.OkCycles,
                Worker = "PrinterMissing", Printer = PrinterHealth.Missing, ErpReachable = false,
            });
        };
        host.OnInstallerFinished += () => { };
        var final = b.NewGuard(host).Run();

        Check.Equal(UpdateState.Healthy, final, "the update stands");
        Check.Equal("2.0.0", File.ReadAllText(Path.Combine(b.App, "VERSION")), "the new version is still installed");
        Check.Equal(0, host.Started.Count, "nothing was restarted");
        Check.True(!Directory.Exists(Path.Combine(TransactionStore.Dir(b.Data), "backup-1.0.0")), "the backup was removed once the new version proved itself");
        Check.Equal(1, host.FinishedCalls, "the resume-after-reboot registration is cleared");
        Check.Equal(0, UpdateOutcomes.Blocked(b.Data).Count, "nothing is blocked");
        Check.True(UpdateOutcomes.Read(b.Data) is null, "no 'rolled back' message");
    }

    [Test] public void ANewVersionThatNeverStartsIsRolledBackAndNoPrintJobIsLostOrRepeated()
    {
        using var b = new UpdateBench();
        b.CreateJobs();
        var v1 = b.Snapshot(b.App);
        var journalBefore = b.JournalBytes();
        var payloadsBefore = b.PayloadSnapshot();
        var summaryBefore = b.JobSummary();
        var host = Staged(b);                                  // installer replaces everything; the new program never reports
        var final = b.NewGuard(host).Run();

        Check.Equal(UpdateState.RolledBack, final, "rolled back");
        Check.Equal("NO_HEALTH_REPORT", TransactionStore.Load(b.Data)!.Reason!, "reason is recorded");
        AssertProgramIs(b, v1, "the previous version's files are back, byte for byte");
        Check.Equal("1.0.0", File.ReadAllText(Path.Combine(b.App, "VERSION")), "and it reports the old version");
        Check.True(host.Started.Count == 2 && host.Started[0] == "2.0.0" && host.Started[1] == "1.0.0", "the guard first gave the new version one start (the installer had not started it), then started the previous version after the rollback: " + string.Join(",", host.Started));
        Check.True(journalBefore.AsSpan().SequenceEqual(b.JournalBytes()), "the print journal is byte-identical: the guard never touched it");
        var payloadsAfter = b.PayloadSnapshot();
        Check.True(payloadsBefore.Count == payloadsAfter.Count && payloadsBefore.All(kv => payloadsAfter[kv.Key] == kv.Value), "payloads untouched");
        Check.Equal(summaryBefore, b.JobSummary(), "same job states, same owed acknowledgements");

        // What the restored program does next: the never-submitted job prints exactly once, the others are never printed again.
        var spooler = new FakeSpooler();
        using (var ledger = b.Reopen())
        {
            Check.Equal(SubmitOutcome.NotSubmittable, ledger.Submit(UpdateBench.Submitted, spooler).Outcome, "a job already handed to the spooler is not submitted again");
            Check.Equal(SubmitOutcome.NotSubmittable, ledger.Submit(UpdateBench.Unknown, spooler).Outcome, "a job with unknown outcome is never printed automatically");
            Check.Equal(SubmitOutcome.SpoolerInvoked, ledger.Submit(UpdateBench.Accepted, spooler).Outcome, "the job that never reached the printer proceeds");
            Check.Equal(SubmitOutcome.NotSubmittable, ledger.Submit(UpdateBench.Accepted, spooler).Outcome, "and only once");
        }
        Check.Equal(1, spooler.Submissions.Count, "exactly one physical submission after the rollback");

        Check.True(UpdateOutcomes.Blocked(b.Data).Contains("2.0.0"), "the bad version is never offered again");
        Check.Equal(UpdateState.RolledBack, UpdateOutcomes.Read(b.Data)!.State, "the control window can say what happened");
        Check.Equal(1, host.FinishedCalls, "registration cleared");
        Check.True(!Directory.Exists(Path.Combine(TransactionStore.Dir(b.Data), "backup-1.0.0")), "backup removed after a successful rollback");
    }

    [Test] public void RecordsTheFailedVersionWroteBeforeItWasRolledBackAreKeptNotReplacedByAnOlderLedger()
    {
        using var b = new UpdateBench();
        b.CreateJobs();
        var host = Staged(b);
        host.Health = now => null;
        var wrote = false;
        host.OnSleep = _ =>
        {   // the new version ran for a moment and accepted one more job into the real journal
            if (wrote || !File.Exists(Path.Combine(b.App, "new.dll"))) return;
            wrote = true;
            using var ledger = b.Reopen();
            var p = Rig.Payload(4); Check.Equal(AcceptOutcome.AcceptedNew, ledger.Accept(Rig.Envelope(p, 4), p).Outcome, "the new version accepted job 4");
        };
        var before = b.JobSummary();
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.RolledBack, final, "rolled back");
        Check.True(wrote, "the scenario really wrote during the failed update");
        var after = b.JobSummary();
        Check.True(after.Contains("00000004=Accepted", StringComparison.Ordinal) || after.Split(',').Length == 4, "job 4 is still in the ledger after the rollback: " + after);
        Check.True(after != before, "the journal is the NEWER one (an older copy was not restored over it)");
    }

    [Test] public void ACrashAfterStartingIsRolledBack()
    {
        using var b = new UpdateBench();
        var host = Staged(b);
        HealthReport? last = null; // the new program reported twice, then its process vanished: the last report never gets newer
        host.Health = now => File.Exists(Path.Combine(b.App, "new.dll")) ? last ??= b.Report("2.0.0", 2) : null;
        host.OnInstallerFinished += () => host.AgentRunningFlag = false;
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.RolledBack, final, "rolled back");
        Check.Equal("PROCESS_EXITED", TransactionStore.Load(b.Data)!.Reason!, "judged as a crash");
    }

    [Test] public void ABinaryFaultRollsBackWhenThePreviousVersionCanReadTheJournal()
    {
        using var b = new UpdateBench();
        b.CreateJobs();
        var summary = b.JobSummary();
        var host = Staged(b);
        host.AgentRunningFlag = false;
        host.Health = now => File.Exists(Path.Combine(b.App, "new.dll"))
            ? b.Report("2.0.0", 0, r => new HealthReport { Version = r.Version, Pid = r.Pid, At = r.At, StartedAt = r.StartedAt, Journal = JournalHealth.Corrupt, Credential = r.Credential, Ui = r.Ui }) : null;
        host.OnInstallerFinished += () => host.AgentRunningFlag = true;
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.RolledBack, final, "rolled back");
        Check.Equal("JOURNAL_UNREADABLE", TransactionStore.Load(b.Data)!.Reason!, "the new version could not read a journal the old one reads fine: its files are the problem");
        Check.Equal(summary, b.JobSummary(), "jobs intact");
    }

    [Test] public void AJournalInANewerFormatBlocksTheRollbackAndTouchesNothing()
    {
        using var b = new UpdateBench();
        b.CreateJobs();
        var host = Staged(b, "2.0.0");
        host.Health = now => null;
        host.OnSleep = _ =>
        {   // the new version migrated the journal to a format version 2
            if (JournalProbe.Check(b.Journal) == JournalHealth.UnsupportedFormat) return;
            var bytes = b.JournalBytes();
            var d = JournalCodec.Decode(bytes);
            var entry = new JournalEntry { V = 2, N = d.Entries.Count, T = JournalEntry.Header, At = Rig.T0, AgentId = Rig.Agent };
            File.WriteAllBytes(b.Journal, [.. bytes, .. JournalCodec.Encode(entry, d.LastHash, out var _hash)]);
        };
        var final = b.NewGuard(host).Run();
        var v2 = b.Snapshot(b.App);
        var journal = b.JournalBytes();
        Check.Equal(UpdateState.RollbackBlocked, final, "blocked, not forced");
        Check.Equal("JOURNAL_NEWER_THAN_PREVIOUS_VERSION", TransactionStore.Load(b.Data)!.Reason!, "reason");
        Check.Equal("2.0.0", File.ReadAllText(Path.Combine(b.App, "VERSION")), "the new version stays: only it can read the journal");
        Check.True(Directory.Exists(Path.Combine(TransactionStore.Dir(b.Data), "backup-1.0.0")), "the backup is kept");
        Check.True(host.Started.Count >= 1 && host.Started.All(v => v == "2.0.0") && host.AgentRunningFlag, "only the installed (new) version was ever started, and it is running again at the end, so the PC is not left without an agent: " + string.Join(",", host.Started));
        Check.True(journal.AsSpan().SequenceEqual(b.JournalBytes()) && v2.Count == b.Snapshot(b.App).Count, "nothing changed after the decision");
        Check.Equal(UpdateState.RollbackBlocked, UpdateOutcomes.Read(b.Data)!.State, "the window says it needs a person");
        Check.Equal(0, UpdateOutcomes.Blocked(b.Data).Count, "(the version is not marked as rolled back: it was not)");
        Check.Equal(1, host.FinishedCalls, "registration cleared");
        // and the old program would indeed have refused, not started with an empty ledger
        var refused = false;
        try { using var l = b.Reopen(); } catch (JournalCorruptException ex) { refused = ex.UnsupportedVersion; }
        Check.True(refused, "the ledger refuses a journal it cannot read; it never starts empty");
    }

    [Test] public void ADamagedJournalBlocksTheRollbackToo()
    {
        using var b = new UpdateBench();
        b.CreateJobs();
        var host = Staged(b);
        host.Health = now => null;
        host.OnSleep = _ => { var bytes = b.JournalBytes(); if (bytes[40] == 0x5A) return; bytes[40] = 0x5A; File.WriteAllBytes(b.Journal, bytes); };
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.RollbackBlocked, final, "blocked");
        Check.Equal("JOURNAL_UNREADABLE_BY_BOTH_VERSIONS", TransactionStore.Load(b.Data)!.Reason!, "a rollback cannot repair damage");
        Check.Equal("2.0.0", File.ReadAllText(Path.Combine(b.App, "VERSION")), "files untouched");
    }

    [Test] public void AnAgentThatWillNotStopBlocksTheRollbackAndIsNotTornDown()
    {
        using var b = new UpdateBench();
        var host = Staged(b);
        host.Health = now => null;
        host.OnInstallerFinished += () => { host.AgentRunningFlag = true; host.StopSucceeds = false; };
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.RollbackBlocked, final, "blocked");
        Check.Equal("AGENT_WOULD_NOT_STOP", TransactionStore.Load(b.Data)!.Reason!, "reason");
        Check.Equal("2.0.0", File.ReadAllText(Path.Combine(b.App, "VERSION")), "no file was replaced under a running program");
    }

    [Test] public void ARestoreThatFailsIsReportedAsBlockedAndTheBackupIsKept()
    {
        using var b = new UpdateBench();
        var host = Staged(b);
        host.Health = now => null;
        host.OnInstallerFinished += () => { Directory.CreateDirectory(Path.Combine(b.App, "lib", "x.dll")); File.WriteAllText(Path.Combine(b.App, "lib", "x.dll", "o"), "x"); };
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.RollbackBlocked, final, "blocked");
        Check.True(TransactionStore.Load(b.Data)!.Reason!.StartsWith("RESTORE_FAILED", StringComparison.Ordinal), "reason names the failure");
        Check.True(Directory.Exists(Path.Combine(TransactionStore.Dir(b.Data), "backup-1.0.0")), "the backup is kept for manual recovery");
        Check.True(host.Started.Count <= 1 && host.Started.All(v => v == "2.0.0") && !host.Started.Contains("1.0.0"), "after the failed restore nothing is started from the possibly mixed folder (only the earlier grace-period start of the new version exists): " + string.Join(",", host.Started));
    }

    [Test] public void AnInstallerThatFailedHalfWayIsRolledBack()
    {
        using var b = new UpdateBench();
        b.CreateJobs();
        var v1 = b.Snapshot(b.App);
        var (res, _) = b.Prepare("2.0.0"); Check.True(res.Ok, "prepare");
        var host = new FakeGuardHost(b) { InstallerBusyPolls = 1 };
        host.OnInstallerFinished = () => { File.WriteAllText(Path.Combine(b.App, "Core.dll"), "half written"); File.WriteAllText(Path.Combine(b.App, "stray.dll"), "x"); }; // VERSION still says 1.0.0
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.RolledBack, final, "rolled back");
        Check.Equal("INSTALLER_FAILED", TransactionStore.Load(b.Data)!.Reason!, "reason");
        AssertProgramIs(b, v1, "the folder equals the backup again");
    }

    [Test] public void AGuardThatLooksBeforeTheInstallerHasStartedDoesNotMistakeThatForFinished()
    {
        // The real order is: start the guard, then start the installer. The guard's first looks find no installer process yet.
        using var b = new UpdateBench();
        var (res, _) = b.Prepare("2.0.0"); Check.True(res.Ok, "prepare");
        var host = new FakeGuardHost(b) { AgentRunningFlag = true, InstallerSequence = new Queue<bool>([false, false, true, true, false]) };
        host.OnInstallerFinished = () => { b.WriteVersion("2.0.0"); host.AgentRunningFlag = false; };
        DateTimeOffset? at = null;
        host.Health = now => File.Exists(Path.Combine(b.App, "new.dll")) ? b.Report("2.0.0", Math.Max(1, (int)((now - (at ??= now)).TotalSeconds / 5) + 1)) : null;
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.Healthy, final, "the update was supervised to the end instead of being abandoned at the first look");
        Check.Equal("2.0.0", File.ReadAllText(Path.Combine(b.App, "VERSION")), "new version kept");
    }

    [Test] public void AnInstallerThatNeverAppearsIsAbandonedOnlyAfterTheGracePeriod()
    {
        using var b = new UpdateBench();
        var (res, _) = b.Prepare("2.0.0"); Check.True(res.Ok, "prepare");
        var host = new FakeGuardHost(b) { AgentRunningFlag = true, InstallerSequence = new Queue<bool>() };
        var polls = 0; host.OnSleep = _ => polls++;
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.Abandoned, final, "nothing ever replaced the files");
        Check.True(polls >= 15, "it waited out the grace period (about a minute of polls) before giving up: " + polls);
    }

    [Test] public void AnInstallerThatChangedNothingIsAbandonedAndTheOldAgentIsRestarted()
    {
        using var b = new UpdateBench();
        var v1 = b.Snapshot(b.App);
        var (res, _) = b.Prepare("2.0.0"); Check.True(res.Ok, "prepare");
        var host = new FakeGuardHost(b) { InstallerBusyPolls = 1, AgentRunningFlag = false }; // the installer stopped the agent, then aborted
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.Abandoned, final, "abandoned");
        Check.True(host.Started.SequenceEqual(["1.0.0"]), "the previous version, still in place, is running again");
        AssertProgramIs(b, v1, "nothing changed");
        Check.Equal(0, UpdateOutcomes.Blocked(b.Data).Count, "nothing blocked");
    }

    [Test] public void ACleanExitBeforeHealthIsProvenIsNotAFailureAndTheNextStartGetsAFreshWindow()
    {
        using var b = new UpdateBench();
        var host = Staged(b);
        var phase = 0; DateTimeOffset restartedAt = default;
        host.Health = now =>
        {
            if (!File.Exists(Path.Combine(b.App, "new.dll"))) return null;
            if (phase == 0) { phase = 1; return b.Report("2.0.0", 2, r => r, exit: "clean"); }
            if (phase == 1 && now - b.Clock.Now == TimeSpan.Zero && b.Clock.Now > Rig.T0.AddMinutes(8)) { phase = 2; restartedAt = now; } // the user starts it again 8+ minutes later
            return phase == 1 ? b.Report("2.0.0", 2, r => r, exit: "clean") : b.Report("2.0.0", Math.Max(1, (int)((now - restartedAt).TotalSeconds / 5)));
        };
        host.OnSleep = _ => { if (phase == 1 && b.Clock.Now > Rig.T0.AddMinutes(8)) host.AgentRunningFlag = true; };
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.Healthy, final, "closed normally, started later, healthy: the update stands");
        Check.Equal(0, host.Started.Count, "no rollback happened, so nothing was restarted from the backup");
    }

    [Test] public void AGuardResumedAfterARebootJudgesTheNewVersionByAFreshWindowNotAnOldDeadline()
    {
        using var b = new UpdateBench();
        var host = Staged(b);
        host.InstallerBusyPolls = 0; host.OnInstallerFinished = null;
        b.WriteVersion("2.0.0");
        TransactionStore.Transition(b.Data, UpdateState.Installed, also: t => t with { InstalledAt = b.Clock.Now, DeadlineAt = b.Clock.Now + TimeSpan.FromMinutes(5) });
        b.Clock.Advance(TimeSpan.FromHours(3)); // the PC was off; the old deadline is long past
        DateTimeOffset? first = null;
        host.Health = now => { first ??= now + TimeSpan.FromSeconds(20); return now < first ? null : b.Report("2.0.0", Math.Max(1, (int)((now - first.Value).TotalSeconds / 5) + 1)); };
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.Healthy, final, "not rolled back for an expired deadline");
    }

    [Test] public void ANewVersionTheInstallerDidNotStartIsStartedOnceByTheGuard()
    {
        using var b = new UpdateBench();
        var host = Staged(b);
        DateTimeOffset? started = null;
        host.Health = now => started is null ? null : b.Report("2.0.0", Math.Max(1, (int)((now - started.Value).TotalSeconds / 5)));
        host.OnSleep = now => { if (host.Started.Count == 1 && started is null) started = now; };
        var final = b.NewGuard(host).Run();
        Check.True(host.Started.SequenceEqual(["2.0.0"]), "started once, and it was the new version");
        Check.Equal(UpdateState.Healthy, final, "and it then proved itself");
    }

    [Test] public void AnUpdateTheProgramAlreadyMarkedHealthyIsNeverRolledBack()
    {
        using var b = new UpdateBench();
        var host = Staged(b);
        host.Health = now => null; // the guard would roll back at the deadline...
        host.OnInstallerFinished += () => TransactionStore.Transition(b.Data, UpdateState.Installed);
        host.OnSleep = _ => TransactionStore.Transition(b.Data, UpdateState.Healthy, "HEALTHY"); // ...but the program confirmed health first
        var final = b.NewGuard(host).Run();
        Check.Equal(UpdateState.Healthy, final, "the program's own confirmation wins");
        Check.Equal("2.0.0", File.ReadAllText(Path.Combine(b.App, "VERSION")), "files untouched");
        Check.Equal(0, host.StopCalls, "the agent was never stopped");
    }

    /// <summary>The real reporter inside a real AgentService writes the report; the real guard reads it. Only the processes and the installer are scripted.</summary>
    private static (UpdateState Final, FakeGuardHost Host, string To, Dictionary<string, string> V1, string Jobs, byte[] Journal) RunWithRealReporter(UpdateBench b, string printerQueue, Action<AgentService>? breakIt = null)
    {
        var to = AgentHost.Version;
        b.CreateJobs();
        var v1 = b.Snapshot(b.App);
        var jobs = b.JobSummary();
        var journal = b.JournalBytes();
        var (res, _) = b.Prepare(to, from: "0.0.1"); Check.True(res.Ok, "prepare: " + res.Message);
        var now = DateTimeOffset.UtcNow;
        b.Host.Identities().SavePairing(new AgentIdentity("https://erp.test", Rig.Agent, Guid.NewGuid(), "pc", ContractInfo.V0_1, now, now, 30, 20), AgentCredential.Scheme + "_" + new string('A', 22) + "." + new string('B', 43));
        new AgentSettings(new PrinterSelection(Guid.NewGuid(), printerQueue, "tspl", 203, 50, 30)).Save(b.Data);
        using var service = new AgentService(b.Host, b.Platform, b.Log, TimeProvider.System) { HealthInterval = TimeSpan.FromDays(1) };
        var host = new FakeGuardHost(b) { AgentRunningFlag = true, InstallerBusyPolls = 2 };
        host.OnInstallerFinished = () => { b.WriteVersion(to); host.AgentRunningFlag = true; service.Start(); breakIt?.Invoke(service); }; // the new program starts
        host.Health = _ => { service.Health.Tick(); return HealthStore.Read(b.Data); };                                                  // and reports on its own schedule
        var final = b.NewGuard(host).Run();
        return (final, host, to, v1, jobs, journal);
    }

    [Test] public void TheRealReporterAndTheRealGuardAgreeThatAMissingPrinterIsNotAFailure()
    {
        using var b = new UpdateBench(DateTimeOffset.UtcNow);
        var (final, host, to, _, jobs, journal) = RunWithRealReporter(b, "Gone Queue"); // the print queue does not exist on this PC for the whole update
        Check.Equal(UpdateState.Healthy, final, "the update stands although no printer is available");
        Check.Equal(to, File.ReadAllText(Path.Combine(b.App, "VERSION")), "the new version is installed");
        Check.Equal(0, host.StopCalls, "the agent was never stopped by the guard");
        Check.Equal("PrinterMissing", HealthStore.Read(b.Data)!.Worker, "the printer problem was reported, as information");
        Check.True(journal.AsSpan().SequenceEqual(b.JournalBytes()) && jobs == b.JobSummary(), "print journal and job states untouched");
        Check.Equal(0, UpdateOutcomes.Blocked(b.Data).Count, "nothing blocked");
    }

    [Test] public void TheRealReporterAndTheRealGuardRollBackWhenTheNewFilesCannotReadTheirOwnSettings()
    {
        using var b = new UpdateBench(DateTimeOffset.UtcNow);
        var (final, host, to, v1, jobs, journal) = RunWithRealReporter(b, "Gone Queue", _ => File.WriteAllText(Path.Combine(b.Data, "settings.json"), "{ not json"));
        Check.Equal(UpdateState.RolledBack, final, "rolled back");
        Check.Equal("SETTINGS_UNREADABLE", TransactionStore.Load(b.Data)!.Reason!, "for the reason the new program reported");
        AssertProgramIs(b, v1, "previous files restored");
        Check.True(journal.AsSpan().SequenceEqual(b.JournalBytes()) && jobs == b.JobSummary(), "print journal and job states untouched");
    }
}

/// <summary>The few parts of the real guard host that behave the same off Windows. Process control on Windows is NOT covered here.</summary>
public sealed class ProcessGuardHostTests
{
    [Test] public void ItReadsTheInstalledVersionFromTheProgramFilesAndSeesTheInstanceLock()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lp-pgh-" + Guid.NewGuid().ToString("N"));
        try
        {
            var host = new AgentHost(dir); host.EnsureDataDir();
            var guard = new ProcessGuardHost(host, TimeProvider.System, _ => { });
            Check.Equal(AgentHost.Version, guard.InstalledVersion(AppContext.BaseDirectory) ?? "?", "version of the program files in a folder = the version the program reports");
            Check.True(guard.InstalledVersion(Path.Combine(dir, "nothing-here")) is null, "an empty folder has no version");
            Check.True(!guard.AgentRunning() && guard.StopAgent(TimeSpan.FromSeconds(1)), "nothing running: stopping succeeds at once");
            using var held = host.TryAcquireInstance();
            Check.True(held is not null && guard.AgentRunning(), "a held instance lock means an agent is running");
            Check.True(guard.ReadHealth() is null, "no report yet");
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }
}

/// <summary>The disposable test hook must be absent from every build that ships.</summary>
public sealed class UpdateTestHookTests
{
    [Test] public void AnOrdinaryBuildHasNoTestUpdateSourceAndKeepsUpdatesDisabled()
    {
        Check.True(!UpdateOptions.TestBuild, "this is not a test build");
        Check.True(typeof(UpdateOptions).GetMethod("FromTestEnvironment") is null, "the environment-driven constructor does not exist in this build");
        var production = UpdateOptions.Production();
        Check.Equal(1, TrustedKeys.FlowAnchors("beta").Count, "exactly the one beta production key is anchored");
        Check.Equal(UpdateOptions.ChannelFor(AgentHost.Version), production.Channel, "the channel follows the version");
        Check.Equal(TrustedKeys.FlowAnchors(production.Channel).Count, production.Keys.Count, "the anchors are the channel's own");
        Check.Equal("beta", UpdateOptions.ChannelFor("0.3.0-beta.1"), "a prerelease reads the beta channel");
        Check.Equal("stable", UpdateOptions.ChannelFor("1.0.0"), "a release version reads the stable channel");
        Check.Equal(0, TrustedKeys.FlowAnchors("stable").Count, "stable has no anchor: its updater stays disabled");
        Check.True(production.BaseUri.Scheme == Uri.UriSchemeHttps && !production.BaseUri.IsLoopback, "the update source is the fixed HTTPS origin");
    }

    [Test] public void NoShippedProjectDefinesTheTestSymbolByDefault()
    {
        foreach (var f in new[] { "src/LabelPrinter.Agent/LabelPrinter.Agent.csproj", "src/LabelPrinter.Agent.Background/LabelPrinter.Agent.Background.csproj", "Directory.Build.props" })
        {
            var text = File.ReadAllText(Path.Combine(FindRoot(), f.Replace('/', Path.DirectorySeparatorChar)));
            Check.True(!text.Contains("LP_UPDATE_TEST", StringComparison.Ordinal) || text.Contains("Condition=\"'$(LpExtraDefines)' != ''\"", StringComparison.Ordinal), f + " defines the symbol only through the empty-by-default LpExtraDefines property");
        }
        foreach (var f in new[] { ".github/workflows/release.yml", ".github/workflows/build-installer.yml", ".github/workflows/ci.yml" })
            Check.True(!File.ReadAllText(Path.Combine(FindRoot(), f.Replace('/', Path.DirectorySeparatorChar))).Contains("LP_UPDATE_TEST", StringComparison.Ordinal), f + " never builds the test symbol");
    }

    private static string FindRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "LabelPrinter.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new SkipException("repository root not found");
    }
}
