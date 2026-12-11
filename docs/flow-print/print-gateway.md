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

## Rendering and DPI (stage 3)
`RichAdapter: 0` (Spooler) enables `RasterAdapter`: **PNG only** -> TSPL or ZPL -> existing Raw spooler. DPI, width and height come from the operator-declared printer in `settings.json` (not detected). Pipeline in `Printing/Raster.cs`: managed PNG decoder (non-interlaced, size-bounded before allocation) -> rotate (0/90/180/270) -> margin inset -> fit keeping aspect (area-average down; enlarge only by whole factors, nearest-neighbour; never interpolated) -> centre on a white canvas of exactly `round(mm/25.4*dpi)` dots -> threshold -> 1-bit. Copies come from the job envelope; the journal keeps the original PNG, and only the converted copy reaches the spooler. Failure before the spooler is `RejectedNothingWritten`.

| 50x30 mm | canvas |
|---|---|
| 203 dpi | 400 x 240 |
| 300 dpi | 591 x 354 |
| 600 dpi | 1181 x 709 |

Example (all optional; density/speed are sent only if set and are not validated against the printer):
```json
{ "Features": { "RichFormats": true, "RichAdapter": 0,
  "Render": { "Rotation": 90, "MarginMm": 1.5, "Threshold": 128, "Density": 10, "Speed": 4, "GapMm": 2 } } }
```
Raw example: a TSPL/ZPL/ESC-POS job is unchanged and never inspected beyond the magic-number check. PDF/JPEG/HTML: refused (nothing written).

**Bit polarity is unconfirmed on hardware.** ZPL `^GF` prints 1-bits; TSPL `BITMAP` mode 0 is encoded 0 = black, based on a third-party sample ([Hackernoon TSPL guide](https://hackernoon.com/lite/how-to-print-images-with-tspl-and-javascript)), not TSC's manual. Print a test label before any production use; an inverted label means flip `Tspl` polarity.

## QZ Tray adapter (stage 4, optional)
`RichAdapter: 1` (Qz) plus `Features.Qz` sends PDF/PNG/JPEG/HTML to a local QZ Tray; Raw (TSPL/ZPL/ESC-POS) never goes through QZ.
```json
{ "Features": { "RichFormats": true, "RichAdapter": 1,
  "Qz": { "Host": "localhost", "Port": 8181, "Secure": true, "PinnedCertSha256": "<hex sha-256 of QZ's certificate>", "TimeoutSec": 30 } } }
```
- **Loopback only:** `Host` must be `localhost`, `127.0.0.1` or `::1`; anything else is refused at start. `Secure:false` uses `ws://` (default port 8182).
- **TLS:** wss uses normal platform validation; QZ's own self-signed certificate fails it unless trusted, so pin it with `PinnedCertSha256` (an exact pin replaces chain validation for that connection only). Never disabled globally.
- **Protocol source:** `qz-tray.js` on the QZ GitHub master (`2.3.1-SNAPSHOT`, read 2026-12-05) plus the QZ signing wiki (edited 2026-07-17). qz.io docs were unreachable. Verified from source: URL/ports, message fields (`call`, `params`, `timestamp`, `uid`, `position`, `signature`, `signAlgorithm`), the `uid` reply matching, the signed text (compact JSON `{call, params, timestamp}`), the signer input (lowercase hex SHA-256 of that text), the unsigned call list, `print` params (`printer`, `options`, `data[{type, format, flavor, data}]`), default option set, `units`/`size`/`density` semantics.
- **Job mapping:** PDF -> `pixel/pdf/base64`, image -> `pixel/image/base64`, HTML -> `pixel/html/plain`. Size/density from the declared printer (units `in`, size = mm/25.4, `density` = DPI for image/HTML). PDF keeps `density 0, rasterize false` (vector path) unless `Qz.Rasterize` is true. Copies come from the job envelope. Printer name = the configured Windows queue name.
- **Outcomes:** no connection, handshake refused, or signer failure = rejected, nothing written. After the print call left: success reply = accepted (QZ took it; not paper), error reply / timeout / close = `Unknown` (operator review; never auto-retried). QZ itself has no idempotency, so the ledger is the only guard against double printing.
- **Signing:** the private key lives in the backend. The agent only has the `IQzSigner` seam; the shipped `NoQzSigner` sends **unsigned** requests, so QZ will treat them as untrusted (it may show a dialog), i.e. **silent printing through QZ is not achieved yet**. Needed: an ERP endpoint that signs the hex digest (RSA, the algorithm named in `signAlgorithm`, PKCS#8 2048-bit key per the QZ wiki) and returns the certificate. Specified as CR-12 in `qz-signing-endpoint.md` (specification only, not implemented in the ERP).
- **Known risks:** JSON escaping must equal what QZ's server rebuilds for verification (non-ASCII printer names are the likely failure); one connection per job; `position` is sent as 0,0.

## Not done (honest status)
- **QZ against a real QZ Tray**, the backend signer, and silent printing via QZ: not run. Tested only against an in-process fake WebSocket server that mimics the source-verified behaviour.
- **PDF, HTML and JPEG on the Spooler adapter** (need an engine; no dependency added; they work only via QZ), calibration, per-job media/DPI from the envelope, printer discovery API, remote queue API (needs ERP changes), Credential Manager, code signing: not implemented.
- Replay set is in memory; after restart only the 60 s window bounds replay.
- No real printer, Windows Spooler or QZ run. No physical output observed. DPI quality at 203/300/600 is verified only as pixel arithmetic.

## Test print, language guess, page printers (A4/A5)
- **Test print** (control window, printer tab): one fixed calibration label (frame at the label edge + `FLOW PRINT TEST`, TSPL or ZPL, `Printing/TestPrint.cs`) on the
  *saved* printer through the same RAW spooler path as ERP jobs; the window shows what Windows answered (job number, or the refusal code) and the
  elapsed time. It is not an ERP job: never journaled, never reported, not retained in the queue.
- **Language "Auto"**: guessed from the queue's driver name (Zebra/ZDesigner → ZPL; TSC, 4BARCODE, iDPRT, TSPL → TSPL; EPL/EZPL/DPL drivers
  never guessed), on a background task with a 5 s bound, also when a queue is picked. The driver's resolution and page size are read too (GDI
  `LOGPIXELSY`, `PHYSICALWIDTH/HEIGHT`); a driver page size that differs from the form is shown as a warning. Anything else, both, or a
  timeout → "Unknown"; the operator chooses.
- **Label stock** (`Printing/Media.cs`, findings in `inno-test-findings.md`): `MediaSource` *studio* (default, also for older settings) follows
  each job's `output.mediaMm`/`gapMm`; when they differ from the last stock, `MediaFollowingSpooler` first queues a set-up job (TSPL
  `SIZE`/`GAP`/`GAPDETECT`, ZPL `^MN`/`^PW`/`^LL` + `~JC`; continuous = gap 0 → `GAP 0,0` / `^MNN`, no calibration), then the job's
  unchanged bytes; a refused set-up means the job is not written (`MEDIA_SETUP_FAILED`). *fixed* refuses other designs before download
  (`MEDIA_*_MISMATCH`, tolerance 0.5 mm). The PNG raster path uses the job's media. "Calibrate paper" sends the set-up alone. The commands
  follow the TSC/Zebra manuals and are **not yet observed on hardware**.
- **A4/A5**: the queue is driven through its Windows driver (GDI): paper requested only if the driver lists it, printable area and resolution
  read from the driver, quality left at the driver default; no DPI is entered. Today only the test page uses it. ERP jobs are **not** routed to a
  page printer: the ERP printer contract carries TSPL/ZPL only, so the agent does not register a page printer (worker state NoPrinter with a
  message) rather than report a made-up language. Routing cloud jobs to A4/A5 needs an ERP contract change (open request).
- **History fields**: the envelope has no job name, form or sender; the window shows id, kind, submission time and copies. Showing the others
  needs the ERP to add them to the envelope (open request).
