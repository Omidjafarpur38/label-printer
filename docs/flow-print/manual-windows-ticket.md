# Manual Windows ticket — Flow Print (assignee: Omid Jafarpour / امید جعفرپور)

Purpose: the only evidence that the rename migration, the physical print count, the lost-acknowledgement case, reprint, rollback and uninstall
work on real Windows with a real printer. Use a **test tenant** and synthetic jobs only. Never use a production ERP or customer jobs.
Do not turn off Defender or SmartScreen. Do not paste credentials, pairing codes or tokens into this ticket.

## 0. Environment (fill in)
| Field | Value |
|---|---|
| Windows edition / build (Settings → System → About) | |
| VM or physical PC; snapshot taken before step 1 (yes/no, name) | |
| Standard user account used (not Administrator) | |
| Printer model, connection (USB/LAN), driver name + version, language (TSPL/ZPL), DPI, media | |
| Windows print queue name | |
| Test ERP URL host (not shown to users) / test tenant name | |
| Old installer: file, version, size, SHA-256 (`v0.2.5-exp.1`, last pre-rename release) | |
| New installer: file, version, size, SHA-256 (from the Flow Print release) | |
| SHA-256 of both re-computed locally with `Get-FileHash` and equal to the published values | |
| New installer's detached signature verified outside the program (`docs/flow-print/release.md` § Independent verification), key fingerprint compared with the published one | |

Each step: **expected / actual / evidence (screenshot or log file name) / labels counted where relevant / pass-fail**.

| # | Step | Expected | Actual | Physical label count | Evidence | P/F |
|---|---|---|---|---|---|---|
| 1 | Take a VM snapshot / restore point. Install the **old** installer (accept defaults) | installs per-user without admin prompt; Start menu shows "Label Printer Agent (experimental)" | | – | | |
| 2 | Pair the **old** version to the test tenant (pairing code created in the test ERP); select the printer; run one test print | paired; job reaches `submitted_to_spooler`; **count labels** | | expect 1 | | |
| 3 | Record: `LabelPrinterAgent.exe status` (agent id, key id, journal counts); note the file list/sizes of `%LOCALAPPDATA%\LabelPrinterAgent` | baseline captured | | – | | |
| 4 | Install the **new** Flow Print installer over it (no uninstall) | one Add/Remove entry named "Flow Print"; Start menu shows only "Flow Print (experimental)"; old folder and desktop icon gone; app asks for **no** pairing | | – | | |
| 5 | `status` again | same agent id and key id; journal job count not lower; autostart choice unchanged | | – | | |
| 6 | Print one known job (ERP test print, 1 copy) | exactly one label; state `submitted_to_spooler` then confirmed per spooler | | expect 1 | | |
| 7 | Create another job; the moment it shows `submitted_to_spooler`, **disconnect the network** (unplug/airplane); wait 2 minutes; reconnect | agent keeps running; after reconnect the ERP receives the event; **no second label** | | count total for this job: expect 1 | | |
| 8 | Printer offline test: switch the printer off, create a job, switch it on after 1 minute | job is **not** auto-reprinted if it became Unknown; control window shows the printer problem separately from ERP and agent status | | record count | | |
| 9 | Crash test: create a job; in Task Manager end `LabelPrinterAgentBg.exe` while it is `submitting` (try 3 times); restart the app | a job interrupted at that point shows Unknown ("needs review"); **never** printed again automatically | | record count per attempt | | |
| 10 | One **authorised** reprint in the ERP of the step-6 job (admin, confirm, reason "manual test"); double-click the button quickly | one new linked job, exactly one extra label | | expect +1 total | | |
| 11 | Try the reprint as a non-admin ERP user (if available) | refused by the ERP | | expect +0 | | |
| 12 | Rollback: install the **old** installer over the new one (it will refuse or downgrade; record what happens). Then reinstall the new one | no duplicate labels; journal intact; **no re-pairing**; record any "newer version" prompt | | expect +0 | | |
| 13 | Control window → update card: "check now" — only possible if the Flow Print **beta public key is anchored** in this build (`TrustedKeys.FlowBetaSpkiBase64`; empty = card says updates are not enabled) and a beta manifest, its `.sig` and the installer `.sig` are served from `/downloads/` on the test host | offers only a strictly newer release signed by that key; nothing downloads before you confirm; an installer with a wrong `.sig` is refused and deleted | | – | | |
| 14 | Silent uninstall (`unins000.exe /VERYSILENT`) | program, autostart, shortcuts gone; data folder **kept**, file hashes unchanged | | – | | |
| 15 | Leave one job unresolved (Unknown), then interactive uninstall and choose "delete data" | extra warning about unresolved jobs appears before deletion | | – | | |
| 16 | Defender/SmartScreen: for each installer note whether SmartScreen appeared, its wording, whether Defender flagged anything; run a manual Defender scan | "Unknown publisher" is expected (unsigned); no detection | | – | | |

## Update rollback (needs artifacts that do not exist yet; see `docs/flow-print/update-rollback.md`)
Updates are disabled in every current build (no beta key anchored), so these steps need (a) a TEST build that anchors a **throw-away** key and can be pointed at a
test host, and (b) a deliberately broken build of the next version (for example the same publish with `LabelPrinter.Agent.Core.dll` removed before ISCC runs).
Never use the production key and never publish either build. Alternatively the guard alone can be rehearsed with a hand-made transaction
(`tools/update-rollback/make-transaction.py`), which still exercises the real processes, locks and installer-less file replacement.

| # | Step | Expected | Actual | Physical label count | Evidence | P/F |
|---|---|---|---|---|---|---|
| U1 | Create one job and leave it **unresolved** (Unknown) and one waiting; note `LabelPrinterAgent.exe status` and the file hashes of `%LOCALAPPDATA%\LabelPrinterAgent\journal.lpj` | baseline | | – | | |
| U2 | Switch the printer **off**, install a good next version through the update button | update completes; the update folder ends `Healthy` (`update-status`); the offline printer did **not** cause a rollback | | 0 | | |
| U3 | Update to the deliberately broken version | the guard restores the previous version within ~6 minutes; `update-status` shows RolledBack and the reason; the window explains it; the broken version is not offered again | | – | | |
| U4 | After U3 compare `journal.lpj` hashes and `status` with U1 | job states unchanged; the unresolved job is **not** reprinted; the waiting job prints once when the printer is on | | expect 1 for the waiting job | | |
| U5 | During U3 kill the PC (power) after the installer finished | at next logon the RunOnce guard resumes and finishes the rollback or confirms health; no "file not found" prompt | | – | | |
| U6 | After U3: Start-menu shortcut, autostart choice, Add/Remove Programs version string | unchanged / old version (record what Windows shows) | | – | | |

## Final count table (labels physically counted)
| Job | Expected | Counted |
|---|---|---|
| Step 2 test print | 1 | |
| Step 6 | 1 | |
| Step 7 | 1 | |
| Step 10 original + reprint | 2 | |
| Step 12 (rollback) extra | 0 | |

Attach: `agent.log` (it holds no credentials; remove anything you do not want to share), installer logs, screenshots. Mark the ticket failed
if any count differs from expected, and write the discrepancy down before changing anything; follow `docs/flow-print/print-outcomes.md`.
