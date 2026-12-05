# ERP endpoint for QZ Tray signing (proposal CR-12)

Status: **specification only.** Nothing is implemented in the ERP (separate repository, not edited) or in the agent. The agent has the seam
(`IQzSigner`) and ships `NoQzSigner`, so QZ requests are unsigned until this exists. Not run against a real ERP or QZ Tray.

## Why the ERP
QZ trusts a request only if it is signed with the private key matching a certificate QZ trusts. That key must never be on the agent PC,
in Git, in logs or in a client bundle, so the signing happens in the ERP, next to its secret store. Basis of the format: QZ signing wiki
(edited 2026-07-17: RSA, PKCS#8 2048-bit key, SHA512 default, SHA1 for QZ 2.0) and `qz-tray.js` master `2.3.1-SNAPSHOT` (read 2026-12-05):
the signer receives the **lowercase hex SHA-256 of the compact JSON `{"call","params","timestamp"}`** and returns a base64 signature;
the algorithm name (`SHA1|SHA256|SHA512`) travels in `signAlgorithm`.

## Routes (`/api/label-agent/v1`, agent credential `Authorization: Bearer lpa1_…`, no user JWT, `X-Client-Request-Id` honoured)

### `GET /qz/certificate`
`200 { "certificate": "-----BEGIN CERTIFICATE-----…", "algorithm": "SHA512", "fingerprintSha256": "<hex>", "notAfter": "<ISO-8601>" }`
Public certificate only. The agent caches it and sends it in QZ's certificate message. `algorithm` is the one the ERP will sign with.

### `POST /qz/sign`
Request:
```json
{ "requestId": "<uuid>", "call": "print", "jobId": "<uuid>", "digest": "<64 lowercase hex>", "timestamp": 1760000000000, "algorithm": "SHA512" }
```
`200 { "signature": "<base64>", "algorithm": "SHA512", "fingerprintSha256": "<hex>" }`

Server rules (all before any signing):
1. Tenant feature flag `labelPrint.qzSigning` (default **off**) and agent not paused/revoked, else `403 QZ_SIGNING_DISABLED`.
2. `call` must be `print` or `printers.find` (allowlist), else `403 QZ_CALL_NOT_ALLOWED`. `getVersion` is never signed (QZ does not ask).
3. For `print`: `jobId` must be a job of **this agent**, in a state the ERP considers claimable/accepted and not terminal, else `409 QZ_JOB_NOT_SIGNABLE`. Maximum 3 signatures per `(jobId, call)` (the agent submits once; extra covers a reconnect), else `409 QZ_JOB_NOT_SIGNABLE`.
4. `digest` must match `^[0-9a-f]{64}$`; `|now - timestamp| <= 60 s`, else `400 QZ_DIGEST_INVALID` / `400 QZ_TIMESTAMP_SKEW`.
5. `algorithm` must equal the configured one, else `400 QZ_DIGEST_INVALID`.
6. Rate limit per agent (suggest 30/min), else `429 RATE_LIMITED` with `Retry-After`.
7. Same `requestId` again returns the stored response (idempotent); the same `requestId` with a different body is `409`.

The server signs the 64-character hex **string** (not the raw bytes) with RSA-`algorithm` (PKCS#1 v1.5), exactly as the wiki's backend example signs the received string.
Errors use the flat `{ "error_code", "message" }` body the agent already reads (status + `error_code`, never the message).

### Audit and custody
- Audit row per request, allowed or denied: tenant, agent, `jobId`, `call`, `digest`, `requestId`, result code, time. **Never** the signature, the key or any payload.
- Private key only in the ERP secret store/KMS, loaded server-side, never returned, logged or committed; rotate by publishing a second certificate, trusting it in QZ, then retiring the old one. The key and its QZ trust installation are the owner's operational task.

## Residual risk (be honest about it)
The ERP signs a digest; it **cannot see** the printer, options or document inside it. A compromised agent PC with a valid credential could obtain
signatures for a job it legitimately holds and use them for different content on that PC's local QZ. Mitigations above: signing is tied to an
unfinished job of that agent, capped per job, short timestamp window, rate limited, audited, flag-gated. A stronger variant (later): the ERP builds the exact
`print` params from the stored job and returns the signature for that canonical text (QZ accepts pre-signed calls); it needs byte-identical JSON
on both sides and is not proposed for the first version.

## Agent side (after the ERP accepts this)
Extend `IQzSigner.Sign` to receive `(call, jobId, digest, timestamp)`, add an `HttpQzSigner` over the existing transport (TLS, credential in the header only,
no retry inside the signer: a failure before the print call is `RejectedNothingWritten`), fetch/cache `/qz/certificate`. No key material on the PC.

## Acceptance
| Check | Expected |
|---|---|
| Flag off | `/qz/sign` -> `403 QZ_SIGNING_DISABLED`; agent job fails with nothing written |
| Job of another agent / terminal job | `409 QZ_JOB_NOT_SIGNABLE`; no signature |
| 4th signature for one job | `409` |
| `|now - timestamp| > 60 s`, bad digest, other algorithm | `400` |
| Same `requestId` twice | identical response, one audit row marked replay |
| Signature verifies | `openssl dgst -sha512 -verify <cert pubkey> -signature sig <hex-string>` succeeds on the signed hex string |
| Real QZ Tray with the certificate trusted | signed `print` from the agent is accepted without a dialog (**not yet observed**) |
