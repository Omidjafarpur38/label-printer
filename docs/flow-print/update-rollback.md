# Post-update health check and automatic rollback

Status (2026-12-01): implemented and tested **locally** (Linux, test artifacts, throw-away keys). **Not verified on Windows.** Updates stay disabled:
`TrustedKeys.FlowBetaSpkiBase64` is empty, so the program never offers or installs anything. Nothing here was committed, pushed or published.

## What it guarantees (and what it does not)
- An update started from the program's own "install" button is **refused** unless a verified backup of the running version exists, free disk space
  covers it, a transaction records the attempt and the **guard** (a copy of the OLD program) is already running. No backup, no update.
- If the new version does not become healthy, the guard stops it, restores the old program files byte for byte, starts the old version again and
  never offers the bad version again.
- **The data directory is never rolled back.** The print journal (`journal.lpj`), payloads, settings and credential stay exactly as the programs left
  them, including anything the failed version wrote. A rollback never restores an older ledger, so it cannot cause a reprint.
- An **offline printer, a missing printer, an unreachable ERP, a refused credential or an unpaired program never trigger a rollback** (the old version
  would see the same thing).
- Not covered: installs started by double-clicking an installer (no transaction, no guard); a reboot in the middle is handled by a RunOnce
  command (Windows-only, untested); Add/Remove Programs may keep showing the new version number after a rollback (untested, probably).

## The sequence
1. `UpdateService.Install` (after the signed manifest, size, SHA-256 and detached signature all verified) calls `UpdateRecovery.Prepare`:
   free-space check → `ProgramBackup.Create` of the program folder into `<data>\update\backup-<version>\` (every file hashed; appears only when complete) →
   verify it → write `update\transaction.json` (state `Staged`) → start `update-guard` **from the backup copy** → register a one-shot RunOnce resume command.
   Any failure → refuse, transaction `Abandoned`, backup deleted, installer deleted. Only then is the installer started.
2. The installer stops the old agent (`stop --wait 45`), replaces the files and opens the new program (existing behaviour).
3. The new program's `HealthReporter` (only while a transaction for *its own version* is open) moves `Staged → Installed` and writes
   `update\health.json` every 5 s. After **6 consecutive ticks without a binary fault** it moves the transaction to `Healthy` and deletes the backup.
4. The guard polls every 3 s: installer finished? new files in place? report fresh? A binary fault, a crash (report stale and no process), no report
   by the deadline (5 min after install), or "alive but never healthy" ⇒ rollback.
5. Rollback: stop the agent (graceful, last resort end-process) → probe the journal → `ProgramBackup.Restore` (backup verified first; files copied
   next to their targets and moved into place; files only the new version added are removed; the folder must then equal the backup) → start the old
   version → record the outcome and block the bad version.

## Health: binary versus environment
| Reported | Counts against the update? |
|---|---|
| journal unreadable / in a newer format, settings unreadable, credential store unreadable, control window failed to start, worker crashed with an unexpected exception | **Yes** (binary health: the new files cannot run or read their own data) |
| printer missing / not selected / offline, ERP unreachable, credential refused (401), not paired, journal held by another instance, ERP contract unsupported, disk-full storage failure, journal that belongs to another ERP | **No** (environment; the previous version would see the same) |
`HealthReporter.Classify` lists every `WorkerState`; a unit test enumerates them so a new state cannot be added unclassified.
`ContractUnsupported` (HTTP 426) is deliberately informational: it needs attention but is not evidence of bad files. Revisit if the contract list
changes in a release.

## When a rollback is refused (`RollbackBlocked`, nothing is hidden)
| Reason | Why | State left behind |
|---|---|---|
| `JOURNAL_NEWER_THAN_PREVIOUS_VERSION` | the new version wrote a journal format the old one cannot read; the old program refuses such a journal and would not start with an empty ledger | new version kept and restarted; backup kept |
| `JOURNAL_UNREADABLE_BY_BOTH_VERSIONS` | the journal is damaged; a rollback cannot repair it (`docs/recovery.md`) | new version kept and restarted; backup kept |
| `JOURNAL_LOCKED` / `AGENT_WOULD_NOT_STOP` | something still holds the journal / the process would not exit | nothing replaced; agent restarted |
| `RESTORE_FAILED: …` | a file could not be replaced (e.g. locked) after retries | folder possibly mixed; **nothing is started**; backup kept for manual recovery |
The control window shows the outcome for a week ("rolled back" or "needs support"); data are untouched in every case.
**Rule for any future release:** a version that changes `JournalEntry.FormatVersion` must also read the previous format, and must be shipped knowing a
rollback past it is blocked by the rule above.

## Where things are, and commands
`<data>\update\`: `transaction.json`, `health.json`, `backup-<version>\`, `last-outcome.json`, `blocked-versions.json`; guard log `update-guard.log`.
```bash
LabelPrinterAgent.exe update-status
```
`update-guard` exit codes: 0 healthy or nothing to do, 20 rolled back, 21 rollback blocked (needs a person), 22 still being watched.

## Evidence, kept separate
| Level | What ran | Result |
|---|---|---|
| Local unit/integration (real files, real journal, real backup/restore, scripted machine) | `ProgramBackupTests`, `UpdateTransactionTests`, `HealthEvaluationTests`, `RollbackGuardTests` (19), `UpdateHealthReporterTests` (10), 5 new `UpdateFlowTests`, `ProcessGuardHostTests` | passed (full suite 245 tests: 229 passed, 0 failed, 16 skipped with fixtures, interop and memory inputs enabled; 226 passed, 19 skipped in a plain run) |
| Local, real reporter + real guard, scripted installer | missing printer ⇒ stays; unreadable settings ⇒ rolled back | passed |
| Local, **real processes** on Linux (`tools/update-rollback/scenario.sh`) | healthy update; unreadable settings; missing file (never starts) | passed: healthy ⇒ `Healthy` in ~36 s, backup removed, new version stays; unreadable settings ⇒ unhealthy at the first report, rolled back (files byte-identical to v1, `unins*` untouched, version blocked, old version running again); missing file (new version crashes at start) ⇒ rolled back at the 5-minute deadline (`NO_HEALTH_REPORT`) after one start attempt by the guard |
| Windows (installer, stop event, locks, RunOnce, DPAPI, Defender), physical printer | — | **not run** |

### What the real-process rehearsal found
It exposed one real bug that the scripted tests had hidden: the guard is started just *before* the installer, so its first look finds "no installer running"
and it concluded "installer finished, nothing changed" and exited. Fixed: the guard now concludes the installer is done only after seeing it run, or seeing the
new files, or after a 60 s grace period (two unit tests pin this). On Linux there is no named stop event, so the stop used the last-resort end-process path
(it waited the full 45 s first); on Windows the graceful path is expected but unproven.

### Print jobs through a failed update (unit-level, real journal files)
A journal holding one never-submitted job, one job handed to the spooler and one of unknown outcome stays **byte-identical** across a failed update and its
rollback; the same states and owed acknowledgements are read back; after the rollback the never-submitted job reaches the spooler exactly once and
the other two are refused ("not submittable"), so the fake spooler sees **one** submission in total. Records the failed version wrote before it was
rolled back are kept (the newer journal is not replaced by an older copy).

## Needs a real Windows device (not proven here)
1. The real installer replacing files of a running installation, and `stop --wait 45` from inside `PrepareToInstall` leaving the guard alone.
2. The named stop event (graceful stop) and the last-resort end-process path (`LabelPrinterAgentBg` / `LabelPrinterAgent` by name) on real Windows.
3. Replacing files that Windows has locked (antivirus scanning a new exe, a stopping process): the 20×1 s retry and the `RESTORE_FAILED` path.
4. The guard started detached from the backup folder and surviving the installer and the old program's exit; `FileVersionInfo` of the real exe.
5. The RunOnce resume after a reboot in the middle of an update, and its cleanup (no "file not found" prompt at logon).
6. Autostart value and Start-menu shortcuts after a rollback; Add/Remove Programs version string after a rollback.
7. Defender/SmartScreen reaction to a guard process started from `%LOCALAPPDATA%`.
8. A real printer: an offline printer during and after an update (also covered in the manual ticket).
9. A real update end to end: the disposable-key test build and the Windows rehearsal now exist as code but are **unrun**
   (`docs/flow-print/update-rollback-windows-test.md`, `tools/windows/update-test/update-rollback-test.cs`).
