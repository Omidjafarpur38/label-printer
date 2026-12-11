# Privacy (what the program does with data)

Flow Print prints labels that your ERP sends to one printer you choose. This page says exactly what data it
handles. The same summary (in Persian) is inside the program: tab "راهنما", section "حریم خصوصی".

## What is sent to the server
The server is the ERP that issued your pairing code. The address is built into the program.

| When | What is sent |
|---|---|
| Pairing (once) | the pairing code you typed; a random install id (a GUID made on this PC, not derived from hardware); the computer name you entered (default: the Windows computer name); the program version; the supported protocol versions; the operating system name (`windows`) and build number |
| Every ~30 s while running | program version and supported protocol versions, with the agent credential |
| When you select a printer | printer display name, Windows print queue name, printer language (TSPL/ZPL), resolution and label size **of the one printer you selected** |
| Job handling | job state changes (accepted, sent to the Windows queue, completed, failed, cancelled, unknown), the Windows queue job number and error codes |
| Update check (every ~6 h) | an ordinary HTTPS request for two small files; the only identifier in it is `User-Agent: LabelPrinterAgent/<version>`. The server necessarily sees your IP address and the time, as for any web request |

## What is received
Label print jobs (the printer commands your ERP generated) and instructions such as "cancel this job".

## What the program does NOT do
- It does not read your documents, files, browser data, e-mail, contacts, clipboard, screen, keyboard, camera, microphone or location.
- It does not list or report your other printers to the server (it only shows the local list inside its own window so you can choose one).
- It has no analytics, advertising, tracking or crash-report upload, and talks to no third-party service.
- It does not scan the network, open any port reachable from outside this PC, or change Windows, Defender or firewall settings.
- It does not run code it fetched from the internet, except a newer version of itself that (1) carries a valid signature from
  the key built into the program, (2) matches its signed size and SHA-256, and (3) either you approved by pressing the install button, or "Automatic update" is on (the default) and no job was
  being printed. Turn "Automatic update" off in the Jobs tab to be asked every time.

## What is stored on this PC
Folder `%LOCALAPPDATA%\LabelPrinterAgent` (current Windows user only):
- the agent credential, encrypted with Windows DPAPI for your user account; the install id; settings (selected printer, pause, autostart);
- the job journal and the print data of recent jobs; `agent.log` (codes and ids, never the credential or a pairing code);
- `update\` (a downloaded installer until the next start) and a private browser profile folder for the control window.

The control window is a local page on `127.0.0.1` shown by Microsoft Edge (or your default browser). Edge itself is a
Microsoft product with its own privacy terms; the program uses a separate profile folder for it and loads nothing from the internet in it.

## Your controls
- **Disconnect** (control window) forgets the pairing on this PC. Ask your ERP administrator to revoke the computer on the server too.
- **Uninstall** removes the program. It keeps the data folder unless you choose to delete it (or delete the folder yourself).
- **Autostart** can be switched off in the window at any time. **Stop sending** pauses everything.

## The server side
What the ERP does with the data above (retention, access, backups) is decided by the operator of that ERP, not by this program.
Questions about that go to the administrator who gave you the pairing code.
