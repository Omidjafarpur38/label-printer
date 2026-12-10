# Duplicate-label prevention and ambiguous print outcomes

## Ledger (already implemented; this session re-verified it, see `release.md` evidence)
Durable, checksummed, append-only journal (`journal.lpj`, one writer, fsync) + payload store, scoped `(agentId, jobId)`; the ERP binds an agent to one
tenant. Per job: envelope content hash, delivery attempt, state, last sequence, owed accept/events, last error, spooler job id (when Windows gives one).

| Ledger state | Meaning (and what it does **not** mean) | ERP wire state |
|---|---|---|
| Accepted | durably recorded, provably never handed to the spooler; the only state that may be submitted or resumed | `accepted_by_agent` |
| Submitting | intent recorded **before** the spooler call; the call may or may not have happened | `submitting` |
| SubmittedToSpooler | Windows accepted the bytes. **Not** proof a label came out | `submitted_to_spooler` |
| Unknown ("needs review") | the physical outcome cannot be established. **Never printed again automatically** | `unknown` |
| ConfirmedCompleted | only with evidence `spooler_reported_complete` / `device_reported_complete` | `confirmed_completed` |
| Failed | only when it is known nothing was written (spooler refused) | `failed` |
| Cancelled | only before any submission intent existed | `cancelled` |

"Claimed / queued" are ERP-side (`queued`, `delivered`); the agent's first durable state is Accepted. "Acknowledgment pending" is not a job state: it is
the outbox (`PendingAccepts`, `PendingEvents`) and is independent of the print state.

## Rules, each with its test
| Situation | Behaviour | Test |
|---|---|---|
| Submitted, ERP acknowledgement lost | resend the **event** (stable `eventId`), never the print | `LostEventAcknowledgementIsResentAndDeduplicatedByRealErp` (real test ERP), `EventDeliveryTests` |
| Duplicate delivery of one job / concurrent claims | one acceptance, one submission | `ConcurrentDuplicatesProduceOneAcceptanceAndOneSubmission`, `LeaseExpiryAndRedeliveryDoNotAuthorizeANewAttempt` |
| Crash after intent, before/after spooler returns | restart ⇒ **Unknown**, not resubmitted | `CrashAfterSubmissionIntentBecomesUnknown`, `CrashDuringSubmissionEndsAsUnknownOnBothSidesAndIsNeverResubmitted` |
| Crash before intent | restart ⇒ Accepted ⇒ may continue | `AcceptedNeverSubmittedJobResumesAfterRestart` |
| ERP says `resume` for an Unknown job | refused by the core | `ErpSaysResumeForAnUnknownJobAndTheAgentDoesNotResubmit` |
| Printer offline / queue unreadable after submit | stays SubmittedToSpooler with the reason shown; no evidence either way, nothing resent | `PendingOfflineAndUnavailableQueuesChangeNothing`, `DisconnectedPrinterKeepsTheJobInTheQueueAndShowsWhy` |
| Job (or queue) gone without a printed/complete report, or its Windows id now names another document | Unknown (`SPOOLER_JOB_GONE`), not retried | `JobThatDisappearsWithoutEvidenceBecomesUnknownAndIsNeverRetried` |
| Spooler reports printed/complete | ConfirmedCompleted, evidence `spooler_reported_complete`; the retained queue entry is then released | `SpoolerCompletionConfirmsWithSpoolerEvidenceAndReleasesTheRetainedJob` |
| SubmittedToSpooler job from before a restart | watched from the journal, not from process memory (was: stuck "in the Windows queue" forever) | `StaleJobFromBeforeARestartIsStillResolved` |
| Completion and cancel/deletion race | compare-and-set on (state, spooler ref): exactly one wins, the worker never throws | `ResolutionIsCompareAndSetAndNeverThrowsOnARace`, `CancelRequestIsNotConfirmationAndCompletionThatWinsTheRaceIsRecorded` |
| Journal restored from backup / ERP ahead of journal | quarantine: nothing submitted until the operator clears it | `ErpAheadOfJournalQuarantinesAndStopsAllSubmissions`, `ClearingQuarantineFailsDoubtfulJobsInsteadOfSubmittingThem` |
| Reprint | new job, `reprintOf`, server-authorised (admin + confirm + reason + unique key); double click = same key = one job | `ReprintIsAnExplicitIdempotentLinkedNewJob…` (real test ERP), `ExplicitReprintIsANewJobThatReferencesTheOriginal` |
| Cancel | before submission intent → Cancelled; while submitting → refused; in the Windows queue (operator confirms) → the job is re-read by queue + Windows id + document name and only it is asked to be deleted. The request is **not** confirmation: the job stays SubmittedToSpooler until the spooler shows it complete (ConfirmedCompleted) or gone (Unknown, `CANCEL_REQUESTED_OUTCOME_UNKNOWN`). Already complete → refused, completion recorded | `CancelAfterSubmissionIsTooLate`, `CancelInTheQueueIsOnlyARequestUntilWindowsShowsTheOutcome`, `CancelAfterWindowsFinishedIsRefusedAndRecordsTheCompletion` |
| Binary rollback | an older program meets a newer journal format → refuses, stops, **does not start with an empty ledger** | `UnsupportedFormatVersionIsRefused` + procedure below |

## Operator procedure for an ambiguous job (Unknown, or SubmittedToSpooler that never completes)
1. Do **not** reprint yet. Do not unpair, delete the data folder, or restore an old journal.
2. Look at the physical printer and the output tray for that job's label (job id and time are in the control window's report). Check the
   Windows queue (Settings → Printers → queue → open queue) for a stuck or errored document named `LabelPrinterAgent <job id>`.
3. Decide with evidence:
   - **A label for that job exists and is good** → in the ERP use *resolve → printed (verified by operator)*. No reprint.
   - **No label exists and the queue shows no such document** → in the ERP use *resolve → not printed (verified by operator)*, then, if a label is
     still needed, an **authorised reprint** (admin, confirmation, reason). The reprint is a new job linked to the original.
   - **Cannot tell** (roll empty/jammed, printer was power-cycled) → leave it Unknown; count labels over a shift if the business needs it; escalate to
     an admin. A wrong "not printed" decision is what creates a physical duplicate.
4. Record in the ticket: job id, what was seen, who decided, label count.

**How completion is observed (Windows).** Right after `StartDocPrinter`, before any byte, the agent asks the spooler to retain the job
(`JOB_CONTROL_RETAIN`), so a fast job cannot finish and vanish between two polls. Each worker cycle re-reads every SubmittedToSpooler job of the
journal (`SpoolerWatch`), matched by queue name + Windows job id + document name `LabelPrinterAgent <job id>` (Windows reuses ids). If the
retain is refused (logged), completion may be missed and such a job ends Unknown, never "printed". Not verified on a physical printer.

Spooler acceptance, a queue entry that disappears, or `JOB_STATUS_PRINTED` are *spooler-level* evidence; the ERP shows them as
`physicalConfirmation: spooler`, never as proof that paper came out. Printer-level confirmation (`device_reported_complete`) exists only where a printer
reports status, and is not implemented here (no physical printer tested).

## Update/rollback and the ledger
Before an update the installer runs `LabelPrinterAgent.exe stop --wait 45`: the agent stops claiming, finishes the current submit call and the
journal write, then exits. The installer never touches `%LOCALAPPDATA%\LabelPrinterAgent`, so the ledger is not replaced or rolled back with the binary.
The journal format version is 1 today. **Rule for any future change:** a release that bumps `JournalEntry.FormatVersion` must (a) still read version 1,
(b) ship in the signed manifest as `revokedVersions`-safe, and (c) never be followed by an automatic rollback to a binary that cannot read it. Such a
binary refuses to start rather than start empty; recovery is "reinstall the newer version", not "delete the journal". Today there is no format change,
so a binary rollback between releases of this repository reads the same journal; a forward-compatible-schema test for a bumped version cannot exist
until a second version exists (not claimed).
