# Windows update/rollback rehearsal (real installer, disposable key, synthetic jobs)

**STATUS: NOT RUN ON WINDOWS.** No Windows VM was available when this was written, so the Windows part (`kit` and `run`) is unexecuted code. Everything that can
run elsewhere was run (see "What was run"). Production updates stay disabled: the production binaries still anchor no key.

## Safety design
- **Test builds only.** `kit` publishes three builds with the extra symbol `LP_UPDATE_TEST` (through the empty-by-default MSBuild property `LpExtraDefines`).
  CI and the release workflow never set it; a unit test fails if any project or workflow does, and the normal build has no such code (checked: the string
  `LPAGENT_TEST_UPDATE_ORIGIN` is absent from a normal Release build and present in the test build).
- A test build honours the hook only if its version contains `-uptest`, the origin is plain-http **loopback**, and **exactly one** Ed25519 public key is given
  (environment variables `LPAGENT_TEST_UPDATE_ORIGIN`, `LPAGENT_TEST_UPDATE_ANCHOR_B64`). Otherwise it behaves like production (updater off).
- The signing key is generated per kit (`DISPOSABLE-TEST-KEY.seed`), is never the production key and is never printed. **Delete the kit after the run.**
- `run` refuses unless you pass `--yes-i-am-on-a-disposable-vm`, and refuses if the install or data folder already exists. Use a VM snapshot; revert it afterwards.
- No ERP is contacted: a fake ERP on loopback (hostile on purpose: it answers "resume" for every job, and withholds acceptance until released).
  No physical printer: the queue's port is a file; physical label count is therefore **not** part of this test.

## Prerequisites (on the VM)
Windows 10/11 x64, .NET 10 SDK, Inno Setup 6, this repository checkout (clean), a user account without administrator rights, and about 2 GB free.

## Commands
```bash
dotnet run tools/windows/update-test/update-rollback-test.cs -- selftest
```
```bash
dotnet run tools/windows/update-test/update-rollback-test.cs -- kit --out C:\lp-kit
```
```bash
dotnet run tools/windows/update-test/update-rollback-test.cs -- run --kit C:\lp-kit --yes-i-am-on-a-disposable-vm
```
`run` writes `C:\lp-kit\report.md` (step, expected, actual, PASS/FAIL). A broken-update step takes up to ~7 minutes (the guard's 5-minute deadline).

## What the run does and expects
| # | Step | Expected |
|---|---|---|
| 1 | silent install of the old test build with the **real installer** (`/VERYSILENT /TASKS=""`) | exit 0; version `99.1.0-uptest.1` |
| 2 | `pair` against the fake ERP (real DPAPI store), `select-printer`, then **remove the queue** (printer offline) | both commands succeed |
| 3 | seed three synthetic jobs in the real journal: one accepted (never submitted), one submitted, one unknown | journal decodes; states as seeded |
| 4 | start the old agent | worker state `PrinterMissing` |
| 5 | **healthy update** to `99.2.0-uptest.1` through the control window (check, then confirm) with the printer still offline | manifest accepted; transaction `Healthy` (no rollback); new version installed; journal **byte-identical**; nothing printed |
| 6 | queue back, restart: worker `Running`, journal open, acceptance withheld | 3 jobs; unknown job still unknown; nothing printed |
| 7 | **broken update** to `99.3.0-uptest.1` (a correctly signed release whose `LabelPrinter.Agent.Core.dll` is missing, so it cannot start) | transaction `RolledBack`; every binary equals the pre-update hash, none extra; version `99.2.0-uptest.1`; the bad version listed in `blocked-versions.json`; previous version running; journal intact (3 jobs, none regressed, unknown still unknown); nothing printed |
| 8 | release acceptance at the fake ERP | the pending job prints **exactly once** (marker count 1), the other two never (0, 0), checked for 45 s |
| 9 | final journal | pending job submitted/completed, unknown job still unknown |
"Lost or duplicate jobs" is judged from the journal (all three present, none regressed) and from the printer's port file (marker `LPTEST-JOB-n` counted per job).

## What was run (without Windows) and what was not
| Level | What | Result |
|---|---|---|
| any OS | `selftest`: disposable-key signing verified by the program's own verifier (wrong key refused); fake ERP exercised with the real `HttpErpClient`; synthetic journal seeded, replayed and reopened (submitted/unknown refused, pending submitted once); update host incl. path tricks | passed |
| Linux, real agent processes built with the test define | `linux-smoke --agent-dir <test build>`: real `pair` and `select-printer`, seeded journal, hostile "resume", withheld acceptance, control-window client, update shown **Available** through the test hook and the Ed25519 chain, install without confirmation refused, after release the pending job printed once and the others never | passed (8/8) |
| Unit tests | the test hook is absent from ordinary builds; default build still has updates disabled | passed |
| Windows: `kit`, `run` (real installer, DPAPI, spooler, queue add/remove, stop event, file locks, RunOnce) | — | **UNRUN** |
| Physical printer | — | **not part of this test** |

## Known risks of the unrun Windows code (expect to fix these on first run)
- PowerShell one-liners are passed through `powershell.exe -Command` with quote escaping; the queue/port commands mirror `tools/windows/New-TestPrintQueue.ps1`
  but were not executed. A failure there stops the run at the step that needed the queue.
- `pair --code-file` and `select-printer` are driven exactly as `docs/setup-guide.md` describes; the Windows `Queues()` check requires the queue to exist at selection time (the run creates it first).
- The guard reads the installed version from `LabelPrinterAgent.dll` (the apphost's version resource is not relied on).
- Inno's `/TASKS=""` is expected to disable autostart and the desktop icon; verify in the log.
- The 5-minute deadline plus one 60 s start attempt is the production guard configuration; the run waits up to 10 minutes.
- Antivirus or Defender may scan the new files and delay a replace (the guard retries 20 times, 1 s apart).
