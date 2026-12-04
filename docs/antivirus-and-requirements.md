# Antivirus, safety checks and system requirements

## Why this build may trigger a warning
The installer and programs are **not digitally signed** yet. Windows SmartScreen and some antivirus products treat any new,
unsigned file with no download history cautiously; it is not a verdict that the file is malicious. Behaviours that heuristics
look at, and why they are legitimate here: it can start with Windows (an optional installer choice, a visible checkbox, switch-off
in the window); it talks to a server over HTTPS (that is its job); it sends data to a printer (its job); it can update itself
(only after your approval and only with a valid signature, see `docs/auto-update.md`).

## What has been done to keep it clean
- No packer, protector, obfuscator or self-extracting wrapper; the program is a normal self-contained .NET application.
- Complete version information (company, product, description) and a manifest that asks for **no administrator rights** (`asInvoker`).
- Per-user install (no services, no drivers, no firewall or Defender changes, no scheduled tasks). The only persistence is the
  optional `HKCU\...\Run` autostart entry the installer offers.
- The control window listens on `127.0.0.1` only, behind a per-run token and strict browser policies.
- The update channel is signed with its own key; the installer started by an update shows a progress window and is never hidden.
- Every release publishes its SHA-256 (release notes and the download page).

## Before you run it (every download)
1. Download only from the official page or the project's Releases page.
2. Compare the SHA-256 with the one published for that exact version:
   `certutil -hashfile <file>.exe SHA256` (or `Get-FileHash -Algorithm SHA256 <file>.exe` in PowerShell).
3. Optional second opinion: upload the file to virustotal.com and read the result (a few generic "unsigned/heuristic" hits on a new
   unsigned build are common; a named malware family is not expected and would be a reason to stop and report it).
4. Do not turn off Defender or SmartScreen. If SmartScreen says "Windows protected your PC", choose *More info*, check that the
   file name is the expected one and the hash matched, then *Run anyway*.

## If your antivirus blocks or quarantines it
- Do not disable the antivirus. Restore the file from quarantine only if the SHA-256 matches the published one.
- Report it as a **false positive** to the vendor. For Microsoft Defender: <https://www.microsoft.com/wdsi/filesubmission>
  (choose "Software developer", attach the file, say it is an unsigned label print agent). Other vendors have a similar form.
- If your company policy requires it, allow only the install folder `%LOCALAPPDATA%\Programs\LabelPrinterAgent`, never whole drives.

## What would remove the warnings for good (owner decision)
A code-signing certificate for the publisher (EV for immediate SmartScreen reputation) or a free open-source signing programme
if the repository qualifies (it needs an OSI-approved licence; this repository has none yet). See `docs/security-and-signing.md`.

## System requirements (so it runs without problems)
- Windows 10 version 1809 (build 17763) or newer, or Windows 11, 64-bit (x64). A normal (non-admin) user account is enough.
- Microsoft Edge (preinstalled on Windows 10/11) or another browser for the control window.
- About 30 MB to download and a few hundred MB free on the system drive (the .NET runtime is included; no separate install).
- The label printer installed in Windows (driver present, queue visible in *Settings > Printers*) and able to print raw TSPL/ZPL data.
- Internet: outbound HTTPS (port 443) to the ERP server. Nothing inbound. The Windows proxy settings are used if a proxy is set.
  A firewall or filter must not intercept TLS for that server.
- The PC **clock and time zone must be correct** (TLS certificates and job deadlines depend on it).
- Keep the PC awake and the Windows user logged in during working hours: it runs in the signed-in user's session.
- An ERP administrator must have enabled label printing for your company and created a one-time pairing code (10 minutes).

## Quick troubleshooting
| Symptom | What to do |
|---|---|
| "Unknown publisher" / SmartScreen | expected for this build; verify the SHA-256, then run |
| Window does not open | start *Flow Print* from the Start menu; if Edge is missing the default browser is used |
| Pairing says the code is invalid | codes work once and last 10 minutes; make a new one |
| Cannot connect | check internet, proxy/firewall and the PC clock; the window says whether the server is reachable |
| Printer not in the list | install it in Windows first; reopen the window |
| Job says expired / not printed | nothing was printed; create the job again in the ERP |
| Job says "unknown" | check the label by eye; it is never reprinted automatically |
| Antivirus quarantined a file | see the section above; never disable the antivirus |
