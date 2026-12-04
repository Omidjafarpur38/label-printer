# Release manager and developer guide (Flow Print)

Contract: the owner's **flow-release/1** (bundle `flow-release-contract-handoff-v1.tar.gz`, SHA-256 `474a117c2d6a82b2b43dc159519881213985a51b1d15cb45beaeef99c0705890`,
verified against the owner's value and its own `INVENTORY.sha256`). Print API bundle: `flow-print-private-api-handoff-v1.tar.gz`, SHA-256
`9b5f88c3982eed14b945c37d507af2451bed4a8c4366007605255a7b2418a7e6`. Bundle files are **not copied into this repository** (see "Public repository" below).

## Evidence (kept separate; nothing here is physical-printer evidence)
| Level | What ran (2026-11-29) | Result |
|---|---|---|
| Local, Linux | `dotnet build` 0 warnings/errors; full test run | 199 tests: 182 passed, 0 failed, 17 skipped with fixtures + interop enabled (180 passed / 19 skipped in a plain run); env-gated skips listed below |
| Contract fixtures (bundle fixtures via `LP_RELEASE_FIXTURES`, outside the repo) | in-program verifier vs `cases.json` | 9/9 manifest cases give exactly the expected code; detached signature valid/invalid as expected; the bundle's own `reference/verify-fixtures.mjs` also 11/11 PASS |
| Node release tool ↔ in-program verifier | throw-away key, `flow-release.mjs build` then C# verify (`LP_RELEASE_INTEROP`) | passed; wrong channel, downgrade and tampered installer refused by the tool |
| Test ERP (real backend + PostgreSQL 16 + Redis, loopback, synthetic data, **fake spooler**) | ERP `main` @ `4ea34c0`, `RealErp` filter | 12 passed, 0 failed, 1 skipped: `ReprintOfAnInFlightJobIsRefusedByTheErpGuard` — **the `REPRINT_IN_PROGRESS` guard is absent from this ERP ref** (the print handoff says it is an uncommitted ERP change). Includes 6 simultaneous claims → exactly one delivery |
| CI | not run (nothing pushed) | the new CI step and release steps are untested until a run |
| Windows (real spooler to a file port, DPAPI, installer) | not run in this session | CI + owner's manual ticket |
| Physical printer | **none** | owner's manual ticket |
Not run anywhere: the ERP's own multi-connection PostgreSQL test of `SKIP LOCKED` and of the reprint advisory lock (the handoff keeps it *pending*; the six-claim test above is an agent-side
API observation and is not a substitute). Mocks (`MockErp`, `FakeSpooler`, fault-injecting stores) prove logic, not devices.

Env-gated tests (skipped unless the variable is set): `LP_TEST_ERP_ORIGIN` + `LP_TEST_ERP_PASSWORD` (13 RealErp), `LP_RELEASE_FIXTURES` (1), `LP_RELEASE_INTEROP` (1), `LP_PERF_DIR` (1, memory measurement), plus 3 that need Windows.

## Commands
```bash
dotnet restore LabelPrinter.slnx --locked-mode
```
```bash
dotnet build LabelPrinter.slnx --no-restore
```
```bash
dotnet run --project tests/LabelPrinter.Agent.Core.Tests --no-build
```
Contract fixture conformance (extract the owner's bundle somewhere outside the repository first):
```bash
LP_RELEASE_FIXTURES=/path/to/flow-release-contract-handoff/fixtures dotnet run --project tests/LabelPrinter.Agent.Core.Tests --no-build -- ReleaseContract
```
Release tool (signing key only from the environment, never an argument):
```bash
node tools/release/flow-release.mjs keygen --private-out flowprinter-beta.key.pem --public-out flowprinter-beta.pub.pem
```
```bash
RELEASE_ED25519_PRIVATE_KEY_PEM_FLOWPRINTER_BETA="$(cat flowprinter-beta.key.pem)" node tools/release/flow-release.mjs build --channel beta --version <v> --installer <exe> --out <dir>
```
```bash
node tools/release/flow-release.mjs verify --dir <dir> --artifacts <installer dir> --anchor flowprinter-beta.pub.pem --channel beta --installed <current version>
```
Real test ERP (disposable container only): see `docs/integration-testing.md`.

## Ed25519 verifier: BouncyCastle.Cryptography 2.7.0 (owner-approved 2026-12-01, local change, not committed)
- Pinned as `Version="[2.7.0]"` in `LabelPrinter.Agent.Core.csproj`; all four `packages.lock.json` pin 2.7.0 with content hash `U+12df8UEWHg…kMcLw==`; `restore --locked-mode` and a locked `win-x64` self-contained publish pass; the published folder contains `BouncyCastle.Cryptography.dll` (5.2 MB, managed, no native code). Notice and MIT text: `THIRD-PARTY-NOTICES.txt`.
- **No fallback:** any false, exception or malformed input means "not verified" and the release is refused. A test fails if `Ed25519.cs` contains handwritten curve code or a second verifier.
- **Memory:** pure Ed25519 needs the whole message in one array. A file is checked against the signed size (never above the 200 MB cap) *before* any allocation, read once into exactly one array, and refused if it grew. Measured in a fresh process on an 80 MB installer-sized file signed by the node tool with a throw-away key: verified in 563 ms, allocated 80.1 MB (one buffer), working set 31 MB before → 119 MB peak (**+88 MB**). The earlier evaluation adapter that copied the stream allocated about 160 MB for the same size.
- **Strictness:** in a 4,914-input comparison BouncyCastle, OpenSSL and the (now removed) handwritten verifier agreed on every ordinary valid/tampered/malleable input; BouncyCastle is stricter on small-order public keys and non-canonical encodings, which cannot be anchors.
- **Unresolved checks (recorded, not hidden):** (1) advisories were checked only in the NuGet.org vulnerability feed (updated 2026-11-30; three older moderate advisories affect < 2.3.1, none affect 2.7.0; `dotnet list package --vulnerable --include-transitive` clean); the GitHub advisory database could not be queried from this session; (2) package signatures are present (author: Legion of the Bouncy Castle Inc.; repository countersignature: NuGet.org) but **certificate revocation could not be checked** (`NU3018/NU3028 RevocationStatusUnknown`: no route to the CRL/OCSP servers) — re-run `dotnet nuget verify` on a machine with internet access; (3) not reviewed: BouncyCastle's source or its release provenance beyond the nuspec's repository commit.

## What implements the contract
| Contract requirement | Where | State |
|---|---|---|
| Ed25519, canonical manifest bytes, signature checked before parsing | `Core/Updates/Ed25519.cs` = **BouncyCastle.Cryptography 2.7.0** (exact pin `[2.7.0]`, MIT; no handwritten verifier, no fallback), `FlowRelease.cs` | done, tested (RFC 8032 vectors, 9 contract cases, node interop) |
| Verification order and codes (TLS_REQUIRED … BAD_ARTIFACT_SIGNATURE) | `FlowRelease.VerifyManifest/CheckArtifact/VerifyDetached` | steps 1–11, 13 and the one installer's step 12 tested; `WRONG_ARCH`, `KEY_ID_MISMATCH`, `INCOMPATIBLE`, `MISSING_ARTIFACT` covered by `UpdateFlowTests.ContractRulesAreEnforcedByTheService` |
| Product `flowprinter`, channels `stable`/`beta`, arch `win-x64` | constants; this build's channel is **beta** (`UpdateOptions.DefaultChannel`) | done |
| Separate key per product **and channel**, no shared anchor, test key never anchored | `TrustedKeys.FlowBetaSpkiBase64` / `FlowStableSpkiBase64`; `ProductionAnchorsNeverContainTheTestKey` | **both lists are empty**: the updater is OFF ("not enabled") until the owner supplies the Flow Print public keys |
| Two independent proofs (hash+size in the signed manifest, detached `<installer>.sig`) | `UpdateService.Install` | done: the installer is deleted unless both hold |
| Revocation, downgrade refusal | manifest `revokedVersions` (repo variable `REVOKED_VERSIONS`), step 9/11 | done. Not done: administrative downgrade and "revoked installed version moves to a lower safe version" (contract allows, not built) |
| Protected signing | job `publish` runs in GitHub environment `flow-print-release`; key only as secret `RELEASE_ED25519_PRIVATE_KEY_PEM_FLOWPRINTER_BETA`; the step refuses to publish unless the signing key is anchored in `TrustedKeys.cs` of that commit | **owner must add required reviewers** to the environment |
| Tag/version authority | `release.yml`: version grammar, prerelease only, tag push must be on `main`, existing tag ⇒ refuse | done, untested in CI |
| Staging, controlled replacement | download to `update\*.part`, verify, rename, installer `/SILENT /UPDATE=1`, installer stops the agent first; ledger folder untouched | done |
| Post-update health check, automatic rollback | **implemented locally, unverified on Windows**: backup-before-update, guard from the old files, binary-vs-environment health, journal-aware rollback refusal; `docs/flow-print/update-rollback.md` (incl. what still needs a Windows device). Updates remain disabled (no anchored key) |
| Authenticode | none; stated in the installer notice and docs. Ed25519/SHA-256 are not Windows code signing and do not remove SmartScreen | — |

**File names on the server (this program's choice; the contract does not fix them):** `/downloads/flowprinter-<channel>-manifest.json`, `…manifest.json.sig`,
`/downloads/<installer>`, `/downloads/<installer>.sig`. The ERP mirror/publish workflow must copy them (change request CR-11).

**Bridge release.** Installed 0.2.x programs only understand the old ECDSA manifest (`agent-update.json`). The release workflow therefore still signs it when
`UPDATE_SIGNING_KEY` exists, so they can reach this release **once**; the new program ignores that file. Drop the bridge after the last 0.2.x copy is gone.

## Key rotation and revocation
1. Create the Flow Print keys, one pair **per channel** (`keygen`); keep private files only as CI secrets, delete working copies, keep an offline backup.
2. Put each public key's SPKI base64 (printed by `keygen`) into that channel's list in `TrustedKeys.cs`; publish the fingerprints in the README and release notes.
3. Rotation: release N anchors old+new (signed by the old key), then release N+1 signed by the new key, then drop the old anchor.
4. Revoke a bad release: set `REVOKED_VERSIONS=<v>` and publish the next signed manifest; set `active:false`/`revoked` for its website entry and use the ERP's `enabled` off switch if needed.
5. Leaked key: stop publishing, rotate as above; programs that anchor the leaked key cannot be protected remotely and need a manually verified installer.
6. The contract's TEST key is derivable from public information and must never be anchored in a build; a test enforces it.

## Independent verification of the first Flow Print installer (no Authenticode)
1. Download from the ERP page only; note file name, size, SHA-256.
2. `Get-FileHash -Algorithm SHA256 .\LabelPrinterAgent-<v>-win-x64-unsigned-setup.exe` must equal the published value.
3. Verify the signature with a tool other than this program: `node tools/release/flow-release.mjs verify …` with the **published key fingerprint's** public key, or OpenSSL ≥ 3
   (`openssl pkeyutl -verify -pubin -inkey pub.pem -rawin -in <installer> -sigfile <decoded .sig>`). Compare the key fingerprint with the one in the README/release notes.
4. `Get-AuthenticodeSignature` returns `NotSigned`; Windows shows "Unknown publisher". Do not disable Defender/SmartScreen.

## Website metadata
No Flow Print release exists, so there are **no real values to hand over**. `flow-release.mjs build` writes `website-entry.json` in the contract's field set
(`id flowprinter-win-x64`, `product`, `version`, `channel`, `arch`, `filename`, same-origin `url`, `sizeBytes`, `sha256`, `manifestUrl`, `signatureUrl`,
`keyFingerprint`, `authenticode: none`, `publishedAt`) with `active:false` and **no `approval`** — only the owner approves.
Contract rules that matter: the homepage shows **only `stable`** and only an owner-approved, independently verified entry; this program ships on **beta**, so a beta
release never gets a card. The ERP's existing experimental-installer card (`installers.json`) is a separate path. Flow Print URLs must be same-origin `/downloads/…`, never
a GitHub release link. Approved files that can be distributed separately: installer, `<installer>.sig`, the manifest and its `.sig`, `SHA256SUMS.txt`.
Not distributable: any private key, `UPDATE_SIGNING_KEY`/`RELEASE_ED25519_…` values.

## Public repository (conflict to resolve)
Both bundles describe Flow Print as **private**. This repository is **public** (checked 2026-11-29), so anything committed here is world-readable: the bundles' fixtures and the
confidential print-API handoff were therefore kept **out** of the tree (tests read fixtures from an environment path). Decide one of: make the repository private (owner action;
visibility was not changed), or approve vendoring the synthetic fixtures into the repo. Until then CI skips the 9-case fixture test and runs only the repository-local tests.

## Uninstall behaviour
Ordinary uninstall (interactive or silent) removes the program, the autostart value and shortcuts and **keeps** `%LOCALAPPDATA%\LabelPrinterAgent`. Full data removal exists only in the
interactive uninstaller (default **No**); if `LabelPrinterAgent.exe unresolved` (run before removal) reports open jobs or owed acknowledgements, a second explicit warning must also be
confirmed. Silent uninstall never deletes data.
