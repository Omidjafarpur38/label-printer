# Print gateway extensions (stage 1, experimental, off by default)

Additive Core modules, now wired into the host (stage 2) behind `settings.json` -> `Features`.

Migration: `Features` is a new optional property. A settings file without it loads as all-off and is rewritten without the key; an older program ignores the key if present. Flags are read at worker start (restart to apply). Example (opt in, rich payloads then fail closed because no rich adapter exists yet):
```json
{ "Features": { "RichFormats": true, "RichAdapter": 0, "RemoteCommands": false } }
```
With flags off the platform spooler is used directly (no wrapper). The startup queue check now goes through `PrinterResolver` (same result: missing queue means `PrinterMissing`, no fallback).

| Module | Purpose |
|---|---|
| `Printing/PrintFeatures` | flags: `RichFormats` (default off), `RichAdapter` (Spooler/Qz), `RemoteCommands` (default off) |
| `Printing/RoutingSpooler` | decorator over `ISpooler`; flag off = pass-through. Raw is never reinterpreted (magic-number sniff only for PDF/PNG/JPEG/HTML). A rich payload without a capable adapter fails with `FORMAT_NOT_SUPPORTED_BY_ADAPTER`, nothing written, no fallback |
| `Printing/QzAdapter` | optional; outcome mapping only (`Rejected` only if nothing was sent, else `Unknown`, never auto-retried) |
| `Printing/PrinterResolver` | job printer, else machine default; missing/offline printer is an error, never rerouted |
| `Printing/MediaMath` | mm to pixels at a DPI (50 mm: 400 / 591 / 1181 px at 203 / 300 / 600) |
| `Remote/CommandAuthorizer` | backend-signed (Ed25519) commands: agent binding, 60 s window, single-use (id, nonce), RBAC (Viewer inspect; Operator pause/resume/cancel; Admin reprint), every decision audited |

## Not done (honest status)
- **QZ WebSocket client**: wire format not verified. Official wiki (GitHub, edited 2026-07-17) confirms only: SHA512 signing by default, SHA1 for QZ 2.0, `setSignatureAlgorithm("SHA512")` since 2.1, signing done by the backend, `private-key.pem` PKCS#8. The qz.io docs page was unreachable here. Signing key stays in the backend; QZ's RSA signature is separate from the Ed25519 command signature.
- **PDF/HTML/image rendering on the Spooler adapter**, DPI/density/speed/rotation/calibration settings, printer discovery API, remote queue API (needs ERP changes), TLS pinning, Credential Manager, code signing: not implemented.
- Replay set is in memory; after restart only the 60 s window bounds replay.
- No real printer, Windows Spooler or QZ run. No physical output observed. DPI quality at 203/300/600 is verified only as pixel arithmetic.
