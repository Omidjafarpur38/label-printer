# ERP contract consumed by Flow Print, and change requests

Source of truth: the ERP code. Read read-only at `Omidjafarpur38/jeans-production-erp` `main` @ `4ea34c022c5521f15d3d3f449ed880520c87b7f9`
(v1.649.0, 2026-11-29; shallow clone, so no diff against the earlier baselines in `docs/erp-baseline.md` was possible). Nothing was edited in the ERP.

**Handoff bundles (received later in the session, both verified):** `flow-print-private-api-handoff-v1.tar.gz` (SHA-256 `9b5f88c3…a7e6`) and
`flow-release-contract-handoff-v1.tar.gz` (SHA-256 `474a117c…5890`), each matched against the owner's value and its internal `INVENTORY.sha256`.
The print-API handoff is marked confidential, so this public repository records only agent-relevant findings, not its text. Findings: it agrees with the ERP source read
above; its base path is written `/api/label-agent/*` while the real routes are `/api/label-agent/v1/*` (what the agent uses); its envelope example is abbreviated (the
real envelope also carries `copies`, `authorizationExpiresAt`, `agentMustNotSubmitAfter`, as seen on the wire in the real-ERP tests); and it states that the
`REPRINT_IN_PROGRESS` guard exists **only in an uncommitted ERP change**. The release contract is implemented in `docs/flow-print/release.md`.

## Operations the agent uses (`/label-agent/v1`, credential `Authorization: Bearer lpa1_<keyId>.<secret>`, no user JWT)

| Operation | Route | Agent behaviour | Evidence |
|---|---|---|---|
| Pair | `POST /pair` (code → credential, `negotiatedContract`) | code never in args/logs; credential DPAPI-protected | `ControlPanelFlowTests`, `IdentityStoreTests`, Windows CI (DPAPI) |
| Heartbeat | `POST /heartbeat` | `negotiated` contract, `paused`, `cancelJobIds` | `HttpTransportTests`, real ERP |
| Printer report | `PUT /printers` | one operator-chosen printer, `unverified` until test print | `IdentityStoreTests` |
| Claim | `POST /jobs/claim` → `{jobs, cancelJobIds, paused}` | envelope validated before any download; other agent/tenant job refused | `ClaimAndAcceptanceTests`, `ModelValidationTests` |
| Payload | `GET /jobs/:id/payload` | size + SHA-256 against the envelope | `HttpTransportTests`, `ModelValidationTests` |
| Accept | `POST /jobs/:id/accept` | only after the journal holds the job | `ErpIsNotToldAcceptedBeforeTheJournalHoldsTheJob` |
| Events | `POST /jobs/:id/events` (`seq`, `eventId`, `evidence`) | durable outbox, resend until acknowledged | `EventDeliveryTests` |
| Reconcile | `POST /jobs/reconcile` → `resume | abandon | report_events` | `resume` only continues a never-submitted job | `ReconciliationAndRestartTests` |
| Rotate | `POST /credential/rotate` | after 60 d; falls back once to the old credential | `IdentityStoreTests`, `RealErpTests` (skipped here) |
| Cancel | arrives as `cancelJobIds` (heartbeat/claim/reconcile) | honoured only before submission intent | `SubmissionTests.CancellationOnlyBeforeSubmissionIntent`, `CancelAfterSubmissionIsTooLate` |
| Reprint | **no agent route.** User route `POST /label-print/jobs/:id/reprint` (JWT, `labelPrint:create` + `requireAdmin` + flag; body `confirm:true`, non-empty `reason`, `idempotencyKey`) creates a **new job** with `reprintOf` | agent receives an ordinary envelope; refuses `reprintOf == jobId`; never merges it with the original | `ModelValidationTests.ReprintMustReferenceADifferentJob`, `UnknownOutcomeTests.ExplicitReprintIsANewJobThatReferencesTheOriginal` |
| Operator resolution of unknown | user route `POST /label-print/jobs/:id/resolve` | none; the agent never resolves by itself | `UnknownResolvesOnlyOnPositiveEvidence` |

Sensitive operations (reprint, cancel, resolve, pairing codes, revoke) are enforced **by the server**: RBAC `labelPrint`, `requireAdmin`, the
feature flag, `confirm`/`reason`, and the `idempotencyKey` (a double click → same key → same job). The agent has no UI for them and cannot
create a reprint. Errors are read from the flat body: HTTP status + `error_code`, never the message.

## Health is three separate facts
`AgentService` reports `WorkerState` and the runner keeps `ErpReachable`: *ERP connectivity* (last clean cycle), *agent health* (journal OK, not
quarantined, credential accepted) and *printer availability* (selected queue present). An offline printer or an ERP outage never marks the
binary unhealthy; a corrupt journal, quarantine or rejected credential does.

## Change requests to the ERP session (not implemented here; no route invented)

| # | Gap | Requested change | Acceptance test |
|---|---|---|---|
| CR-1 | The envelope carries `reprintOf` and the new job's `idempotencyKey`, but **not the reason, the requesting user, or proof of authorisation**. The agent cannot show or log *why* a physical duplicate is allowed. | Add `reprint: { requestId, reason, requestedByUserId, originalJobId }` to the claim envelope when `reprintOf` is set; keep it out of the content hash only if the ERP wishes. | Create a job, reprint with reason "label torn"; claim returns `reprint.reason == "label torn"`; the same `idempotencyKey` twice returns one job. |
| CR-2 | `reconcile` answers `resume` for a job the agent reports `unknown`. | Treat local `unknown/failed/cancelled` like `report_events` (already requested in `docs/erp-baseline.md` §4). | Report a job `unknown`; the directive is `report_events`, never `resume`. |
| CR-3 | `POST /pair` and the envelope give no tenant id. Job identity is scoped `(agentId, jobId)`, which is sound, but the operator cannot see which tenant a PC is paired to. | Return a display-only `tenantDisplayName` in the pair response. | Pair against test tenant A; the response names A. |
| CR-4 | 429 carries `error_code: SYSTEM_INTERNAL_ERROR`; 426 hides `serverSupported[]` in prose. | A dedicated rate-limit code and a `serverSupported` array. | Seventh heartbeat in a minute → `error_code: RATE_LIMITED`, `Retry-After`. |
| CR-5 | The idempotency layer can replay the plaintext pairing code when `X-Client-Request-Id` is sent. | Exclude `/pairing-codes` responses from replay storage. | Two identical requests with one request id: the second response contains no code. |
| CR-6 | No agent-side "draining" signal: before an update the agent stops claiming, but the ERP only learns it from silence. | Optional `draining: true` heartbeat field so the ERP does not count the pause as an outage. | Heartbeat with `draining:true` → agent shown as "updating", jobs stay queued, no redelivery storm. |
| CR-7 | ~~release contract missing~~ answered by the owner's `flow-release/1` bundle. Remaining: the ERP's `build-label-agent-download-entry.mjs` / `installers.json` still speak the older `release-manifest.json` + `channel: experimental` format. | Teach the homepage path the contract entry (`product flowprinter`, `channel stable|beta`, `keyFingerprint`, `approval`). | The entry in `release.md` (from `website-entry.json`) is accepted and shown only when `stable` and approved. |
| CR-10 | `REPRINT_IN_PROGRESS` guard is not in ERP `main` @ `4ea34c0` (real-ERP run: a reprint of a queued original was accepted). | Commit and deploy the guard. | `RealErpTests.ReprintOfAnInFlightJobIsRefusedByTheErpGuard` passes (it is skipped, not passed, while the guard is absent). The agent does **not** rely on it: duplicate prevention is the local ledger. |
| CR-11 | The ERP mirror and its publish workflow copy only the installer and `installers.json`. Flow Print now also needs `flowprinter-<channel>-manifest.json`, `….json.sig`, `<installer>.sig` served from `/downloads/`. | Extend the publish workflow's copy+verify list; keep the installer name regexp. | Public download of all four files succeeds and the program's check reaches "Available" against a test manifest. |
| CR-8 | ERP assets still say "Label Printer Agent" (`downloads/label-agent-experimental.template.json` install steps and `desc`, publish-workflow titles); `desc` says "عامل". | Display strings → "فلو پرینت / Flow Print". Keep `id: label-agent-win-x64-experimental` and the file-name regexp (`LabelPrinterAgent-*-win-x64-setup.exe`). | Card shows the new name; the publish workflow still accepts the installer name. |
| CR-9 | `unknown → failed` is allowed on the server but forbidden in the core (documented). No change requested; listed so the asymmetry is not "fixed" by accident. | — | — |
| CR-13 | The envelope carries `mediaMm` and `gapMm` but not the profile's `media.sensor` (gap / mark / continuous). | Send `gapMm: 0` for a continuous profile, or add `output.sensor`. Build the payload's own `SIZE`/`GAP` from the same profile. | Continuous profile → claim shows `gapMm == 0`; a mark profile is distinguishable. |
| CR-12 | QZ Tray (optional adapter) trusts only signed requests; the signing key must stay in the ERP. No route exists. | `GET /qz/certificate` and `POST /qz/sign` as specified in `docs/flow-print/qz-signing-endpoint.md` (flag-gated, job-bound, rate-limited, audited). | Table at the end of that document. |

Server guarantees the agent depends on and that this session could only read, not run: lease redelivery to the same agent only, event
de-duplication by `eventId`/`(jobId,seq)`, `/accept` idempotency. They are exercised by `RealErpTests` (see `release.md` evidence table for
whether that run happened in this session).
