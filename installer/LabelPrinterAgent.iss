; Inno Setup script for Flow Print.
; Per-user install: no administrator rights, nothing outside the user's profile, no service, no autostart.
; Build: ISCC /DAppVersion=<version> /DPublishDir=<publish dir> /DOutputDir=<dir> installer\LabelPrinterAgent.iss

#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef PublishDir
  #error PublishDir is required
#endif
#ifndef OutputDir
  #define OutputDir "."
#endif

[Setup]
AppId={{6C0B3A6E-5B7D-4B43-9D1F-0E3A7C2D9A51}
AppName=Flow Printer
AppVersion={#AppVersion}
AppVerName=Flow Printer {#AppVersion}
AppPublisher=Omid Jafarpour
DefaultDirName={localappdata}\Programs\LabelPrinterAgent
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=LabelPrinterAgent-{#AppVersion}-win-x64-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=Flow Printer {#AppVersion}
InfoBeforeFile=..\docs\installer-notice.txt
CloseApplications=no
SetupLogging=yes
SetupIconFile=..\src\LabelPrinter.Agent\app.ico
WizardSmallImageFile=wizard-small.bmp
VersionInfoCompany=Flow Poshak
VersionInfoProductName=Flow Printer
VersionInfoDescription=Flow Printer setup
VersionInfoCopyright=Copyright (c) Omid Jafarpour. All rights reserved.
UninstallDisplayIcon={app}\LabelPrinterAgentBg.exe

[Tasks]
Name: "autostart"; Description: "Start Flow Printer automatically when Windows starts (no window; recommended)"
Name: "desktopicon"; Description: "Create a desktop icon"

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "..\docs\setup-guide.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\recovery.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\privacy.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\antivirus-and-requirements.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\installer-notice.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Flow Printer\Flow Printer"; Filename: "{app}\LabelPrinterAgentBg.exe"; Comment: "Open the Flow Printer control window"
Name: "{autodesktop}\Flow Printer"; Filename: "{app}\LabelPrinterAgentBg.exe"; Comment: "Open the Flow Printer control window"; Tasks: desktopicon
Name: "{autoprograms}\Flow Printer\Setup guide"; Filename: "{app}\setup-guide.md"
Name: "{autoprograms}\Flow Printer\Command prompt here"; Filename: "{cmd}"; Parameters: "/K ""cd /d ""{app}"" && LabelPrinterAgent.exe status"""; WorkingDir: "{app}"

[InstallDelete]
; Display-name migration (Label Printer Agent / Flow Print -> Flow Printer): remove only the OLD Start-menu folder and desktop icon of
; this same AppId, so an upgrade leaves exactly one set of shortcuts. Never touches the data directory or the Run value.
Type: filesandordirs; Name: "{autoprograms}\Label Printer Agent (experimental)"
Type: filesandordirs; Name: "{autoprograms}\Flow Print (experimental)"
Type: filesandordirs; Name: "{autoprograms}\Flow Print"
Type: files; Name: "{autodesktop}\Label Printer Agent.lnk"
Type: files; Name: "{autodesktop}\Flow Print.lnk"

[Registry]
; Autostart is an explicit installer choice (checked by default). It is written only on a FRESH install, so an
; upgrade never re-enables something the user switched off in the control window.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "LabelPrinterAgent"; ValueData: """{app}\LabelPrinterAgentBg.exe"" --background"; Flags: uninsdeletevalue; Tasks: autostart; Check: FreshInstall

[Run]
; Opens the control window after an interactive install. Silent installs never start anything.
Filename: "{app}\LabelPrinterAgentBg.exe"; Description: "Open Flow Printer now"; Flags: postinstall nowait skipifsilent

; Self-update (started by the program with /UPDATE=1 after the user pressed "install"): open the window again so
; the person who was watching it sees the new version. A normal silent install never starts anything.
Filename: "{app}\LabelPrinterAgentBg.exe"; Flags: nowait; Check: IsSelfUpdate

; Installing never pairs, selects a printer or prints. The program stays idle until the user does both.

[UninstallDelete]
; Program files only. The data directory (%LOCALAPPDATA%\LabelPrinterAgent) is handled in code below.

[Code]
const
  DataSubDir = 'LabelPrinterAgent';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RunValue = 'LabelPrinterAgent';

var
  WasInstalled: Boolean;
  UnresolvedJobs: Boolean;

function FreshInstall(): Boolean;
begin
  Result := not WasInstalled;
end;

function InitializeSetup(): Boolean;
begin
  WasInstalled := FileExists(ExpandConstant('{localappdata}\Programs\LabelPrinterAgent\LabelPrinterAgent.exe'));
  Result := True;
end;

function IsSelfUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:UPDATE|0}') = '1';
end;

function AgentExe(): String;
begin
  Result := ExpandConstant('{app}\LabelPrinterAgent.exe');
end;

{ Asks a running agent to finish its current call and stop, so files can be replaced and no submission is cut. }
function StopAgent(): Boolean;
var
  Code: Integer;
begin
  Result := True;
  if FileExists(AgentExe()) then
  begin
    if not Exec(AgentExe(), 'stop --wait 45', '', SW_HIDE, ewWaitUntilTerminated, Code) then Code := 0;
    Result := (Code = 0);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not StopAgent() then
    Result := 'Flow Print is still running and did not stop. Run "LabelPrinterAgent.exe stop" and try again.';
end;

function InitializeUninstall(): Boolean;
var
  Code: Integer;
begin
  Result := StopAgent();
  if not Result then
    MsgBox('Flow Print is still running. Stop it first (LabelPrinterAgent.exe stop).', mbError, MB_OK);
  { Asked while the program still exists: exit code 10 = jobs or acknowledgements are still unresolved (or unreadable). }
  UnresolvedJobs := False;
  if Result and FileExists(AgentExe()) then
    if Exec(AgentExe(), 'unresolved', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      UnresolvedJobs := (Code <> 0);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
    { The autostart entry points at a file that is about to disappear. }
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, RunValue);

  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\') + DataSubDir;
    if DirExists(DataDir) then
    begin
      { Silent uninstall never deletes data. Interactive uninstall asks, with "No" as the default. }
      if (not UninstallSilent()) and
         (MsgBox('Also delete the agent''s data?' + #13#10 + #13#10 +
                 DataDir + #13#10 + #13#10 +
                 'It holds the job journal (the record of what was sent to the printer), the pairing credential and settings.' + #13#10 +
                 'Without the journal the agent cannot tell which jobs were already submitted.' + #13#10 + #13#10 +
                 'Choose No to keep it (recommended).', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES) and
         ((not UnresolvedJobs) or
          (MsgBox('WARNING: some print jobs are NOT resolved (waiting, sent to the print queue without proof, or of unknown outcome),' + #13#10 +
                  'or results are still owed to the ERP.' + #13#10 + #13#10 +
                  'If you delete the journal, a later installation cannot tell which labels were already printed,' + #13#10 +
                  'and the ERP may need an operator decision for each of them.' + #13#10 + #13#10 +
                  'Delete the data anyway?', mbError, MB_YESNO or MB_DEFBUTTON2) = IDYES)) then
        DelTree(DataDir, True, True, True);
    end;
  end;
end;
