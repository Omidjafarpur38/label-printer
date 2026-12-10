using System.Collections.Concurrent;
using LabelPrinter.Agent.Core.Jobs;

namespace LabelPrinter.Agent.Core.Spooling;

public enum SpoolProbeKind
{
    /// <summary>The queue lists this exact job (queue + Windows job id + our document name) and it has not finished.</summary>
    Pending,
    /// <summary>The spooler itself reports the job printed/complete. Spooler-level evidence only, never device-level.</summary>
    Completed,
    /// <summary>The job (or its queue) is no longer listed, or the id now names another document. Proves nothing about paper.</summary>
    Gone,
    /// <summary>The queue could not be asked right now (spooler busy, network printer server down). Not evidence of anything.</summary>
    Unavailable,
}

/// <param name="Detail">Short status for the operator (e.g. "offline", "paper_out"); never used as evidence.</param>
public sealed record SpoolProbe(SpoolProbeKind Kind, string? Detail = null);

/// <summary>Read access to one OS print queue. Implementations must match on queue name, OS job id and document name.</summary>
public interface ISpoolerQueue
{
    SpoolProbe Probe(string queue, string spoolerJobRef, Guid jobId);
    /// <summary>Removes a job kept in the queue only so its completion could be read. Called after completion is recorded.</summary>
    void Release(string queue, string spoolerJobRef, Guid jobId);
}

/// <summary>
/// Moves jobs out of SubmittedToSpooler, so none stays "in the Windows queue" forever:
/// spooler reports printed/complete → ConfirmedCompleted (spooler evidence); job or queue gone without that → Unknown, never retried;
/// otherwise unchanged. Every transition is compare-and-set on (state, spooler ref), so a concurrent operator cancel
/// or a second observer can never move a job twice or throw on the worker thread.
/// A cancel request is recorded here only as a request: it is not confirmation of anything.
/// </summary>
public sealed class SpoolerWatch
{
    public const string GoneCode = "SPOOLER_JOB_GONE", CancelledCode = "CANCEL_REQUESTED_OUTCOME_UNKNOWN";

    private readonly ConcurrentDictionary<Guid, string> _status = new();
    private readonly ConcurrentDictionary<Guid, byte> _cancelRequested = new();

    public void RequestedCancel(Guid jobId) => _cancelRequested[jobId] = 1;
    public bool CancelRequested(Guid jobId) => _cancelRequested.ContainsKey(jobId);
    public string? Status(Guid jobId) => _status.TryGetValue(jobId, out var s) ? s : null;

    /// <summary>One pass over every SubmittedToSpooler job. Returns the number of jobs resolved. Journal failures propagate.</summary>
    public int Reconcile(JobLedger ledger, ISpoolerQueue queue, string queueName, Action<string> log)
    {
        var resolved = 0;
        foreach (var job in ledger.Jobs())
        {
            var id = job.Key.JobId;
            if (job.State != JobState.SubmittedToSpooler || job.SpoolerJobRef is not { } spoolRef) { Forget(id); continue; }
            SpoolProbe probe;
            try { probe = queue.Probe(queueName, spoolRef, id); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or JournalWriteException)) { _status[id] = "unavailable"; continue; }
            switch (probe.Kind)
            {
                case SpoolProbeKind.Completed:
                    if (ledger.ResolveSubmitted(id, spoolRef, JobState.ConfirmedCompleted, new Evidence(Evidence.SpoolerReportedComplete, probe.Detail)))
                    {
                        resolved++;
                        log($"job {id}: spooler reports complete ({probe.Detail})");
                        try { queue.Release(queueName, spoolRef, id); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
                    }
                    Forget(id);
                    break;
                case SpoolProbeKind.Gone:
                    var code = CancelRequested(id) ? CancelledCode : GoneCode;
                    if (ledger.ResolveSubmitted(id, spoolRef, JobState.Unknown, null, code))
                    {
                        resolved++;
                        log($"job {id}: no longer in the queue without a completion report; outcome unknown ({code}); not retried");
                    }
                    Forget(id);
                    break;
                default:
                    _status[id] = probe.Kind == SpoolProbeKind.Unavailable ? "unavailable" : probe.Detail ?? "queued";
                    break;
            }
        }
        return resolved;
    }

    private void Forget(Guid id) { _status.TryRemove(id, out _); _cancelRequested.TryRemove(id, out _); }
}
