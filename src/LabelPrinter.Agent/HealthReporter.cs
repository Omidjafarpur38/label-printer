using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent;

/// <summary>
/// While an update of THIS version is open, tells the guard whether the new program is healthy and, once it has been healthy for
/// <see cref="RequiredCycles"/> consecutive ticks, closes the transaction. Does nothing at all when no update is pending.
/// "Healthy" means the program can run and read its own data. An offline printer, an unreachable ERP, a missing printer selection
/// or a credential the ERP refuses are reported but never counted against it (see <see cref="HealthEvaluator.BinaryFaults"/>).
/// </summary>
internal sealed class HealthReporter : IDisposable
{
    public const int RequiredCycles = 6;
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan HealthWindow = TimeSpan.FromMinutes(5);

    private readonly AgentService _service;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly DateTimeOffset _startedAt;
    private Timer? _timer;
    private int _okCycles;
    private bool _done;

    public HealthReporter(AgentService service, TimeProvider clock)
    {
        _service = service; _clock = clock; _startedAt = clock.GetUtcNow();
    }

    public int OkCycles { get { lock (_gate) return _okCycles; } }

    public void Start(TimeSpan interval)
    {
        lock (_gate) _timer ??= new Timer(_ => { try { Tick(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }, null, interval, interval);
    }

    /// <summary>Pure classification of the worker's state. An unclassified state throws, and a test enumerates every state, so a new one cannot slip through unnoticed.</summary>
    public static (bool BinaryFault, PrinterHealth Printer, bool CredentialRejected) Classify(WorkerState s) => s switch
    {
        WorkerState.Stopped => (false, PrinterHealth.Unknown, false),
        WorkerState.NotPaired => (false, PrinterHealth.Unknown, false),
        WorkerState.NoPrinter => (false, PrinterHealth.NotSelected, false),
        WorkerState.PrinterMissing => (false, PrinterHealth.Missing, false),
        WorkerState.Starting => (false, PrinterHealth.Unknown, false),
        WorkerState.Running => (false, PrinterHealth.Ok, false),
        WorkerState.CredentialRejected => (false, PrinterHealth.Unknown, true), // revoked/expired on the ERP: not the program's fault
        WorkerState.ContractUnsupported => (false, PrinterHealth.Unknown, false), // the ERP does not speak our contract: needs attention, not a rollback
        WorkerState.JournalLocked => (false, PrinterHealth.Unknown, false),       // another instance holds it: transient
        WorkerState.JournalProblem => (false, PrinterHealth.Unknown, false),      // judged through the journal field of the report, not here
        WorkerState.StorageFailure => (false, PrinterHealth.Unknown, false),      // disk full / access denied: environment
        WorkerState.Failed => (true, PrinterHealth.Unknown, false),               // an unexpected exception in the worker
        _ => throw new ArgumentOutOfRangeException(nameof(s), s, "unclassified worker state"),
    };

    public void Tick()
    {
        lock (_gate)
        {
            if (_done) return;
            if (TransactionStore.Load(_service.Host.DataDir) is not { IsTerminal: false } txn || txn.ToVersion != AgentHost.Version) return;
            var now = _clock.GetUtcNow();
            if (txn.State == UpdateState.Staged)
                txn = TransactionStore.Transition(_service.Host.DataDir, UpdateState.Installed, also: t => t with { InstalledAt = t.InstalledAt ?? now, DeadlineAt = t.DeadlineAt ?? now + HealthWindow }, clock: _clock) ?? txn;
            if (txn.State != UpdateState.Installed) { _done = true; return; } // being rolled back or already closed

            var probe = _service.BuildHealth(now, _startedAt, 0, null);
            _okCycles = HealthEvaluator.BinaryFaults(probe).Count == 0 ? _okCycles + 1 : 0;
            HealthStore.Write(_service.Host.DataDir, _service.BuildHealth(now, _startedAt, _okCycles, null));
            if (_okCycles < RequiredCycles) return;

            if (TransactionStore.Transition(_service.Host.DataDir, UpdateState.Healthy, "HEALTHY", clock: _clock) is not null)
            {
                _service.Log.Write($"update to {txn.ToVersion} confirmed healthy");
                try { if (Directory.Exists(txn.BackupDir)) Directory.Delete(txn.BackupDir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            _done = true;
        }
    }

    /// <summary>A normal shutdown is not a crash: say so, so the guard does not roll back a version that was simply closed.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose(); _timer = null;
            if (_done) return;
            try
            {
                if (TransactionStore.Load(_service.Host.DataDir) is { IsTerminal: false } txn && txn.ToVersion == AgentHost.Version && txn.State == UpdateState.Installed)
                    HealthStore.Write(_service.Host.DataDir, _service.BuildHealth(_clock.GetUtcNow(), _startedAt, _okCycles, "clean"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
