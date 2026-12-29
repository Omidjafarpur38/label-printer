using System.Globalization;
using System.Text.Json;
using LabelPrinter.Agent.Core;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Erp;
using LabelPrinter.Agent.Core.Jobs;
using LabelPrinter.Agent.Core.Printing;
using LabelPrinter.Agent.Core.Journal;
using LabelPrinter.Agent.Core.Runtime;
using LabelPrinter.Agent.Core.Spooling;
using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent;

internal enum WorkerState
{
    Stopped, NotPaired, NoPrinter, PrinterMissing, Starting, Running,
    CredentialRejected, ContractUnsupported, JournalLocked, JournalProblem, StorageFailure, Failed,
}

internal sealed record ActionResult(bool Ok, string Message);

/// <summary>
/// Owns the background worker (ledger + ERP loop) and every operator action. The UI and the console host both
/// go through it, so the safety rules live in one place:
/// the worker starts only when paired and a printer was selected explicitly; configuration changes stop the
/// worker first; nothing here can resubmit a job (cancel, hold and delete only ever lead to Cancelled/Unknown).
/// </summary>
internal sealed class AgentService(AgentHost host, IPlatform platform, FileLog log, TimeProvider clock) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Lock _settingsGate = new();
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private volatile JobLedger? _ledger;
    private volatile WorkerState _state = WorkerState.Stopped;
    private volatile string _message = "";
    private volatile bool _paused;
    private volatile bool _erpReachable = true;
    private DateTimeOffset? _lastCleanAt;
    private JournalHealth? _journalHealth; // written by Start under _gate, read by the reporter: a stale read only delays a report by one tick
    private volatile UiHealth _ui = UiHealth.NotApplicable;
    private HealthReporter? _health;
    private readonly SpoolerWatch _watch = new();
    private IReadOnlyList<string> _queues = [];
    private DateTimeOffset _queuesAt = DateTimeOffset.MinValue;
    private Task? _queuesRefresh;
    private readonly Lock _queuesGate = new();
    private int _testPrinting;
    private int _avail = -1; // PrinterAvailability, or -1 for unknown; Interlocked so the window reads a whole value
    private PrinterAvailability? _availability
    {
        get => Volatile.Read(ref _avail) is var v && v >= 0 ? (PrinterAvailability)v : null;
        set => Volatile.Write(ref _avail, value is { } a ? (int)a : -1);
    }
    // Jobs that arrived (or were waiting) while the printer could not print. They are not handed to Windows, so nothing piles up in its queue,
    // until the operator decides: print them, or clear them (cancelled, nothing printed). With PrintHeldWhenOnline they go once the printer is back.
    private readonly HashSet<Guid> _heldOffline = [];
    private readonly Lock _heldGate = new();
    // The label stock the printer last measured (calibration sent from here). A test print on a different size calibrates first, so the
    // printer does not feed by its old label length (labels printed over each other, seen on INNO when only the size was changed).
    private MediaSpec? _calibrated;
    private DateTimeOffset? _readySince; // first "Ready" seen after the printer was not ready; it must hold before jobs go again
    /// <summary>
    /// How long "Ready" must hold after the printer was off, paper-out or in error before jobs are sent again. A USB printer being
    /// unplugged or switched on flips between Offline and Ready for a few seconds (INNO, 2026-12-11); a job sent in such a blip sits in Windows.
    /// "Not ready" counts at once.
    /// </summary>
    internal TimeSpan ReadySettle { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>Upper bound for any OS print-queue call made on behalf of the control window.</summary>
    public static readonly TimeSpan QueueCallTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Update check/install (docs/auto-update.md). Replaceable before start, for tests.</summary>
    public UpdateService Updates { get; internal set; } = new(host, platform, log, UpdateOptions.Production());
    public AgentHost Host => host;
    public IPlatform Platform => platform;
    public FileLog Log => log;
    public WorkerState State => _state;
    public string Message => _message;
    public bool Paused => _paused;
    public bool ErpReachable => _erpReachable;
    public DateTimeOffset? LastCleanAt => _lastCleanAt;
    public JobLedger? Ledger => _ledger;
    public SpoolerWatch Watch => _watch;
    /// <summary>The printer's own state as Windows reports it (null: not known yet).</summary>
    public PrinterAvailability? Availability => _availability;
    public IReadOnlyCollection<Guid> HeldOffline { get { lock (_heldGate) return [.. _heldOffline]; } }
    public bool WorkerAlive => _thread is { IsAlive: true };
    /// <summary>How often the post-update health report is refreshed while an update of this version is open (docs/flow-print/update-rollback.md).</summary>
    public TimeSpan HealthInterval { get; init; } = HealthReporter.DefaultInterval;
    internal HealthReporter Health => _health ??= new HealthReporter(this, clock);

    /// <summary>The control window's server reports whether it started, so a window that cannot start counts as a binary fault after an update.</summary>
    public void ReportUi(bool started) => _ui = started ? UiHealth.Ok : UiHealth.Failed;

    /// <summary>
    /// The facts the update guard judges. Binary health (journal readable, settings readable, credential store readable, UI, worker not crashed)
    /// is kept apart from the environment (printer, ERP, whether the ERP accepts the credential), which is reported but never counts against an update.
    /// </summary>
    internal HealthReport BuildHealth(DateTimeOffset now, DateTimeOffset startedAt, int okCycles, string? exit)
    {
        var (fault, printer, rejected) = HealthReporter.Classify(_state);
        var journal = _ledger is not null ? JournalHealth.Ok : _journalHealth ?? JournalProbe.Check(host.JournalPath);
        var settingsOk = true;
        try { AgentSettings.Load(host.DataDir); } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { settingsOk = false; }
        var credential = CredentialStoreHealth.NotPaired;
        try
        {
            var identities = host.Identities();
            if (identities.Load() is not null) { _ = identities.Current(); credential = CredentialStoreHealth.Ok; }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { credential = CredentialStoreHealth.Unreadable; }
        return new HealthReport
        {
            Version = AgentHost.Version, Pid = Environment.ProcessId, At = now, StartedAt = startedAt,
            Journal = journal, SettingsReadable = settingsOk, Credential = credential, Ui = _ui, WorkerFailed = fault,
            Worker = _state.ToString(), Printer = printer, ErpReachable = _erpReachable, CredentialRejected = rejected,
            OkCycles = okCycles, Exit = exit,
        };
    }

    public AgentIdentity? Identity() => Directory.Exists(host.DataDir) ? host.Identities().Load() : null;
    public string? CredentialKeyId() => Directory.Exists(host.DataDir) ? host.Identities().Current()?.KeyId : null;
    public AgentSettings Settings() => Directory.Exists(host.DataDir) ? AgentSettings.Load(host.DataDir) : new AgentSettings();

    private WorkerState Set(WorkerState state, string message)
    {
        _message = message;
        _state = state;
        return state;
    }

    private void UpdateSettings(Func<AgentSettings, AgentSettings> change)
    {
        lock (_settingsGate)
        {
            host.EnsureDataDir();
            change(AgentSettings.Load(host.DataDir)).Save(host.DataDir);
        }
    }

    /// <summary>Starts the worker if everything it needs is in place. Idempotent.</summary>
    public WorkerState Start()
    {
        Health.Start(HealthInterval); // no-op unless an update of this version is open
        lock (_gate)
        {
            if (_thread is { IsAlive: true }) return _state;
            host.EnsureDataDir();
            var identities = host.Identities();
            var identity = identities.Load();
            if (identity is null || identities.Current() is null) return Set(WorkerState.NotPaired, "هنوز به سرور وصل نشده است.");
            var settings = AgentSettings.Load(host.DataDir);
            _paused = settings.Paused;
            if (settings.Printer is not { } printer) return Set(WorkerState.NoPrinter, "هنوز چاپگر انتخاب نشده است.");
            // The ERP contract knows label printers (TSPL/ZPL) only; a page printer is never reported to it under a made-up language.
            if (printer.Paper is not null) return Set(WorkerState.NoPrinter, "چاپگر A4/A5 فعلاً فقط برای چاپ آزمایشی است؛ کارهای سامانه فقط روی چاپگر لیبل چاپ می‌شوند.");
            if (platform.RequiresExistingQueue && !PrinterResolver.Resolve(printer.Queue, null, platform.Queues()).Ok)
                return Set(WorkerState.PrinterMissing, $"چاپگر «{printer.Queue}» روی این کامپیوتر پیدا نشد.");

            JobLedger ledger;
            try
            {
                ledger = JobLedger.Open(new FileJournalStore(host.JournalPath), new FileBlobStore(host.PayloadDir), identity.AgentId, identity.Origin, clock, Guid.NewGuid, out var recovery);
                log.Write($"journal opened: {recovery.RecordsReplayed} records, torn bytes {recovery.TornBytesDiscarded}, marked unknown {recovery.MarkedUnknown.Count}, resumable {recovery.Resumable.Count}");
                _journalHealth = JournalHealth.Ok;
            }
            catch (JournalLockedException) { _journalHealth = JournalHealth.Locked; return Set(WorkerState.JournalLocked, "نمونه‌ی دیگری از برنامه در حال اجراست."); }
            catch (JournalCorruptException ex)
            {
                _journalHealth = ex.UnsupportedVersion ? JournalHealth.UnsupportedFormat : JournalHealth.Corrupt;
                log.Write("journal is corrupt and was not opened: " + ex.Message);
                return Set(WorkerState.JournalProblem, "پرونده‌ی ثبت کارها خراب است و برنامه چاپ نمی‌کند. راهنمای «recovery.md» را ببینید.");
            }
            catch (JournalMismatchException ex)
            {
                _journalHealth = JournalHealth.Ok; // readable, but it belongs to another ERP: the data's problem, not the program's
                log.Write("journal refused: " + ex.Message);
                return Set(WorkerState.JournalProblem, "پرونده‌ی ثبت کارها متعلق به اتصال یا سرور دیگری است و استفاده نمی‌شود. راهنمای «recovery.md» را ببینید.");
            }

            var http = new HttpErpClient(identity.Origin, identities.Current, new HttpErpOptions { AgentVersion = AgentHost.Version, ClaimWaitSec = Math.Clamp(identity.ClaimWaitSec, 0, 15) });
            _ledger = ledger;
            _cts = new CancellationTokenSource();
            Set(WorkerState.Starting, "در حال اتصال…");
            var ct = _cts.Token;
            _thread = new Thread(() => Worker(ledger, http, identities, identity, printer, ct)) { IsBackground = true, Name = "agent-worker" };
            _thread.Start();
            return _state;
        }
    }

    /// <summary>Stops the worker and releases the journal. Waits for the current ERP call to finish.</summary>
    public void StopWorker()
    {
        Thread? thread;
        lock (_gate)
        {
            _cts?.Cancel();
            thread = _thread;
        }
        thread?.Join(TimeSpan.FromSeconds(40));
        lock (_gate)
        {
            if (_thread is { IsAlive: false }) { _thread = null; _cts?.Dispose(); _cts = null; }
            if (_state is WorkerState.Running or WorkerState.Starting) _state = WorkerState.Stopped;
        }
    }

    private void Worker(JobLedger ledger, HttpErpClient http, IdentityStore identities, AgentIdentity identity, PrinterSelection printer, CancellationToken ct)
    {
        try
        {
            var erpPrinterId = Guid.Empty;
            while (erpPrinterId == Guid.Empty)
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    var map = http.ReportPrinters([new PrinterReport(printer.LocalPrinterId, printer.Queue, printer.Queue, printer.Language, printer.Dpi, printer.WidthMm, printer.HeightMm)]);
                    erpPrinterId = map[printer.LocalPrinterId];
                }
                catch (ErpException ex) when (ex.Status == 401)
                {
                    Set(WorkerState.CredentialRejected, "سرور اجازه‌ی اتصال نمی‌دهد (دسترسی ابطال یا منقضی شده). دوباره وصل شوید.");
                    return;
                }
                catch (Exception ex) when (ex is ErpException or ErpUnavailableException or KeyNotFoundException)
                {
                    if (printer.ErpPrinterId is { } known) { erpPrinterId = known; log.Write("could not refresh the printer registration (" + ex.Message + "); continuing with the stored one"); break; }
                    _erpReachable = false;
                    Set(WorkerState.Starting, "در انتظار اتصال به سرور…");
                    if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(15))) return;
                }
            }

            AgentSettings settings = default!;
            UpdateSettings(s => settings = s with { Printer = (s.Printer ?? printer) with { ErpPrinterId = erpPrinterId } });

            var spooler = platform.CreateSpooler(printer, erpPrinterId, log.Write);
            var features = settings.Features ?? PrintFeatures.Off;
            // Flags off (default): the platform spooler is used directly, exactly as before. With RichFormats on and adapter Spooler, PNG is
            // rasterised to the printer language and JPEG/PDF/HTML are refused with nothing written; with adapter Qz and Features.Qz set, rich formats go to QZ Tray.
            var render = features.Render ?? new RenderOptions();
            Func<Guid, int> copiesOf = id => ledger.Find(id)?.Envelope.Copies ?? 1;
            // The label each job was designed for in Flow Studio (size and gap); a fixed stock admits only jobs that already match it.
            Func<Guid, MediaSpec?> mediaOf = id => ledger.Find(id) is { } j ? MediaRules.ForJob(j.Envelope.Output, printer.Media) : null;
            IRichAdapter? rich = null;
            if (features.RichFormats)
            {
                if (features.RichAdapter == AdapterKind.Spooler) rich = new RasterAdapter(spooler, printer.Dpi, printer.WidthMm, printer.HeightMm, render, copiesOf, mediaOf);
                else if (features.Qz is { } qz)
                {
                    try
                    {
                        // No backend signer exists yet (ERP change request): requests go out unsigned.
                        var transport = new QzWebSocketTransport(qz, new NoQzSigner(), clock, printer.Dpi, printer.WidthMm, printer.HeightMm, render, copiesOf, log.Write);
                        rich = new QzAdapter(transport, printer.Queue);
                    }
                    catch (ArgumentException) { log.Write("qz settings refused: host must be loopback; rich formats stay refused"); }
                }
            }
            ISpooler submitting = features.RichFormats ? new RoutingSpooler(spooler, features, rich) : spooler;
            if (printer.FollowsStudio)
                submitting = new MediaFollowingSpooler(submitting, platform.CreateSpooler(printer, Guid.Empty, log.Write, retain: false),
                    id => ledger.Find(id)?.Envelope.Output, printer.Media, printer.Language, printer.Dpi, AdoptMedia(printer.LocalPrinterId), log.Write);
            if (features != PrintFeatures.Off) log.Write($"print features: richFormats={features.RichFormats} adapter={features.RichAdapter} remoteCommands={features.RemoteCommands}");
            var sync = new ErpSync(ledger, http, submitting, clock)
            {
                Admit = settings.Refuse,
                // Paused jobs stay visible and cancellable locally until resumed or expired.
                HoldSubmit = id => _paused || _availability is { } a && a != PrinterAvailability.Ready || IsHeld(id),
            };
            var runner = new AgentRunner(ledger, http, sync, identities, identity, clock, log.Write);
            if (ledger.QuarantineReason is { } reason) log.Write($"QUARANTINED ({reason}): nothing will be submitted until the quarantine is cleared");
            log.Write($"agent {AgentHost.Version} running: agent {identity.AgentId}, printer '{printer.Queue}' {printer.Language} {printer.Dpi}dpi, label {printer.Media.Describe()} ({(printer.FollowsStudio ? "follows Flow Studio" : "fixed")})");
            Set(WorkerState.Running, "در حال کار");

            while (!ct.IsCancellationRequested)
            {
                _watch.Reconcile(ledger, platform.SpoolerQueue, printer.Queue, log.Write);
                CheckPrinter(ledger, printer.Queue);
                var stop = runner.RunOnce();
                if (_availability is { } now && now != PrinterAvailability.Ready) HoldWaiting(ledger);
                _erpReachable = runner.ErpReachable;
                _lastCleanAt = runner.LastCleanAt;
                if (stop is { } why)
                {
                    log.Write("stopped: " + why);
                    if (why == RunnerStop.CredentialRejected) Set(WorkerState.CredentialRejected, "سرور اجازه‌ی اتصال نمی‌دهد (دسترسی ابطال یا منقضی شده). دوباره وصل شوید.");
                    else Set(WorkerState.ContractUnsupported, "نسخه‌ی این برنامه با سرور سازگار نیست؛ برنامه را به‌روز کنید.");
                    return;
                }
                if (ct.WaitHandle.WaitOne(runner.LastDelay)) break;
            }
            log.Write("stopped on request");
        }
        catch (Exception ex) when (ex is JournalWriteException or LedgerFaultedException)
        {
            log.Write("storage failure, stopping: " + ex.GetType().Name + " " + ex.Message);
            Set(WorkerState.StorageFailure, "نوشتن روی دیسک ناموفق بود؛ برنامه برای ایمنی ایستاد. فضای دیسک را بررسی و برنامه را دوباره باز کنید.");
        }
        catch (Exception ex)
        {
            log.Write("unexpected failure: " + ex.GetType().Name);
            Set(WorkerState.Failed, "خطای پیش‌بینی‌نشده؛ برنامه ایستاد. برنامه را دوباره باز کنید.");
        }
        finally
        {
            http.Dispose();
            _ledger = null;
            ledger.Dispose();
            if (_state is WorkerState.Running or WorkerState.Starting) _state = WorkerState.Stopped;
        }
    }

    private bool IsHeld(Guid id) { lock (_heldGate) return _heldOffline.Contains(id); }

    private void HoldWaiting(JobLedger ledger)
    {
        var added = 0;
        lock (_heldGate)
            foreach (var j in ledger.Jobs())
                if (j.State == JobState.Accepted && _heldOffline.Add(j.Key.JobId)) added++;
        if (added > 0) log.Write($"printer not ready ({_availability}): {added} job(s) held, not sent to Windows");
    }

    /// <summary>Reads the printer's state from Windows once per cycle (bounded). Logs every change, so the event list shows when it went off and came back.</summary>
    private void CheckPrinter(JobLedger ledger, string queue)
    {
        if (!Bounded(() => platform.Availability(queue), out var now)) now = null;
        var before = _availability;
        if (now is null && before is not null) return; // one unreadable answer changes nothing
        if (now == PrinterAvailability.Ready && before is { } b && b != PrinterAvailability.Ready)
        {
            var t = clock.GetUtcNow();
            if (_readySince is not { } since) { _readySince = t; return; }
            if (t - since < ReadySettle) return;
        }
        _readySince = null;
        _availability = now;
        if (now == before) return;
        log.Write($"printer '{queue}': {before?.ToString() ?? "unknown"} -> {now?.ToString() ?? "unknown"}");
        if (now is not PrinterAvailability.Ready) { HoldWaiting(ledger); return; }
        int held; lock (_heldGate) held = _heldOffline.Count;
        if (held > 0 && Settings().PrintHeldWhenOnline == true) { lock (_heldGate) _heldOffline.Clear(); log.Write($"printer back: {held} held job(s) released (setting: print when back)"); }
        else if (held > 0) log.Write($"printer back: {held} held job(s) wait for the operator (print or clear)");
    }

    /// <summary>Lets the held jobs go to the printer (they are sent once Windows reports it ready).</summary>
    public ActionResult ReleaseHeld()
    {
        int n; lock (_heldGate) { n = _heldOffline.Count; _heldOffline.Clear(); }
        log.Write($"operator released {n} held job(s)");
        return new(true, n == 0 ? "کار نگه‌داشته‌ای نیست." : _availability is PrinterAvailability.Ready or null
            ? $"{n} کار برای چاپ فرستاده می‌شود."
            : $"{n} کار به‌محض روشن شدن چاپگر چاپ می‌شود.");
    }

    /// <summary>
    /// Clears the waiting list: every job not yet given to Windows is cancelled (nothing printed); for jobs already in the Windows queue
    /// a delete is requested, which is not confirmation (see <see cref="CancelJob"/>). Nothing is ever resubmitted.
    /// </summary>
    public ActionResult ClearQueue(bool onlyHeld)
    {
        var ledger = _ledger;
        if (ledger is null) return new(false, "برنامه در حال کار نیست.");
        int cancelled = 0, asked = 0, left = 0;
        try
        {
            HashSet<Guid> held; lock (_heldGate) held = [.. _heldOffline];
            foreach (var j in ledger.Jobs())
            {
                if (onlyHeld && !held.Contains(j.Key.JobId)) continue;
                if (j.State == JobState.Accepted) { if (ledger.Cancel(j.Key.JobId)) cancelled++; else left++; }
                else if (!onlyHeld && j.State == JobState.SubmittedToSpooler && !_watch.CancelRequested(j.Key.JobId))
                { if (CancelJob(j.Key.JobId, confirm: true).Ok) asked++; else left++; }
                else if (!onlyHeld && j.State == JobState.Submitting) left++;
            }
            lock (_heldGate) _heldOffline.RemoveWhere(id => ledger.Find(id)?.State != JobState.Accepted);
        }
        catch (ObjectDisposedException) { return new(false, "برنامه در حال توقف است."); }
        log.Write($"operator cleared the {(onlyHeld ? "held list" : "queue")}: {cancelled} cancelled before printing, {asked} delete request(s) to Windows, {left} could not be stopped");
        var parts = new List<string>();
        if (cancelled > 0) parts.Add($"{cancelled} کار لغو شد و چیزی چاپ نشد");
        if (asked > 0) parts.Add($"برای {asked} کار در صف ویندوز درخواست حذف داده شد (تا ویندوز تأیید نکند قطعی نیست)");
        if (left > 0) parts.Add($"{left} کار همین حالا در حال چاپ بود و لغو نشد");
        if (!onlyHeld && _paused && left == 0) parts.Add(SetPaused(false).Message);
        return new(left == 0, parts.Count == 0 ? "صف خالی است." : string.Join("؛ ", parts) + ".");
    }

    public ActionResult SetPrintHeldWhenOnline(bool on)
    {
        UpdateSettings(s => s with { PrintHeldWhenOnline = on ? true : null });
        log.Write("setting: print held jobs when the printer is back = " + on);
        return new(true, on ? "کارهای نگه‌داشته پس از روشن شدن چاپگر خودکار چاپ می‌شوند." : "کارهای نگه‌داشته منتظر تصمیم شما می‌مانند.");
    }

    public ActionResult SetAutoUpdate(bool on)
    {
        UpdateSettings(s => s with { AutoUpdate = on ? null : false });
        log.Write("setting: automatic update = " + on);
        return new(true, on ? "به‌روزرسانی خودکار روشن شد؛ نسخه‌ی امضاشده وقتی کاری در حال چاپ نیست نصب می‌شود." : "به‌روزرسانی خودکار خاموش شد؛ فقط خبر داده می‌شود.");
    }

    /// <summary>True when a verified update may install by itself: allowed in settings and no job is between the agent and paper.</summary>
    internal bool CanAutoUpdate()
    {
        if (Settings().AutoUpdate == false || Volatile.Read(ref _testPrinting) == 1) return false;
        try { return _ledger?.Jobs().Any(j => j.State is JobState.Submitting or JobState.SubmittedToSpooler) != true; }
        catch (ObjectDisposedException) { return false; }
    }

    // ---- operator actions ----

    public ActionResult Pair(string origin, string code, string name)
    {
        string normalized;
        // The window never sends an address: the built-in server is used. An explicit one is for tests/support only.
        try { normalized = HttpErpClient.OriginKey(string.IsNullOrWhiteSpace(origin) ? Redactor.DefaultOrigin : origin); }
        catch (ArgumentException) { return new(false, "نشانی سرور معتبر نیست."); }
        code = (code ?? "").Trim();
        if (code.Length is < 6 or > 20) return new(false, "کد اتصال درست به نظر نمی‌رسد.");
        name = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim();
        if (name.Length > 120) name = name[..120];

        StopWorker();
        host.EnsureDataDir();
        var identities = host.Identities();
        if (identities.Load() is { } existing)
            return new(false, string.Equals(existing.Origin, normalized, StringComparison.Ordinal)
                ? "قبلاً وصل شده‌اید. برای اتصال دوباره، اول «قطع اتصال» را بزنید."
                : "این برنامه به سرور دیگری وصل است. برای تغییر، اول قطع اتصال و پوشه‌ی داده جابه‌جا شود (راهنمای recovery.md).");

        using var http = new HttpErpClient(normalized, () => null, new HttpErpOptions { AgentVersion = AgentHost.Version });
        PairResult result;
        try { result = http.Pair(code, identities.InstallId(), name, OperatingSystem.IsWindows() ? "windows" : "other", Environment.OSVersion.Version.ToString()); }
        catch (ErpException ex)
        {
            Start();
            return new(false, ex.Status == 400 ? "کد اتصال نامعتبر یا منقضی است. کدها یک‌بار مصرف‌اند و ۱۰ دقیقه اعتبار دارند."
                : ex.Status == 426 ? "نسخه‌ی این برنامه با سرور سازگار نیست."
                : ex.Status == 429 ? "تعداد تلاش‌ها زیاد بود؛ کمی صبر کنید."
                : $"سرور اتصال را نپذیرفت ({ex.Status}).");
        }
        catch (ErpUnavailableException)
        {
            return new(false, "به سرور دسترسی پیدا نشد. اینترنت را بررسی کنید. اگر کد مصرف شده بود، کد تازه بسازید.");
        }

        var now = clock.GetUtcNow();
        identities.SavePairing(new AgentIdentity(normalized, result.AgentId, identities.InstallId(), name, result.NegotiatedContract, now, now, result.HeartbeatSec, result.ClaimWaitSec, result.TenantName), result.Credential);
        log.Write($"paired with {normalized} as agent {result.AgentId}");
        ArchiveMismatchedJournal(result.AgentId, normalized);
        Start();
        return new(true, "اتصال برقرار شد.");
    }

    /// <summary>
    /// Unpair intentionally keeps journal.lpj for audit/safety. When the operator pairs again and receives a
    /// different AgentId or ERP origin, move the old valid journal aside so Start() opens a fresh one instead
    /// of locking the app in JournalProblem. Corrupt or unreadable journals are left untouched so Start() reports them.
    /// </summary>
    private void ArchiveMismatchedJournal(Guid newAgentId, string newOrigin)
    {
        var path = host.JournalPath;
        if (!File.Exists(path)) return;
        JournalCodec.DecodeResult decoded;
        try { decoded = JournalCodec.Decode(File.ReadAllBytes(path)); }
        catch (Exception ex) when (ex is JournalCorruptException or IOException or UnauthorizedAccessException) { return; }
        if (decoded.Entries.Count == 0) return;
        var header = decoded.Entries[0];
        if (header.T != JournalEntry.Header) return;
        if (header.AgentId == newAgentId && string.Equals(header.Origin, newOrigin, StringComparison.Ordinal)) return;

        var stamp = clock.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var baseArchive = $"{path}.archived-{stamp}";
        var archivePath = baseArchive;
        for (var n = 2; File.Exists(archivePath); n++) archivePath = $"{baseArchive}-{n}";
        File.Move(path, archivePath);
        log.Write($"archived previous journal (agent {header.AgentId}) to {Path.GetFileName(archivePath)} before starting as agent {newAgentId}");
    }

    public ActionResult Unpair()
    {
        StopWorker();
        if (Directory.Exists(host.DataDir)) host.Identities().Unpair();
        Set(WorkerState.NotPaired, "اتصال قطع شد.");
        log.Write("unpaired");
        return new(true, "اتصال از این کامپیوتر قطع شد. برای باطل شدن کامل، دسترسی را در ERP هم لغو کنید. پرونده‌ی ثبت کارها نگه داشته شد.");
    }

    /// <summary>Saves the new label stock after a job designed for it was set up on the printer, so the window and the next start show it.</summary>
    private Action<MediaSpec> AdoptMedia(Guid localPrinterId) => m => UpdateSettings(s =>
        s.Printer is { } p && p.LocalPrinterId == localPrinterId
            ? s with
            {
                Printer = Math.Abs(m.WidthMm - p.TotalWidthMm) <= MediaRules.ToleranceMm
                    ? p with { HeightMm = m.HeightMm, GapMm = m.GapMm }
                    : p with { WidthMm = m.WidthMm, HeightMm = m.HeightMm, GapMm = m.GapMm, Columns = null, GapXMm = null }
            }
            : s);

    /// <param name="gapMm">Gap between labels, 0 for a continuous roll; NaN keeps 2 mm.</param>
    /// <param name="source">"studio": size and gap follow each Flow Studio job; "fixed": the size given here, other jobs refused.</param>
    /// <param name="columns">Number of labels side by side across the roll (1..6); default 1.</param>
    /// <param name="gapXMm">Horizontal gap between side-by-side labels (mm) when columns > 1; NaN keeps 2 mm.</param>
    public ActionResult SelectPrinter(string queue, string language, int dpi, double widthMm, double heightMm, string? paper = null,
        double gapMm = double.NaN, string? source = null, int columns = 1, double gapXMm = double.NaN)
    {
        if (double.IsNaN(gapMm)) gapMm = MediaRules.DefaultGapMm;
        if (columns < 1 || columns > 6) return new(false, "تعداد ردیف (ستون در عرض رول) باید بین ۱ تا ۶ باشد.");
        if (double.IsNaN(gapXMm)) gapXMm = MediaRules.DefaultGapMm;
        if (columns > 1 && gapXMm is < 0 or > 30) return new(false, "فاصله‌ی افقی بین ردیف‌ها باید بین ۰ تا ۳۰ میلی‌متر باشد.");
        source = source == MediaSource.Fixed ? MediaSource.Fixed : MediaSource.Studio;
        paper = string.IsNullOrWhiteSpace(paper) || paper == "label" ? null : paper.ToLowerInvariant();
        if (paper is not null)
        {
            // Page printer: size from the paper name, resolution and quality from the driver. No DPI is asked for.
            if (PaperSizes.Mm(paper) is not { } mm) return new(false, "اندازه‌ی کاغذ باید A4 یا A5 باشد.");
            (language, dpi, widthMm, heightMm, columns) = ("tspl", 203, mm.WidthMm, mm.HeightMm, 1); // placeholders, never sent: page mode does not register with the ERP
        }
        language = (language ?? "").ToLowerInvariant();
        if (language is not ("tspl" or "zpl")) return new(false, "زبان چاپگر باید TSPL یا ZPL باشد.");
        if (dpi is not (203 or 300 or 600)) return new(false, "DPI باید ۲۰۳، ۳۰۰ یا ۶۰۰ باشد.");
        if (widthMm is < 10 or > 200 || heightMm is < 5 or > 1000 || double.IsNaN(widthMm) || double.IsNaN(heightMm)) return new(false, "اندازه‌ی لیبل خارج از محدوده است (عرض ۱۰ تا ۲۰۰، ارتفاع ۵ تا ۱۰۰۰ میلی‌متر).");
        if (paper is null)
        {
            var totalW = Math.Round(widthMm * columns + (columns > 1 ? gapXMm * (columns - 1) : 0), 2);
            if (totalW > 200) return new(false, $"عرض کل رول ({totalW:0.#}mm برای {columns} ردیف) از ۲۰۰ میلی‌متر بیشتر است.");
        }
        if (gapMm is < 0 or > 30) return new(false, "فاصله‌ی بین لیبل‌ها باید بین ۰ (رول پیوسته) و ۳۰ میلی‌متر باشد.");
        if (platform.RequiresExistingQueue && !platform.Queues().Contains(queue, StringComparer.OrdinalIgnoreCase)) return new(false, "چاپگری با این نام پیدا نشد.");

        StopWorker();
        if (Settings().Printer is { } previous && !string.Equals(previous.Queue, queue, StringComparison.OrdinalIgnoreCase))
            log.Write($"printer changed: previous '{previous.Queue}' " + (previous.Paper is { } pp ? pp : $"{previous.Language} {previous.Dpi}dpi label {previous.Media.Describe()} ({(previous.FollowsStudio ? "follows Flow Studio" : "fixed")})")
                + (previous.ErpPrinterId is { } pid ? $", ERP printer {pid}" : "") + $", last state {_availability?.ToString() ?? "unknown"}" + $" -> new '{queue}'");
        lock (_heldGate) _heldOffline.Clear();
        _availability = null;
        UpdateSettings(s =>
        {
            var old = s.Printer;
            var id = old is not null && string.Equals(old.Queue, queue, StringComparison.OrdinalIgnoreCase) ? old.LocalPrinterId : Guid.NewGuid();
            return s with { Printer = new PrinterSelection(id, queue, language, dpi, widthMm, heightMm, Paper: paper,
                GapMm: paper is null ? gapMm : null, MediaSource: paper is null ? source : null,
                Columns: paper is null && columns > 1 ? columns : null, GapXMm: paper is null && columns > 1 ? gapXMm : null) };
        });
        var savedMedia = new MediaSpec(Math.Round(widthMm * columns + (columns > 1 ? gapXMm * (columns - 1) : 0), 2), heightMm, gapMm);
        log.Write(paper is null ? $"printer selected: '{queue}' {language} {dpi}dpi, label {savedMedia.Describe()} ({columns} col, {source})" : $"page printer selected: '{queue}' {paper}");
        Start();
        return new(true, paper is null
            ? (source == MediaSource.Studio
                ? "چاپگر ذخیره شد. اندازه و فاصله‌ی لیبل از هر طرح فلو استودیو گرفته می‌شود و با عوض شدن آن، چاپگر خودکار کالیبره می‌شود. با «چاپ آزمایشی» درستی را ببینید."
                : "چاپگر ذخیره شد. کارهایی که برای لیبل دیگری طراحی شده‌اند چاپ نمی‌شوند و خطای «عدم تطابق اندازه» می‌گیرند. با «چاپ آزمایشی» درستی را ببینید.")
            : "چاپگر کاغذی ذخیره شد. اندازه‌ی قابل چاپ و کیفیت را درایور چاپگر تعیین می‌کند.");
    }

    public ActionResult SetPaused(bool paused)
    {
        UpdateSettings(s => s with { Paused = paused });
        _paused = paused;
        log.Write(paused ? "paused by operator" : "resumed by operator");
        return new(true, paused ? "ارسال کارهای جدید متوقف شد." : "ارسال از سر گرفته شد.");
    }

    /// <summary>
    /// One cancel for every stage. Before submission: cancelled, nothing printed. While being handed over: refused (cannot be stopped safely).
    /// In the Windows queue: needs <paramref name="confirm"/>; the job is re-read (queue + Windows id + document name) and only that job is
    /// asked to be deleted. That request is not confirmation: the job stays "in the queue" until the spooler shows it complete
    /// (ConfirmedCompleted) or gone (Unknown). Queue calls are bounded by <see cref="QueueCallTimeout"/>.
    /// </summary>
    public ActionResult CancelJob(Guid jobId, bool confirm = false)
    {
        var ledger = _ledger;
        var printer = Settings().Printer;
        if (ledger is null) return new(false, "برنامه در حال کار نیست.");
        try
        {
            var job = ledger.Find(jobId);
            if (job is null) return new(false, "کار پیدا نشد.");
            switch (job.State)
            {
                case JobState.Accepted:
                    return ledger.Cancel(jobId)
                        ? new(true, "کار لغو شد و چیزی برای چاپ فرستاده نشد.")
                        : new(false, "همین حالا به چاپگر فرستاده شد و دیگر از این‌جا لغو نمی‌شود.");
                case JobState.Submitting:
                    return new(false, "کار همین حالا در حال رفتن به صف ویندوز است. چند ثانیه بعد دوباره امتحان کنید.");
                case JobState.SubmittedToSpooler when job.SpoolerJobRef is { } spoolRef && printer is not null:
                    if (!confirm) return new(false, "تأیید لازم است.");
                    if (_watch.CancelRequested(jobId)) return new(true, "درخواست لغو قبلاً به ویندوز داده شده است؛ منتظر پاسخ ویندوز بمانید.");
                    if (!Bounded(() => platform.SpoolerQueue.Probe(printer.Queue, spoolRef, jobId), out var probe))
                        return new(false, "ویندوز به‌موقع پاسخ نداد. چند ثانیه بعد دوباره امتحان کنید.");
                    if (probe.Kind == SpoolProbeKind.Completed)
                    {
                        ledger.ResolveSubmitted(jobId, spoolRef, JobState.ConfirmedCompleted, new Evidence(Evidence.SpoolerReportedComplete, probe.Detail));
                        return new(false, "ویندوز پیش از لغو، چاپ را تمام کرده بود؛ لغو انجام نشد.");
                    }
                    if (probe.Kind == SpoolProbeKind.Gone)
                    {
                        ledger.ResolveSubmitted(jobId, spoolRef, JobState.Unknown, null, SpoolerWatch.GoneCode);
                        return new(false, "این کار دیگر در صف ویندوز نیست. معلوم نیست چاپ شده یا نه؛ «نتیجه نامعلوم» ثبت شد و دوباره چاپ نمی‌شود.");
                    }
                    if (probe.Kind == SpoolProbeKind.Unavailable) return new(false, "صف ویندوز الان در دسترس نیست. کمی بعد دوباره امتحان کنید.");
                    if (!Bounded(() => platform.DeleteSpoolerJob(printer.Queue, spoolRef, jobId), out var deleted) || !deleted)
                        return new(false, "ویندوز حذف را نپذیرفت (شاید کار همین حالا تمام شده باشد).");
                    _watch.RequestedCancel(jobId);
                    log.Write($"job {jobId}: operator asked Windows to delete queue job {spoolRef}");
                    return new(true, "درخواست لغو به ویندوز داده شد. تا ویندوز حذف را نشان ندهد، لغو قطعی نیست. اگر بخشی چاپ شده باشد، نتیجه «نامعلوم» ثبت می‌شود.");
                default:
                    return new(false, "این کار دیگر قابل لغو نیست (تمام شده یا نتیجه‌اش ثبت شده).");
            }
        }
        catch (ObjectDisposedException) { return new(false, "برنامه در حال توقف است."); }
    }

    /// <summary>Kept for the existing route: the in-queue branch of <see cref="CancelJob"/>.</summary>
    public ActionResult DeleteFromSpooler(Guid jobId)
    {
        var job = _ledger?.Find(jobId);
        if (job is not { State: JobState.SubmittedToSpooler, SpoolerJobRef: not null }) return new(false, "فقط کاری که در صف چاپ ویندوز است و هنوز تمام نشده قابل حذف از صف است.");
        return CancelJob(jobId, confirm: true);
    }

    /// <summary>
    /// Prints one calibration label (or A4/A5 page) on the saved printer through the same spooler path as real jobs (RAW document to the same
    /// queue; GDI driver for page printers). It is not an ERP job and never enters the ledger. Reports what Windows actually answered.
    /// </summary>
    public ActionResult TestPrint()
    {
        if (Settings().Printer is not { } printer) return new(false, "اول چاپگر را ذخیره کنید.");
        if (NotReady(printer.Queue) is { } why) return new(false, why);
        if (Interlocked.Exchange(ref _testPrinting, 1) == 1) return new(false, "چاپ آزمایشی قبلی هنوز تمام نشده است.");
        try
        {
            var id = Guid.NewGuid();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var task = Task.Run(() => printer.Paper is not null
                ? platform.PrintTestPage(printer, id, log.Write)
                : SendRaw(printer, id, "test-label", TestBytes(printer)));
            if (!task.Wait(TimeSpan.FromSeconds(20))) return new(false, "ویندوز در ۲۰ ثانیه پاسخ نداد. صف چاپگر را بررسی کنید و بعد دوباره امتحان کنید.");
            var r = task.Result;
            var ms = watch.ElapsedMilliseconds;
            if (r.Outcome == SpoolOutcome.Accepted && printer.Paper is null) _calibrated = printer.Media;
            log.Write($"test print: {r.Outcome} ref {r.SpoolerJobRef} code {r.ErrorCode} in {ms} ms");
            return r.Outcome switch
            {
                SpoolOutcome.Accepted => new(true, $"ویندوز چاپ آزمایشی را در صف گذاشت (شماره‌ی صف {r.SpoolerJobRef}، {ms} میلی‌ثانیه). این یعنی ویندوز کار را گرفته؛ بیرون آمدن برگه را خودتان ببینید."),
                SpoolOutcome.RejectedNothingWritten => new(false, $"ویندوز چاپ آزمایشی را نپذیرفت و چیزی فرستاده نشد ({r.ErrorCode})."),
                _ => new(false, $"معلوم نیست چاپ آزمایشی به چاپگر رسید یا نه ({r.ErrorCode}). صف ویندوز را ببینید."),
            };
        }
        catch (AggregateException ex) { log.Write("test print failed: " + ex.InnerException?.GetType().Name); return new(false, "چاپ آزمایشی انجام نشد؛ معلوم نیست چیزی به صف رفته باشد. صف ویندوز را ببینید."); }
        finally { Volatile.Write(ref _testPrinting, 0); }
    }

    /// <summary>Plain reason the printer cannot print now, or null (ready, or Windows could not tell). Nothing is put in the Windows queue then.</summary>
    private string? NotReady(string queue) =>
        Bounded(() => platform.Availability(queue), out var a) && a is { } now && now != PrinterAvailability.Ready ? AvailabilityText(now) + " چیزی به صف ویندوز فرستاده نشد." : null;

    public static string AvailabilityText(PrinterAvailability a) => a switch
    {
        PrinterAvailability.Offline => "چاپگر خاموش است یا کابل USB آن جدا است.",
        PrinterAvailability.PaperOut => "کاغذ چاپگر تمام شده است.",
        PrinterAvailability.Paused => "صف این چاپگر در ویندوز متوقف (Pause) شده است.",
        PrinterAvailability.Error => "چاپگر خطا دارد (درب باز، ریبون یا گیر کاغذ).",
        _ => "چاپگر آماده است.",
    };

    private byte[] TestBytes(PrinterSelection printer)
    {
        var label = TestLabel.Build(printer.Language, printer.Dpi, printer.WidthMm, printer.HeightMm, printer.Media.GapMm, printer.EffectiveColumns, printer.EffectiveGapXMm);
        if (_calibrated is { } done && MediaRules.Same(done, printer.Media)) return label;
        log.Write($"test print on a label size not measured yet ({printer.Media.Describe()}): calibrating first");
        return [.. MediaRules.Setup(printer.Language, printer.Media, printer.Dpi, calibrate: true), .. label];
    }

    private SpoolResult SendRaw(PrinterSelection printer, Guid id, string what, byte[] bytes) =>
        platform.CreateSpooler(printer, Guid.Empty, log.Write, retain: false).Submit(new SpoolRequest(id, Guid.Empty,
            printer.Language == "zpl" ? PrinterLanguage.Zpl : PrinterLanguage.Tspl, what, Transport.SpoolerRaw, bytes));

    /// <summary>
    /// Sends the saved label size, gap (or continuous mode) and the printer's own sensor calibration. The printer feeds a few labels to measure
    /// them; nothing is printed on them. Not an ERP job; never journaled.
    /// </summary>
    public ActionResult Calibrate()
    {
        if (Settings().Printer is not { } printer) return new(false, "اول چاپگر را ذخیره کنید.");
        if (printer.Paper is not null) return new(false, "کالیبره فقط برای چاپگر لیبل است.");
        if (NotReady(printer.Queue) is { } why) return new(false, why);
        if (Interlocked.Exchange(ref _testPrinting, 1) == 1) return new(false, "دستور قبلی هنوز تمام نشده است.");
        try
        {
            var media = printer.Media;
            var task = Task.Run(() => SendRaw(printer, Guid.NewGuid(), "media-setup", MediaRules.Setup(printer.Language, media, printer.Dpi, calibrate: true)));
            if (!task.Wait(TimeSpan.FromSeconds(20))) return new(false, "ویندوز در ۲۰ ثانیه پاسخ نداد. صف چاپگر را بررسی کنید.");
            var r = task.Result;
            log.Write($"media set-up {media.Describe()}: {r.Outcome} ref {r.SpoolerJobRef} code {r.ErrorCode}");
            if (r.Outcome == SpoolOutcome.Accepted) _calibrated = media;
            return r.Outcome == SpoolOutcome.Accepted
                ? new(true, media.Continuous
                    ? $"چاپگر روی رول پیوسته به عرض {media.WidthMm:0.#} میلی‌متر تنظیم شد (شماره‌ی صف {r.SpoolerJobRef})."
                    : $"دستور کالیبره در صف ویندوز گذاشته شد (شماره‌ی صف {r.SpoolerJobRef}). چاپگر چند لیبل خالی جلو می‌برد تا اندازه و فاصله را خودش اندازه بگیرد؛ بعد چراغ باید ثابت سبز شود.")
                : new(false, $"ویندوز دستور کالیبره را نپذیرفت ({r.ErrorCode}).");
        }
        catch (AggregateException ex) { log.Write("media set-up failed: " + ex.InnerException?.GetType().Name); return new(false, "کالیبره انجام نشد. صف ویندوز را ببینید."); }
        finally { Volatile.Write(ref _testPrinting, 0); }
    }

    /// <summary>What the queue's driver tells about the printer, read off the request thread within a timeout.</summary>
    public sealed record Detection(string Language, string? Driver, DriverPage? Page);

    /// <summary>Guesses the language from the driver name and reads the driver's resolution and label size. "unknown" when it cannot tell.</summary>
    public Detection Detect(string queue)
    {
        if (string.IsNullOrWhiteSpace(queue)) return new("unknown", null, null);
        if (!Bounded(() => (platform.DriverName(queue), platform.DriverPage(queue)), out var r)) return new("unknown", null, null);
        return new(PrinterLanguageGuess.FromDriverName(r.Item1) ?? "unknown", r.Item1, r.Item2);
    }

    public string DetectLanguage(string queue) => Detect(queue).Language;

    /// <summary>Queue names for the control window, refreshed in the background so a slow or offline print server never blocks a page refresh.</summary>
    public IReadOnlyList<string> Queues()
    {
        lock (_queuesGate)
        {
            if (clock.GetUtcNow() - _queuesAt > TimeSpan.FromSeconds(5) && _queuesRefresh is not { IsCompleted: false })
                _queuesRefresh = Task.Run(() =>
                {
                    try { var q = platform.Queues(); lock (_queuesGate) { _queues = q; _queuesAt = clock.GetUtcNow(); } }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { lock (_queuesGate) _queuesAt = clock.GetUtcNow(); }
                });
            if (_queuesAt != DateTimeOffset.MinValue) return _queues;
        }
        _queuesRefresh?.Wait(TimeSpan.FromSeconds(2)); // first call only: give the list a moment
        lock (_queuesGate) return _queues;
    }

    private static bool Bounded<T>(Func<T> call, out T result)
    {
        var task = Task.Run(call);
        try
        {
            if (task.Wait(QueueCallTimeout)) { result = task.Result; return true; }
        }
        catch (AggregateException) { }
        result = default!;
        return false;
    }

    public ActionResult ClearQuarantine()
    {
        var ledger = _ledger;
        if (ledger is null) return new(false, "برنامه در حال کار نیست.");
        if (ledger.QuarantineReason is null) return new(true, "قرنطینه‌ای وجود ندارد.");
        var given = ledger.ClearQuarantine();
        log.Write($"quarantine cleared by the operator; {given.Count} accepted job(s) marked failed without printing");
        return new(true, $"قرنطینه برداشته شد. {given.Count} کار پذیرفته‌شده بدون چاپ ناموفق ثبت شد.");
    }

    public ActionResult SetAutostart(bool enabled)
    {
        try { platform.SetAutostart(enabled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new(false, "تنظیم اجرا با ویندوز انجام نشد."); }
        return new(true, enabled ? "از این به بعد با ورود به ویندوز بدون پنجره اجرا می‌شود." : "اجرا با ویندوز خاموش شد.");
    }

    public void Dispose() { StopWorker(); Updates.Dispose(); _health?.Dispose(); }
}
