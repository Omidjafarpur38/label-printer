using System.Text.Json;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Journal;
using LabelPrinter.Agent.Core.Runtime;
using LabelPrinter.Agent.Core.Tests.Harness;
using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent.Core.Tests;

/// <summary>The program side of the update guard: what the running agent reports, and what it never counts against an update.</summary>
public sealed class UpdateHealthReporterTests
{
    private sealed class Plain : ISecretProtector
    {
        public byte[] Protect(ReadOnlySpan<byte> plain) => plain.ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> protectedBytes) => protectedBytes.ToArray();
    }

    private sealed class Bench : IDisposable
    {
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "lp-hr-" + Guid.NewGuid().ToString("N"));
        public readonly AgentHost Host;
        public readonly TestPlatform Platform = new();
        public readonly AgentService Service;
        public string Backup => Path.Combine(TransactionStore.Dir(Dir), "backup-0.0.1");

        public Bench()
        {
            Directory.CreateDirectory(Dir);
            Host = new AgentHost(Dir, new Plain());
            Service = new AgentService(Host, Platform, new FileLog(Dir, echo: false), TimeProvider.System) { HealthInterval = TimeSpan.FromDays(1) };
        }

        public void OpenUpdate(string? toVersion = null, UpdateState state = UpdateState.Staged)
        {
            Directory.CreateDirectory(Backup); File.WriteAllText(Path.Combine(Backup, "manifest.json"), "{}");
            Check.True(TransactionStore.TryCreate(Dir, new UpdateTransaction(Guid.NewGuid(), "0.0.1", toVersion ?? AgentHost.Version, "setup", Dir, Backup, true, state, DateTimeOffset.UtcNow)), "transaction opened");
        }

        public void Pair(string queue)
        {
            var now = DateTimeOffset.UtcNow;
            Host.Identities().SavePairing(new AgentIdentity("https://erp.test", Rig.Agent, Guid.NewGuid(), "pc", ContractInfo.V0_1, now, now, 30, 20),
                AgentCredential.Scheme + "_" + new string('A', 22) + "." + new string('B', 43)); // synthetic filler, authenticates nowhere
            new AgentSettings(new PrinterSelection(Guid.NewGuid(), queue, "tspl", 203, 50, 30)).Save(Dir);
        }

        public void Ticks(int n) { for (var i = 0; i < n; i++) Service.Health.Tick(); }
        public UpdateTransaction Txn => TransactionStore.Load(Dir)!;
        public HealthReport Report => HealthStore.Read(Dir)!;
        public void Dispose() { Service.Dispose(); try { Directory.Delete(Dir, recursive: true); } catch (IOException) { } }
    }

    [Test] public void AProgramThatIsNotPairedYetBecomesHealthyAndClosesTheUpdate()
    {
        using var b = new Bench(); b.OpenUpdate();
        Check.Equal(WorkerState.NotPaired, b.Service.Start(), "a fresh install is idle");
        b.Ticks(HealthReporter.RequiredCycles - 1);
        Check.Equal(UpdateState.Installed, b.Txn.State, "the first tick moved Staged to Installed; not yet proven");
        b.Ticks(1);
        Check.Equal(UpdateState.Healthy, b.Txn.State, "six clean ticks in a row prove the new files work");
        Check.Equal(HealthReporter.RequiredCycles, b.Report.OkCycles, "report shows the cycles");
        Check.True(!Directory.Exists(b.Backup), "the backup is removed by the program that proved itself");
        Check.True(b.Txn.DeadlineAt is not null && b.Txn.InstalledAt is not null, "install time and deadline were recorded");
    }

    [Test] public void AnOfflinePrinterAndAnUnreachableErpDoNotPreventHealth()
    {
        using var b = new Bench(); b.OpenUpdate(); b.Pair("Gone Queue"); // the selected print queue does not exist on this PC
        Check.Equal(WorkerState.PrinterMissing, b.Service.Start(), "the printer is missing");
        b.Ticks(HealthReporter.RequiredCycles);
        Check.Equal(UpdateState.Healthy, b.Txn.State, "healthy anyway: the previous version would see the same missing printer");
        Check.True(b.Report.Printer == PrinterHealth.Missing && b.Report.Worker == "PrinterMissing", "it is still reported, as information");
        Check.Equal(0, HealthEvaluator.BinaryFaults(b.Report).Count, "no binary fault");
    }

    [Test] public void UnreadableSettingsAreABinaryFaultAndTheCounterNeverCompletes()
    {
        using var b = new Bench(); b.OpenUpdate();
        File.WriteAllText(Path.Combine(b.Dir, "settings.json"), "{ not json");
        b.Ticks(HealthReporter.RequiredCycles * 2);
        Check.Equal(UpdateState.Installed, b.Txn.State, "never Healthy while the program cannot read its settings");
        Check.True(!b.Report.SettingsReadable && b.Report.OkCycles == 0, "reported as a fault");
        Check.True(HealthEvaluator.BinaryFaults(b.Report).Contains("SETTINGS_UNREADABLE"), "with its own code");
    }

    [Test] public void AJournalInANewerFormatIsReportedAsAFault()
    {
        using var b = new Bench(); b.OpenUpdate(); b.Pair("Test Queue");
        File.WriteAllBytes(Path.Combine(b.Dir, "journal.lpj"), JournalCodec.Encode(new JournalEntry { V = 2, N = 0, T = JournalEntry.Header, At = Rig.T0, AgentId = Rig.Agent }, new byte[32], out var _h));
        Check.Equal(WorkerState.JournalProblem, b.Service.Start(), "the program refuses the journal and does not start with an empty ledger");
        b.Ticks(HealthReporter.RequiredCycles * 2);
        Check.Equal(UpdateState.Installed, b.Txn.State, "not healthy");
        Check.Equal(JournalHealth.UnsupportedFormat, b.Report.Journal, "the reason is the journal format");
        Check.True(HealthEvaluator.BinaryFaults(b.Report).Contains("JOURNAL_FORMAT_UNSUPPORTED"), "binary fault");
    }

    [Test] public void AControlWindowThatCannotStartIsAFault()
    {
        using var b = new Bench(); b.OpenUpdate();
        b.Service.ReportUi(false);
        b.Ticks(HealthReporter.RequiredCycles * 2);
        Check.True(b.Txn.State == UpdateState.Installed && b.Report.Ui == UiHealth.Failed, "UI failure is reported and blocks health");
    }

    [Test] public void AFaultResetsTheCountSoHealthNeedsSixConsecutiveCleanTicks()
    {
        using var b = new Bench(); b.OpenUpdate();
        b.Ticks(4);
        File.WriteAllText(Path.Combine(b.Dir, "settings.json"), "{ not json");
        b.Ticks(1);
        Check.Equal(0, b.Report.OkCycles, "the count restarted");
        File.Delete(Path.Combine(b.Dir, "settings.json"));
        b.Ticks(5);
        Check.Equal(UpdateState.Installed, b.Txn.State, "five clean ticks after the fault are not enough");
        b.Ticks(1);
        Check.Equal(UpdateState.Healthy, b.Txn.State, "the sixth is");
    }

    [Test] public void ANormalShutdownIsRecordedSoItIsNotMistakenForACrash()
    {
        using var b = new Bench(); b.OpenUpdate();
        b.Ticks(2);
        Check.Equal(null, b.Report.Exit, "while running there is no exit mark");
        b.Service.Dispose();
        Check.Equal("clean", b.Report.Exit, "closing the program normally leaves the mark");
        Check.Equal(UpdateState.Installed, b.Txn.State, "the update stays open until a start proves it");
    }

    [Test] public void NothingIsWrittenWhenNoUpdateOfThisVersionIsPending()
    {
        using var b = new Bench();
        b.Ticks(3);
        Check.True(!File.Exists(HealthStore.FilePath(b.Dir)) && TransactionStore.Load(b.Dir) is null, "no update, no report");
        b.OpenUpdate(toVersion: "99.0.0");
        b.Ticks(3);
        Check.True(!File.Exists(HealthStore.FilePath(b.Dir)) && b.Txn.State == UpdateState.Staged, "an update to ANOTHER version is not this program's business");
    }

    [Test] public void AProgramBeingRolledBackStopsReportingAndNeverClaimsHealth()
    {
        using var b = new Bench(); b.OpenUpdate();
        b.Ticks(2);
        TransactionStore.Transition(b.Dir, UpdateState.RollingBack, "TEST");
        b.Ticks(HealthReporter.RequiredCycles * 2);
        Check.Equal(UpdateState.RollingBack, b.Txn.State, "it did not overwrite the guard's decision");
    }

    [Test] public void EveryWorkerStateIsClassifiedAndOnlyAnUnexpectedWorkerFailureIsABinaryFault()
    {
        foreach (var s in Enum.GetValues<WorkerState>())
        {
            var (fault, _, _) = HealthReporter.Classify(s);
            Check.Equal(s == WorkerState.Failed, fault, s + " binary-fault classification");
        }
        Check.Equal(PrinterHealth.Missing, HealthReporter.Classify(WorkerState.PrinterMissing).Printer, "printer missing is information");
        Check.Equal(PrinterHealth.NotSelected, HealthReporter.Classify(WorkerState.NoPrinter).Printer, "no printer selected is information");
        Check.True(HealthReporter.Classify(WorkerState.CredentialRejected).CredentialRejected, "a refused credential is information");
        var threw = false;
        try { HealthReporter.Classify((WorkerState)999); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check.True(threw, "an unknown state is refused loudly instead of being guessed");
    }
}
