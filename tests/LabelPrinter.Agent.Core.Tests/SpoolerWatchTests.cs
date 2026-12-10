using System.Text;
using LabelPrinter.Agent.Core.Jobs;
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
        Check.True(tspl.Contains("BOX 4,4,396,236,2") && tspl.EndsWith("PRINT 1,1\r\n"), "TSPL frame at the label edge, one copy: " + tspl);
        var zpl = Encoding.ASCII.GetString(TestLabel.Build("zpl", 203, 50, 30));
        Check.True(zpl.StartsWith("^XA^PW400^LL240") && zpl.Contains("^PQ1^XZ"), "ZPL 50x30 mm at 203 dpi = 400x240 dots: " + zpl);
        var z300 = Encoding.ASCII.GetString(TestLabel.Build("zpl", 300, 100, 150));
        Check.True(z300.StartsWith("^XA^PW1181^LL1772"), "dots scale with DPI: " + z300);
        Check.Throws<ArgumentOutOfRangeException>(() => TestLabel.Build("escpos", 203, 50, 30), "only label languages");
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
