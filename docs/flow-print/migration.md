# Flow Print rename: what changed, what stayed, how each choice is tested

Display name: **Flow Print** (English), **فلو پرینت** (Persian). Owner: Omid Jafarpour (امید جعفرپور), proprietary (`LICENSE`, a draft
the owner must confirm). The repository keeps its name `label-printer`.

## Current implementation (inspected 2026-11-29, branch `claude/magical-archimedes-kapb2x` = `main` @ `4a9c651`, clean worktree)

| Item | Fact |
|---|---|
| Framework | .NET 10, self-contained win-x64; 3 programs: `LabelPrinterAgent.exe` (console), `LabelPrinterAgentBg.exe` (windowless + local control panel in an Edge app window), Core library |
| Installer | Inno Setup, per-user (`PrivilegesRequired=lowest`), `installer/LabelPrinterAgent.iss`, upgrade identity = `AppId` GUID |
| Service / task | **None.** There is no Windows Service and no scheduled task. Autostart is the user's `HKCU\...\Run` value, switchable in the control window |
| Tray | **None.** There is no tray icon, so there was nothing to rename there |
| Data | `%LOCALAPPDATA%\LabelPrinterAgent` (journal, settings, DPAPI credential blob, payloads, log, update staging) |
| Credential store | DPAPI (current user) with fixed entropy string, file under the data directory |
| Printers | Windows print queues, RAW datatype, languages TSPL and ZPL (bitmap output only); ESC/POS is out of contract v0.1 |

## Old name → new name

| Identifier | Old | New | Decision | Why | Tested by |
|---|---|---|---|---|---|
| Add/Remove Programs name | Label Printer Agent (experimental) | Flow Print (experimental) | **changes** | display only (`AppName`, `UninstallDisplayName`) | `IdentityStabilityTests.DisplayNamesAreTheNewProductName` |
| Start-menu folder / icon / desktop icon | `Label Printer Agent (experimental)` | `Flow Print (experimental)` | **changes**, old ones removed by `[InstallDelete]` | otherwise an upgrade leaves two icon sets | CI `Test-Installer.ps1` with *simulated* leftovers; real pre-rename installer: manual ticket |
| Control window title, header, web manifest | عامل چاپ لیبل — فلو پوشاک | فلو پرینت / Flow Print | **changes** | display | `UiTests`, `NoPreRenameDisplayNameRemainsInShippedUserText` |
| File version info Product / Copyright / Publisher | Label Printer Agent / © Flow Poshak | Flow Print / © Omid Jafarpour | **changes** | metadata. `Company` stays `Flow Poshak` (the ERP brand): the legal entity is the owner's call | build output |
| Installer `AppId` GUID | `6C0B3A6E-…2D9A51` | same | **stable** | a new GUID = a parallel installation | `InstallerUpgradeIdentityAndLocationsAreUnchanged` |
| Install folder | `%LOCALAPPDATA%\Programs\LabelPrinterAgent` | same | **stable** | upgrade must overwrite, not duplicate | same |
| Data folder | `%LOCALAPPDATA%\LabelPrinterAgent` | same | **stable** | holds journal + credential; a move risks losing the print history | same + `RuntimeIdentifiersAreUnchanged` |
| DPAPI entropy | `LabelPrinterAgent/credential/v1` | same | **stable** | changing it makes the stored credential unreadable → forced re-pairing | `RuntimeIdentifiersAreUnchanged` |
| Autostart value | `HKCU\…\Run\LabelPrinterAgent` | same | **stable** | renaming creates a second autostart entry | `InstallerUpgradeIdentityAndLocationsAreUnchanged`, CI install test |
| Mutex / stop-event names | `Local\LabelPrinterAgent.*` | same | **stable** | a renamed mutex lets old and new agent run in parallel during an upgrade | `RuntimeIdentifiersAreUnchanged` |
| Executable names | `LabelPrinterAgent[Bg].exe` | same | **stable** | autostart value, shortcuts, `stop` call and CLI docs point at them | CI install test |
| Installer file name | `LabelPrinterAgent-<v>-win-x64-unsigned-setup.exe` | same | **stable** | validated by the signed update manifest **and** by the ERP publish workflow regexp | `RuntimeIdentifiersAreUnchanged`, `ManifestCarries…` |
| Namespaces, assembly names, repo | `LabelPrinter.*`, `label-printer` | same | **stable** | owner decision; no runtime effect | build |
| ERP protocol (`/label-agent/v1`, `lpa1_` credential, contract `0.1`, `X-LP`) | — | same | **stable** | server contract | `WireFormatTests`, `HttpTransportTests` |
| Update manifest `product` | (field did not exist) | `flow-print` | **new**, stable id | not a display name | `ManifestCarriesProductArchitectureAndTagInsideTheSignedBytes` |

Upgrade effects, by construction: same `AppId` → same install; same data folder + entropy → queue, print history and credential
are read as before, **no re-pairing**; `Run` value is written only on a fresh install (existing choice kept).

## What has NOT been shown
- No pre-rename installer is available in this session (the earlier releases live on the repository's Releases page and were not
  downloaded; they are unsigned and unverifiable from here). **Migration of a real old installation has not been demonstrated.**
  The manual ticket (`manual-windows-ticket.md`) installs the last pre-rename release (`v0.2.5-exp.1`), pairs it, upgrades, and checks
  that nothing re-pairs. Until the owner records that result, "no re-pairing" is a design argument backed by source-level tests only.
- Sources outside this repository still carry the old name and are an ERP change request (`erp-contract.md`, CR-8): the ERP's
  `downloads/label-agent-experimental.template.json` ("Open Label Printer Agent now", Start-menu path) and its workflow titles.

## Licence and visibility report
- Ownership/licence: `LICENSE` is a draft all-rights-reserved notice for the declared owner. **No MIT text ever existed** in this
  repository's history (no LICENSE file in any commit; no "MIT License" string in any diff), so there is no historical MIT grant to
  reconcile; `docs/security-and-signing.md` already noted "no LICENSE file".
- **Conflict:** the repository is **public** (checked via the GitHub API, `private:false`, `license:null`). A proprietary product in a
  public repository means the source and every release asset are world-readable. Visibility was **not** changed. Consequences:
  release URLs are customer-accessible (good for the website handoff) and there is no private-source/token problem to solve;
  conversely, signing keys and the unreleased code must never be assumed hidden.
- Third-party rights preserved: `THIRD-PARTY-NOTICES.txt` and the OFL text are untouched.
- `Company: Flow Poshak` vs. declared owner Omid Jafarpour: unresolved; left as the owner's decision.
