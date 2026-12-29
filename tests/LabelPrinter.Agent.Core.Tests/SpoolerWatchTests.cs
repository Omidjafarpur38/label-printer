using System.Text;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Jobs;
using LabelPrinter.Agent.Core.Runtime;
using LabelPrinter.Agent.Core.Printing;
using LabelPrinter.Agent.Core.Spooling;
using LabelPrinter.Agent.Core.Tests.Fakes;
using LabelPrinter.Agent.Core.Tests.Harness;

namespace LabelPrinter.Agent.Core.Tests;

/// <summary>Scripted OS queue: per spooler ref, what the queue answers. Unscripted refs are pending.</summary>
internal sealed class ScriptedQueue : ISpoolerQueue
{
    public readonly Dictionary<string, SpoolProbe> Answers = [];
    public readonly List<string> Probed = [], Released = [];
    public Exception? Throw;
    public SpoolProbe Probe(string queue, string spoolerRef, Guid jobId)
    {
        Probed.Add(queue + "#" + spoolerRef + "#" + jobId.ToString("N")[..8]);
        if (Throw is not null) throw Throw;
        return Answers.TryGetValue(spoolerRef, out var a) ? a : new(SpoolProbeKind.Pending, "printing");
    }
    public void Release(string queue, string spoolerRef, Guid jobId) => Released.Add(spoolerRef);
}

public sealed class SpoolerWatchTests
{
    private readonly Rig _r = new();
    private readonly ScriptedQueue _q = new();
    private readonly SpoolerWatch _w = new();
    private readonly List<string> _log = [];

    private Guid Submitted(int n)
    {
        var id = _r.AcceptNew(n);
        Check.Equal(SubmitOutcome.SpoolerInvoked, _r.Ledger.Submit(id, _r.Spooler).Outcome, "fixture submit");
        return id;
    }

    private JobSnapshot Job(Guid id) => _r.Ledger.Find(id)!;

    [Test] public void SpoolerCompletionConfirmsWithSpoolerEvidenceAndReleasesTheRetainedJob()
    {
        var id = Submitted(1);
        _q.Answers["fake-1"] = new(SpoolProbeKind.Completed, "windows job status 0x2080");
        Check.Equal(1, _w.Reconcile(_r.Ledger, _q, "Q", _log.Add), "one resolved");
        Check.Equal(JobState.ConfirmedCompleted, Job(id).State, "completed");
        var ev = _r.Ledger.PendingEvents().Last(e => e.JobId == id);
        Check.Equal(Evidence.SpoolerReportedComplete, ev.Evidence?.Level, "spooler-level evidence, never device-level");
        Check.Sequence(["fake-1"], _q.Released, "the retained queue entry is released after the journal write");
        Check.True(_q.Probed.Single().StartsWith("Q#fake-1#"), "matched by queue name and Windows job id (and job id for the document name)");
    }

    [Test] public void JobThatDisappearsWithoutEvidenceBecomesUnknownAndIsNeverRetried()
    {
        var id = Submitted(1);
        _q.Answers["fake-1"] = new(SpoolProbeKind.Gone, "not_listed");
        _w.Reconcile(_r.Ledger, _q, "Q", _log.Add);
        Check.Equal(JobState.Unknown, Job(id).State, "outcome unknown");
        Check.Equal(SpoolerWatch.GoneCode, Job(id).LastErrorCode, "reason recorded");
        Check.Equal(SubmitOutcome.NotSubmittable, _r.Ledger.Submit(id, _r.Spooler).Outcome, "never submitted again");
        Check.Equal(1, _r.Spooler.Submissions.Count, "one submission in total");
        Check.Equal(0, _w.Reconcile(_r.Ledger, _q, "Q", _log.Add), "nothing left to watch");
    }

    [Test] public void StaleJobFromBeforeARestartIsStillResolved()
    {
        // The old watcher only knew jobs submitted by the running process; after a restart they stayed "in the Windows queue" forever.
        var id = Submitted(1);
        _r.Restart();
        Check.Equal(JobState.SubmittedToSpooler, Job(id).State, "survives restart unchanged");
        _q.Answers["fake-1"] = new(SpoolProbeKind.Completed, "0x80");
        new SpoolerWatch().Reconcile(_r.Ledger, _q, "Q", _log.Add);
        Check.Equal(JobState.ConfirmedCompleted, Job(id).State, "resolved from the journal, not from process memory");
    }

    [Test] public void PendingOfflineAndUnavailableQueuesChangeNothing()
    {
        var a = Submitted(1); var b = Submitted(2);
        _q.Answers["fake-1"] = new(SpoolProbeKind.Pending, "offline");
        _q.Answers["fake-2"] = new(SpoolProbeKind.Unavailable);
        Check.Equal(0, _w.Reconcile(_r.Ledger, _q, "Q", _log.Add), "printer disconnected: no evidence either way");
        Check.Equal(JobState.SubmittedToSpooler, Job(a).State, "still in queue");
        Check.Equal(JobState.SubmittedToSpooler, Job(b).State, "still in queue");
        Check.Equal("offline", _w.Status(a), "operator sees why");
        Check.Equal("unavailable", _w.Status(b), "operator sees why");
        _q.Throw = new InvalidOperationException("spooler service stopped");
        _w.Reconcile(_r.Ledger, _q, "Q", _log.Add);
        Check.Equal(JobState.SubmittedToSpooler, Job(a).State, "a failing probe is not evidence and does not stop the worker");
    }

    [Test] public void CancelRequestIsNotConfirmationAndCompletionThatWinsTheRaceIsRecorded()
    {
        var id = Submitted(1);
        _w.RequestedCancel(id);
        _w.Reconcile(_r.Ledger, _q, "Q", _log.Add);
        Check.Equal(JobState.SubmittedToSpooler, Job(id).State, "a delete request alone changes nothing");
        _q.Answers["fake-1"] = new(SpoolProbeKind.Completed, "0x80");
        _w.Reconcile(_r.Ledger, _q, "Q", _log.Add);
        Check.Equal(JobState.ConfirmedCompleted, Job(id).State, "it printed before the delete took effect");
        Check.True(!_w.CancelRequested(id), "request forgotten once resolved");
    }

    [Test] public void CancelledJobThatVanishesIsUnknownWithTheCancelReason()
    {
        var id = Submitted(1);
        _w.RequestedCancel(id);
        _q.Answers["fake-1"] = new(SpoolProbeKind.Gone, "not_listed");
        _w.Reconcile(_r.Ledger, _q, "Q", _log.Add);
        Check.Equal(JobState.Unknown, Job(id).State, "part of it may have printed: unknown, not cancelled");
        Check.Equal(SpoolerWatch.CancelledCode, Job(id).LastErrorCode, "cancel reason");
    }

    [Test] public void ResolutionIsCompareAndSetAndNeverThrowsOnARace()
    {
        var id = Submitted(1);
        Check.True(!_r.Ledger.ResolveSubmitted(id, "fake-999", JobState.Unknown, null, "X"), "another Windows job id: no change");
        var wins = 0;
        Parallel.For(0, 16, i =>
        {
            var ok = i % 2 == 0
                ? _r.Ledger.ResolveSubmitted(id, "fake-1", JobState.ConfirmedCompleted, new Evidence(Evidence.SpoolerReportedComplete, "race"))
                : _r.Ledger.ResolveSubmitted(id, "fake-1", JobState.Unknown, null, "RACE");
            if (ok) Interlocked.Increment(ref wins);
        });
        Check.Equal(1, wins, "exactly one observer resolves the job");
        Check.True(Job(id).State is JobState.ConfirmedCompleted or JobState.Unknown, "resolved once");
        Check.Throws<ArgumentOutOfRangeException>(() => _r.Ledger.ResolveSubmitted(id, "fake-1", JobState.Failed, null), "only completed/unknown");
    }

    [Test] public void AcceptedAndUnknownJobsAreNotProbed()
    {
        _r.AcceptNew(1);
        Check.Equal(0, _w.Reconcile(_r.Ledger, _q, "Q", _log.Add), "nothing to do");
        Check.Equal(0, _q.Probed.Count, "the queue is only asked about jobs Windows accepted");
    }
}

public sealed class TestPrintTests
{
    [Test] public void TestLabelMatchesTheDeclaredSizeInEachLanguage()
    {
        var tspl = Encoding.ASCII.GetString(TestLabel.Build("tspl", 203, 50, 30));
        Check.True(tspl.StartsWith("SIZE 50 mm,30 mm\r\n"), "TSPL size: " + tspl);
        Check.True(!tspl.Contains("BOX ") && tspl.Contains("FLOW PRINT TEST") && tspl.EndsWith("PRINT 1,1\r\n"), "TSPL centered test without outer border, one copy: " + tspl);
        var zpl = Encoding.ASCII.GetString(TestLabel.Build("zpl", 203, 50, 30));
        Check.True(zpl.StartsWith("^XA^MNY^PW400^LL240") && zpl.Contains("^PQ1^XZ"), "ZPL 50x30 mm at 203 dpi = 400x240 dots: " + zpl);
        var z300 = Encoding.ASCII.GetString(TestLabel.Build("zpl", 300, 100, 150));
        Check.True(z300.StartsWith("^XA^MNY^PW1181^LL1772"), "dots scale with DPI: " + z300);
        Check.Throws<ArgumentOutOfRangeException>(() => TestLabel.Build("escpos", 203, 50, 30), "only label languages");
    }

    [Test] public void TextStaysInsideTheFrameOnANarrowLabel()
    {
        // INNO photo: on a 30 mm label the 16-dot font ran past the frame. 30 mm at 203 dpi = 240 dots; 15 characters must fit inside.
        var narrow = Encoding.ASCII.GetString(TestLabel.Build("tspl", 203, 30, 80, 0));
        Check.True(narrow.Contains("\"2\",0,1,1,\"FLOW PRINT TEST\""), "12-dot font on 30 mm: " + narrow);
        var wide = Encoding.ASCII.GetString(TestLabel.Build("tspl", 203, 100, 65));
        Check.True(wide.Contains("\"3\",0,1,1,\"FLOW PRINT TEST\""), "16-dot font where it fits: " + wide);
    }

    [Test] public void PaperSizesAreIsoPortrait()
    {
        Check.Equal((210.0, 297.0), PaperSizes.Mm("a4")!.Value, "A4");
        Check.Equal((148.0, 210.0), PaperSizes.Mm("a5")!.Value, "A5");
        Check.True(PaperSizes.Mm("letter") is null, "anything else refused");
    }

    [Test] public void LanguageGuessIsConclusiveOnlyForClearDriverNames()
    {
        Check.Equal("zpl", PrinterLanguageGuess.FromDriverName("ZDesigner ZD421-203dpi ZPL"), "Zebra");
        Check.Equal("tspl", PrinterLanguageGuess.FromDriverName("TSC TE244"), "TSC");
        Check.Equal("tspl", PrinterLanguageGuess.FromDriverName("Generic TSPL Driver"), "TSPL");
        Check.Equal(null, PrinterLanguageGuess.FromDriverName("Xprinter XP-365B"), "ambiguous vendor");
        Check.Equal("tspl", PrinterLanguageGuess.FromDriverName("4BARCODE 4B-2054TF"), "the INNO test printer's driver (TSC-compatible)");
        Check.Equal(null, PrinterLanguageGuess.FromDriverName("Godex G500 EZPL"), "EZPL is not ZPL");
        Check.Equal(null, PrinterLanguageGuess.FromDriverName("ZDesigner LP 2844 (EPL)"), "a Zebra EPL driver is not guessed from the brand");
        Check.Equal(null, PrinterLanguageGuess.FromDriverName("Microsoft Print to PDF"), "not a label printer");
        Check.Equal(null, PrinterLanguageGuess.FromDriverName("TSC ZPL emulation"), "both: inconclusive");
        Check.Equal(null, PrinterLanguageGuess.FromDriverName(null), "no driver");
    }
}

/// <summary>Cancel, completion, disconnect, test print and language detection through the real control panel and worker.</summary>
public sealed class PanelQueueTests : IDisposable
{
    private readonly PanelBench _b = new();
    public void Dispose() => _b.Dispose();

    private Guid InQueue(int n)
    {
        _b.PairAndSelect();
        var id = _b.Enqueue(n);
        PanelBench.WaitFor(() => _b.JobState(id) == "submitted_to_spooler", "submitted");
        return id;
    }

    [Test] public void CancelInTheQueueIsOnlyARequestUntilWindowsShowsTheOutcome()
    {
        var id = InQueue(21);
        _b.Platform.DeleteMakesGone = false; // Windows accepts the request but is still printing the job
        Check.True(_b.Post($"/api/jobs/{id:D}/cancel").Status == 400, "an in-queue cancel needs confirmation");
        var r = _b.Post($"/api/jobs/{id:D}/cancel", new { confirm = true });
        Check.True(r.Status == 200, "request accepted: " + r.Body);
        Thread.Sleep(2500);
        Check.Equal("submitted_to_spooler", _b.JobState(id), "not called cancelled or unknown on a request alone");
        Check.True(_b.Job(id)!["cancelRequested"]!.GetValue<bool>(), "the page shows the pending request");
        lock (_b.Platform.Completed) _b.Platform.Completed.Add("fake-1");
        PanelBench.WaitFor(() => _b.JobState(id) == "confirmed_completed", "the print finished first and that is what is recorded");
        Check.Sequence(["Test Queue#fake-1"], _b.Platform.DeleteRequests, "only the matched job was asked to be deleted");
        Check.Equal(1, _b.Platform.Spooler.Submissions.Count, "never resubmitted");
    }

    [Test] public void CancelAfterWindowsFinishedIsRefusedAndRecordsTheCompletion()
    {
        var id = InQueue(22);
        _b.Platform.QueueUnavailable = true; // keep the worker from seeing it first
        lock (_b.Platform.Completed) _b.Platform.Completed.Add("fake-1");
        _b.Platform.QueueUnavailable = false;
        var r = _b.Post($"/api/jobs/{id:D}/cancel", new { confirm = true });
        Check.True(r.Status == 400, "too late: " + r.Body);
        PanelBench.WaitFor(() => _b.JobState(id) == "confirmed_completed", "completion recorded");
        Check.Equal(0, _b.Platform.DeleteRequests.Count, "nothing was deleted");
    }

    [Test] public void DisconnectedPrinterKeepsTheJobInTheQueueAndShowsWhy()
    {
        _b.Platform.QueueUnavailable = true;
        var id = InQueue(24);
        PanelBench.WaitFor(() => _b.Job(id)?["spoolerStatus"]?.GetValue<string>() == "unavailable", "status shown");
        Thread.Sleep(1500);
        Check.Equal("submitted_to_spooler", _b.JobState(id), "no evidence: neither completed nor unknown");
        var r = _b.Post($"/api/jobs/{id:D}/cancel", new { confirm = true });
        Check.True(r.Status == 400 && _b.Platform.DeleteRequests.Count == 0, "no blind delete while the queue cannot be read");
        _b.Platform.QueueUnavailable = false;
        lock (_b.Platform.Deleted) _b.Platform.Deleted.Add("Test Queue#fake-1"); // the queue was cleared while the printer was away
        PanelBench.WaitFor(() => _b.JobState(id) == "unknown", "gone without evidence: unknown");
        Check.Equal(1, _b.Platform.Spooler.Submissions.Count, "not retried");
    }

    [Test] public void ResolvedJobsLeaveTheActiveListButKeepTheirHistoryFields()
    {
        var done = InQueue(25);
        lock (_b.Platform.Completed) _b.Platform.Completed.Add("fake-1");
        PanelBench.WaitFor(() => _b.JobState(done) == "confirmed_completed", "completed");
        _b.Erp.Erp.FailNext("accept", MockErp.Fault.RequestLost); // held locally, not yet submitted (as in AcceptedJobCanBeCancelledAndIsNeverSubmitted)
        var waiting = _b.Enqueue(26);
        PanelBench.WaitFor(() => _b.JobState(waiting) == "accepted_by_agent", "accepted");
        var jobs = _b.State()["jobs"]!.AsArray();
        Check.Equal(waiting.ToString("D"), jobs[0]!["id"]!.GetValue<string>(), "active jobs come first");
        var h = _b.Job(done)!;
        Check.True(h["kind"] is not null && h["createdAt"] is not null && h["copies"] is not null, "history keeps kind, submission time and copies: " + h);
    }

    [Test] public void TestPrintUsesTheNormalSpoolerPathAndReportsWhatWindowsAnswered()
    {
        _b.PairAndSelect();
        Check.True(_b.Post("/api/printer/test").Status == 400, "needs confirmation");
        var r = _b.Post("/api/printer/test", new { confirm = true });
        Check.True(r.Status == 200 && r.Body["message"]!.GetValue<string>().Contains("fake-1"), "Windows job number shown: " + r.Body);
        var sent = _b.Platform.Spooler.Submissions.Single();
        Check.True(Encoding.ASCII.GetString(sent.Payload).StartsWith("SIZE 50 mm,30 mm"), "a TSPL label of the saved size");
        Check.True(!_b.Platform.RetainFlags.Last(), "a test print is not retained in the queue");
        Check.True(_b.State()["jobs"]!.AsArray().Count == 0, "not an ERP job: the ledger is untouched");
        _b.Platform.Spooler.Then(new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: "PRINTER_OPEN_FAILED"));
        var refused = _b.Post("/api/printer/test", new { confirm = true });
        Check.True(refused.Status == 400 && refused.Body["message"]!.GetValue<string>().Contains("PRINTER_OPEN_FAILED"), "refusal shown as is: " + refused.Body);
    }

    [Test] public void PagePrinterUsesTheDriverWithoutDpiAndIsNotRegisteredWithTheErp()
    {
        _b.PairAndSelect();
        var r = _b.Post("/api/printer", new { queue = "Other Queue", paper = "a5" });
        Check.True(r.Status == 200, "saved without a DPI: " + r.Body);
        var p = _b.State()["printer"]!;
        Check.Equal("a5", p["paper"]!.GetValue<string>(), "paper kept");
        Check.Equal(148.0, p["widthMm"]!.GetValue<double>(), "A5 width");
        Check.Equal("NoPrinter", _b.State()["state"]!.GetValue<string>(), "no ERP jobs on a page printer (contract knows TSPL/ZPL only)");
        Check.True(_b.Post("/api/printer/test", new { confirm = true }).Status == 200, "test page printed");
        Check.Sequence([("Other Queue", "a5")], _b.Platform.TestPages, "through the driver, on A5");
        Check.True(_b.Post("/api/printer", new { queue = "Other Queue", paper = "letter" }).Status == 400, "unknown paper refused");
    }

    [Test] public void LanguageDetectionIsAsyncBoundedAndSaysUnknownWhenUnsure()
    {
        _b.Platform.Driver = "ZDesigner GK420t";
        var zpl = _b.Post("/api/printer/detect", new { queue = "Test Queue" });
        Check.Equal("zpl", zpl.Body["language"]!.GetValue<string>(), "clear driver name");
        _b.Platform.Driver = "Generic / Text Only";
        Check.Equal("unknown", _b.Post("/api/printer/detect", new { queue = "Test Queue" }).Body["language"]!.GetValue<string>(), "inconclusive");
        _b.Platform.DriverCall = () => { Thread.Sleep(15000); return "ZDesigner"; };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var slow = _b.Post("/api/printer/detect", new { queue = "Test Queue" });
        Check.Equal("unknown", slow.Body["language"]!.GetValue<string>(), "timeout = unknown");
        Check.True(watch.Elapsed < TimeSpan.FromSeconds(8), "answered within the timeout: " + watch.Elapsed);
    }
}

/// <summary>Label stock: following the Flow Studio design, fixed stock with mismatch refusal, set-up and calibration commands.</summary>
public sealed class MediaTests
{
    private static readonly MediaSpec Loaded = new(100, 65, 2);

    [Test] public void MismatchNamesWhatDiffersAndToleratesRounding()
    {
        Check.Equal("MEDIA_HEIGHT_MISMATCH", MediaRules.Mismatch(new(100, 60, 2), Loaded), "the INNO case: 100x60 design on 100x65 labels");
        Check.Equal("MEDIA_WIDTH_MISMATCH", MediaRules.Mismatch(new(80, 65, 2), Loaded), "width");
        Check.Equal("MEDIA_GAP_MISMATCH", MediaRules.Mismatch(new(100, 65, 3), Loaded), "gap");
        Check.Equal("MEDIA_MODE_MISMATCH", MediaRules.Mismatch(new(100, 65, 0), Loaded), "continuous design on gap labels");
        Check.Equal(null, MediaRules.Mismatch(new(100.4, 64.6, 2.3), Loaded), "rounding (inches, dots) is not another stock");
        Check.Equal(null, MediaRules.Mismatch(new(100, 140, 0), new(100, 65, 0)), "a continuous roll takes any length");
        Check.Equal("MEDIA_WIDTH_MISMATCH", MediaRules.Mismatch(new(60, 140, 0), new(100, 65, 0)), "but not another width");
    }

    [Test] public void SetupCommandsSetSizeGapOrContinuousAndCalibrateOnlyGapStock()
    {
        var gap = Encoding.ASCII.GetString(MediaRules.Setup("tspl", Loaded, 203, calibrate: true));
        Check.Equal("SIZE 100 mm,65 mm\r\nGAP 2 mm,0 mm\r\nOFFSET 0 mm\r\nREFERENCE 0,0\r\nSHIFT 0\r\nSET TEAR ON\r\nGAPDETECT\r\nHOME\r\n", gap, "TSPL gap labels + sensor calibration, nothing printed");
        var cont = Encoding.ASCII.GetString(MediaRules.Setup("tspl", new(100, 150, 0), 203, calibrate: true));
        Check.Equal("SIZE 100 mm,150 mm\r\nGAP 0 mm,0 mm\r\n", cont, "TSPL continuous: GAP 0, no gap detection");
        var zpl = Encoding.ASCII.GetString(MediaRules.Setup("zpl", Loaded, 203, calibrate: true));
        Check.Equal("^XA^MNY^PW799^LL519^XZ\n~JC\n", zpl, "ZPL web sensing + calibration, dots at 203 dpi");
        Check.True(Encoding.ASCII.GetString(MediaRules.Setup("zpl", new(100, 150, 0), 300, calibrate: true)).StartsWith("^XA^MNN^PW1181^LL1772^XZ"), "ZPL continuous");
        Check.True(!Encoding.ASCII.GetString(TestLabel.Build("tspl", 203, 100, 150, 0)).Contains("GAP 2"), "test label on a continuous roll");
        Check.True(Encoding.ASCII.GetString(TestLabel.Build("tspl", 203, 100, 150, 0)).Contains("GAP 0 mm,0 mm\r\nSPEED 3"), "continuous, slow for quality");
    }

    private static (MediaFollowingSpooler Spooler, FakeSpooler Jobs, FakeSpooler Setup, List<MediaSpec> Adopted) Following(JobOutput? output, MediaSpec current)
    {
        var jobs = new FakeSpooler(); var setup = new FakeSpooler(); var adopted = new List<MediaSpec>();
        return (new MediaFollowingSpooler(jobs, setup, _ => output, current, "tspl", 203, adopted.Add, _ => { }), jobs, setup, adopted);
    }

    private static SpoolRequest Request(Guid id) => new(id, Rig.Printer, PrinterLanguage.Tspl, "tspl-bitmap-v1", Transport.SpoolerRaw, Rig.Payload());

    [Test] public void FollowingFlowStudioCalibratesOnlyWhenTheDesignChangesTheStock()
    {
        var output = Rig.Envelope(Rig.Payload()).Output with { MediaWidthMm = 100, MediaHeightMm = 65, GapMm = 2 };
        var same = Following(output, Loaded);
        Check.Equal(SpoolOutcome.Accepted, same.Spooler.Submit(Request(Guid.NewGuid())).Outcome, "same stock");
        Check.Equal(0, same.Setup.Submissions.Count, "no set-up, no wasted labels");
        Check.Equal(1, same.Jobs.Submissions.Count, "the job goes straight through");

        var changed = Following(output, new(100, 60, 2));
        var id = Guid.NewGuid();
        Check.Equal(SpoolOutcome.Accepted, changed.Spooler.Submit(Request(id)).Outcome, "printed after set-up");
        Check.True(Encoding.ASCII.GetString(changed.Setup.Submissions.Single().Payload).Contains("SIZE 100 mm,65 mm\r\nGAP 2 mm,0 mm\r\n") && Encoding.ASCII.GetString(changed.Setup.Submissions.Single().Payload).Contains("GAPDETECT"), "set-up for the design's stock first");
        Check.True(changed.Jobs.Submissions.Single().Payload.SequenceEqual(Rig.Payload()), "the job's own bytes, unchanged");
        Check.Equal(new MediaSpec(100, 65, 2), changed.Adopted.Single(), "the new stock is saved");
        changed.Spooler.Submit(Request(Guid.NewGuid()));
        Check.Equal(1, changed.Setup.Submissions.Count, "the next job on the same stock needs no set-up");

        var absent = Following(output with { MediaWidthMm = null, MediaHeightMm = null, GapMm = null }, Loaded);
        absent.Spooler.Submit(Request(Guid.NewGuid()));
        Check.Equal(0, absent.Setup.Submissions.Count, "no media in the envelope: the saved stock is kept");
    }

    [Test] public void RefusedSetupMeansTheJobIsNotWrittenAtAll()
    {
        var output = Rig.Envelope(Rig.Payload()).Output with { MediaWidthMm = 100, MediaHeightMm = 65, GapMm = 2 };
        var f = Following(output, new(50, 30, 2));
        f.Setup.Then(new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: "PRINTER_OPEN_FAILED"));
        var r = f.Spooler.Submit(Request(Guid.NewGuid()));
        Check.Equal(SpoolOutcome.RejectedNothingWritten, r.Outcome, "certain: nothing of the job was written");
        Check.Equal("MEDIA_SETUP_FAILED", r.ErrorCode, "code");
        Check.Equal(0, f.Jobs.Submissions.Count, "job not sent onto a printer set up for another label");
        Check.Equal(0, f.Adopted.Count, "the stock is not changed");
    }

    [Test] public void FixedStockRefusesOtherDesignsBeforeDownloadAndStudioModeTakesThem()
    {
        var env = Rig.Envelope(Rig.Payload()) with { PrinterId = Rig.Printer };
        env = env with { Output = env.Output with { MediaWidthMm = 100, MediaHeightMm = 60, GapMm = 2 } };
        var fixedStock = new AgentSettings(new PrinterSelection(Guid.NewGuid(), "Q", "tspl", 203, 100, 65, Rig.Printer, GapMm: 2, MediaSource: MediaSource.Fixed));
        Check.Equal("MEDIA_HEIGHT_MISMATCH", fixedStock.Refuse(env), "fixed stock: refused, never printed shifted");
        Check.Equal(null, fixedStock.Refuse(env with { Output = env.Output with { MediaHeightMm = 65 } }), "matching design accepted");
        var studio = fixedStock with { Printer = fixedStock.Printer! with { MediaSource = MediaSource.Studio } };
        Check.Equal(null, studio.Refuse(env), "following Flow Studio: the design decides");
        Check.Equal("PRINTER_DPI_MISMATCH", studio.Refuse(env with { Output = env.Output with { Dpi = 300 } }), "but a 300 dpi design on a 203 dpi printer is still refused");
    }

    [Test] public void OlderSettingsFollowFlowStudioWithATwoMillimetreGap()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lp-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"),
                "{\"Printer\":{\"LocalPrinterId\":\"" + Guid.NewGuid() + "\",\"Queue\":\"INNO\",\"Language\":\"tspl\",\"Dpi\":203,\"WidthMm\":100,\"HeightMm\":60,\"ErpPrinterId\":null},\"Paused\":false}");
            var p = AgentSettings.Load(dir).Printer!;
            Check.True(p.FollowsStudio, "absent source = follow Flow Studio");
            Check.Equal(new MediaSpec(100, 60, 2), p.Media, "absent gap = 2 mm");
            AgentSettings.Load(dir).Save(dir);
            Check.True(!File.ReadAllText(Path.Combine(dir, "settings.json")).Contains("GapMm"), "rewritten unchanged: older programs still read it");
        }
        finally { Directory.Delete(dir, true); }
    }
}

/// <summary>The printer form, calibration and Flow Studio sizes through the real control panel and worker.</summary>
public sealed class PanelMediaTests : IDisposable
{
    private readonly PanelBench _b = new();
    public void Dispose() => _b.Dispose();

    [Test] public void AJobDesignedForAnotherLabelSetsUpThePrinterFirstAndTheWindowShowsTheNewSize()
    {
        _b.PairAndSelect(); // 50x30, follows Flow Studio
        var id = _b.Enqueue(31, o => o with { MediaWidthMm = 100, MediaHeightMm = 65, GapMm = 2 });
        PanelBench.WaitFor(() => _b.JobState(id) == "submitted_to_spooler", "submitted");
        var sent = _b.Platform.Spooler.Submissions;
        Check.Equal(2, sent.Count, "set-up, then the job");
        Check.True(Encoding.ASCII.GetString(sent[0].Payload).Contains("SIZE 100 mm,65 mm\r\nGAP 2 mm,0 mm\r\n") && Encoding.ASCII.GetString(sent[0].Payload).Contains("GAPDETECT"), "set-up for 100x65 first");
        Check.Equal(id, sent[1].JobId, "then the job itself");
        var p = _b.State()["printer"]!;
        Check.Equal(65.0, p["heightMm"]!.GetValue<double>(), "the window shows the size of the design");
        Check.Equal(65.0, _b.Job(id)!["media"]!["heightMm"]!.GetValue<double>(), "the job shows the size it was designed for");
        Check.Sequence([true, false], _b.Platform.RetainFlags.Take(2).ToList(), "the job is kept in the queue to read its completion; the set-up job is not");
    }

    [Test] public void FixedStockRefusesAMismatchedJobWithAClearCodeAndPrintsNothing()
    {
        _b.PairAndSelect();
        var r = _b.Post("/api/printer", new { queue = "Test Queue", language = "tspl", dpi = 203, widthMm = 50, heightMm = 65, gapMm = 2, source = "fixed" });
        Check.True(r.Status == 200 && r.Body["message"]!.GetValue<string>().Contains("عدم تطابق"), "saved: " + r.Body);
        PanelBench.WaitFor(() => _b.State()["state"]!.GetValue<string>() == "Running", "running");
        var id = _b.Enqueue(32); // designed for 50x30
        PanelBench.WaitFor(() => _b.Job(id)?["error"]?.GetValue<string>() == "MEDIA_HEIGHT_MISMATCH", "refused with the reason");
        Check.Equal("failed", _b.JobState(id), "failed: nothing printed");
        Check.Equal(0, _b.Platform.Spooler.Submissions.Count, "nothing reached the printer");
        Check.Equal("fixed", _b.State()["printer"]!["source"]!.GetValue<string>(), "source kept");
    }

    [Test] public void CalibrationAndContinuousRollGoThroughTheSamePath()
    {
        _b.PairAndSelect();
        Check.True(_b.Post("/api/printer/calibrate").Status == 400, "needs confirmation");
        var r = _b.Post("/api/printer/calibrate", new { confirm = true });
        Check.True(r.Status == 200, "calibration queued: " + r.Body);
        Check.Equal("SIZE 50 mm,30 mm\r\nGAP 2 mm,0 mm\r\nOFFSET 0 mm\r\nREFERENCE 0,0\r\nSHIFT 0\r\nSET TEAR ON\r\nGAPDETECT\r\nHOME\r\n", Encoding.ASCII.GetString(_b.Platform.Spooler.Submissions.Single().Payload), "saved stock + sensor calibration");
        Check.True(_b.Post("/api/printer", new { queue = "Test Queue", language = "tspl", dpi = 203, widthMm = 100, heightMm = 150, gapMm = 0 }).Status == 200, "continuous roll saved");
        Check.Equal(0.0, _b.State()["printer"]!["gapMm"]!.GetValue<double>(), "gap 0 = continuous");
        Check.True(_b.Post("/api/printer/test", new { confirm = true }).Status == 200, "test print");
        Check.True(Encoding.ASCII.GetString(_b.Platform.Spooler.Submissions.Last().Payload).Contains("GAP 0 mm,0 mm"), "test label printed as continuous");
        Check.True(_b.Post("/api/printer", new { queue = "Test Queue", language = "tspl", dpi = 203, widthMm = 50, heightMm = 30, gapMm = 31 }).Status == 400, "gap out of range");
    }

    [Test] public void DetectionReadsTheDriversResolutionAndLabelSize()
    {
        _b.Platform.Driver = "4BARCODE 4B-2054TF";
        _b.Platform.Page = new DriverPage(203, 100, 65);
        var r = _b.Post("/api/printer/detect", new { queue = "Test Queue" }).Body;
        Check.Equal("tspl", r["language"]!.GetValue<string>(), "4BARCODE is TSPL");
        Check.Equal(203, r["dpi"]!.GetValue<int>(), "resolution from the driver");
        Check.Equal(65.0, r["pageHeightMm"]!.GetValue<double>(), "label size set in the driver");
        Check.True(r["message"]!.GetValue<string>().Contains("4BARCODE"), "the driver is named: " + r);
    }
}

/// <summary>Printer off or unplugged: jobs from Flow Studio are held here (never piled up in the Windows queue) until the operator decides.</summary>
public sealed class PanelOfflineTests : IDisposable
{
    private readonly PanelBench _b = new();
    public void Dispose() => _b.Dispose();

    [Test] public void JobsArrivingWhileThePrinterIsOffAreHeldUntilTheOperatorReleasesThem()
    {
        _b.PairAndSelect();
        _b.Platform.Avail = PrinterAvailability.Offline;
        PanelBench.WaitFor(() => _b.State()["printerState"]?.GetValue<string>() == "Offline", "offline seen");
        var id = _b.Enqueue(41);
        PanelBench.WaitFor(() => _b.Job(id)?["held"]?.GetValue<bool>() == true, "held");
        Check.Equal("accepted_by_agent", _b.JobState(id), "accepted, not sent");
        Check.True(_b.State()["printerStateText"]!.GetValue<string>().Contains("خاموش"), "the reason is named");
        Check.True(_b.Post("/api/printer/test", new { confirm = true }) is { Status: 400 } t && t.Body["message"]!.GetValue<string>().Contains("خاموش"), "a test print is refused, not queued");
        _b.Platform.Avail = PrinterAvailability.Ready;
        PanelBench.WaitFor(() => _b.State()["printerState"]?.GetValue<string>() == "Ready", "back on");
        Thread.Sleep(1500);
        Check.Equal("accepted_by_agent", _b.JobState(id), "still waiting for the operator's decision");
        Check.Equal(0, _b.Platform.Spooler.Submissions.Count, "nothing reached Windows");
        Check.True(_b.Post("/api/held/release").Status == 200, "released");
        PanelBench.WaitFor(() => _b.JobState(id) == "submitted_to_spooler", "printed after release");
        Check.True(_b.State()["log"]!.AsArray().Any(l => l!.GetValue<string>().Contains("Ready -> Offline") || l!.GetValue<string>().Contains("-> Offline")), "the event list shows the printer going off");
    }

    [Test] public void ClearingTheHeldListCancelsThemAndPrintsNothing()
    {
        _b.PairAndSelect();
        _b.Platform.Avail = PrinterAvailability.Offline;
        PanelBench.WaitFor(() => _b.State()["printerState"]?.GetValue<string>() == "Offline", "offline seen");
        var a = _b.Enqueue(42); var c = _b.Enqueue(43);
        PanelBench.WaitFor(() => _b.Job(a)?["held"]?.GetValue<bool>() == true && _b.Job(c)?["held"]?.GetValue<bool>() == true, "both held");
        Check.True(_b.Post("/api/queue/clear", new { onlyHeld = true }).Status == 400, "needs confirmation");
        var r = _b.Post("/api/queue/clear", new { confirm = true, onlyHeld = true });
        Check.True(r.Status == 200 && r.Body["message"]!.GetValue<string>().Contains("2 کار لغو شد"), "cleared: " + r.Body);
        Check.Equal("cancelled", _b.JobState(a), "cancelled");
        Check.Equal("cancelled", _b.JobState(c), "cancelled");
        Check.Equal(0, _b.Platform.Spooler.Submissions.Count, "nothing printed");
    }

    [Test] public void WithPrintWhenBackHeldJobsGoAsSoonAsThePrinterIsReady()
    {
        _b.PairAndSelect();
        Check.True(_b.Post("/api/settings/held-policy", new { enabled = true }).Status == 200, "policy saved");
        Check.True(_b.State()["heldPolicy"]!.GetValue<bool>(), "policy shown");
        _b.Platform.Avail = PrinterAvailability.PaperOut;
        PanelBench.WaitFor(() => _b.State()["printerState"]?.GetValue<string>() == "PaperOut", "paper out seen");
        var id = _b.Enqueue(44);
        PanelBench.WaitFor(() => _b.Job(id)?["held"]?.GetValue<bool>() == true, "held");
        _b.Platform.Avail = PrinterAvailability.Ready;
        PanelBench.WaitFor(() => _b.JobState(id) == "submitted_to_spooler", "sent when ready");
    }

    [Test] public void AutomaticUpdateIsOnByDefaultAndWaitsForAPrintingJob()
    {
        _b.PairAndSelect();
        Check.True(_b.State()["autoUpdate"]!.GetValue<bool>(), "on by default");
        Check.True(_b.Service.CanAutoUpdate(), "idle: may install");
        var id = _b.Enqueue(45);
        PanelBench.WaitFor(() => _b.JobState(id) == "submitted_to_spooler", "in the Windows queue");
        Check.True(!_b.Service.CanAutoUpdate(), "a job in the Windows queue blocks the install");
        Check.True(_b.Post("/api/settings/autoupdate", new { enabled = false }).Status == 200 && !_b.State()["autoUpdate"]!.GetValue<bool>(), "turned off");
    }
}

public sealed class PanelReadySettleTests : IDisposable
{
    private readonly PanelBench _b = new();
    public void Dispose() => _b.Dispose();

    [Test] public void ABriefReadyWhileThePrinterFlapsSendsNothing()
    {
        _b.Service.ReadySettle = TimeSpan.FromSeconds(2);
        _b.PairAndSelect();
        _b.Platform.Avail = PrinterAvailability.Offline;
        PanelBench.WaitFor(() => _b.State()["printerState"]?.GetValue<string>() == "Offline", "offline seen");
        Check.True(_b.Post("/api/settings/held-policy", new { enabled = true }).Status == 200, "print when back");
        var id = _b.Enqueue(46);
        PanelBench.WaitFor(() => _b.Job(id)?["held"]?.GetValue<bool>() == true, "held");
        // Unplugging/plugging USB: Ready for a moment, then Offline again (INNO report 3).
        _b.Platform.Avail = PrinterAvailability.Ready;
        Thread.Sleep(700);
        _b.Platform.Avail = PrinterAvailability.Offline;
        Thread.Sleep(1500);
        Check.Equal("Offline", _b.State()["printerState"]!.GetValue<string>(), "a blip does not count as ready");
        Check.Equal(0, _b.Platform.Spooler.Submissions.Count, "nothing sent during the blip");
        _b.Platform.Avail = PrinterAvailability.Ready;
        PanelBench.WaitFor(() => _b.JobState(id) == "submitted_to_spooler", "sent once Ready held");
    }
}
