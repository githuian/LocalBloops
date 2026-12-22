; Inno Setup script for LocalBloops. Build with installer\build-installer.ps1, which publishes the
; app and passes /DAppVersion and /DPublishDir. Per-user install: no admin rights needed.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

#define AppName "LocalBloops"
#define AppExe "LocalBloops.exe"

[Setup]
; Keep AppId fixed forever: it's how upgrades find the existing install.
AppId={{CD121C75-AD40-4F2C-83FF-19485F7CCF62}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=githuian
AppPublisherURL=https://github.com/githuian/LocalBloops
AppSupportURL=https://github.com/githuian/LocalBloops/issues
AppUpdatesURL=https://github.com/githuian/LocalBloops/releases
DefaultDirName={localappdata}\Programs\{#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutputDir}
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\src\LocalBloops\Assets\LocalBloops.ico
UninstallDisplayName={#AppName}
; Close a running LocalBloops (it lives in the tray) before replacing its files.
CloseApplications=force
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked
Name: "startup"; Description: "Start LocalBloops with &Windows"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Same Run value the app's own "Start with Windows" tray option uses, so the two stay in sync.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"""; Tasks: startup

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
; The app's "Install update" runs this installer with /SILENT /RELAUNCH and exits; start the new version.
Filename: "{app}\{#AppExe}"; Flags: nowait; Check: RelaunchAfterSilentUpdate

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im {#AppExe}"; Flags: runhidden; RunOnceId: "StopLocalBloops"

[Code]
{ Settings live outside the install folder, in %LocalAppData%\LocalBloops (the same folder the app
  uses), so installs and upgrades never touch them unless the user asks:
  - Install/upgrade: an "Existing settings" page (only when there are settings) with "keep" ticked
    by default. Anything not kept is moved to a backup folder, never deleted.
    Silent installs keep everything unless /RESETSETTINGS or /RESETLAPS is passed.
  - Uninstall: asks whether to delete settings and laps too (default No).
    Silent uninstalls keep them unless /DELETESETTINGS is passed. }

var
  KeepPage: TInputOptionWizardPage;

function DataDir(): String;
begin
  Result := ExpandConstant('{localappdata}\{#AppName}');
end;

function SettingsExist(): Boolean;
begin
  Result := FileExists(DataDir() + '\settings.json') or FileExists(DataDir() + '\settings.json.bak');
end;

function LapsExist(): Boolean;
var
  FindRec: TFindRec;
begin
  Result := FindFirst(DataDir() + '\laps\*.json', FindRec);
  if Result then
    FindClose(FindRec);
end;

function HasSwitch(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/' + Name) = 0 then
      Result := True;
end;

function RelaunchAfterSilentUpdate(): Boolean;
begin
  Result := WizardSilent() and HasSwitch('RELAUNCH');
end;

procedure InitializeWizard();
begin
  KeepPage := CreateInputOptionPage(wpSelectTasks,
    'Existing settings',
    'LocalBloops found settings from an earlier install.',
    'Choose what to keep. Anything you untick is moved to a backup folder in ' + DataDir() +
    ', not deleted.',
    False, False);
  KeepPage.Add('Keep my settings (overlay position and size per car, display options, Garage 61 links)');
  KeepPage.Add('Keep my saved personal-best laps');
  KeepPage.Values[0] := True;
  KeepPage.Values[1] := True;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = KeepPage.ID) and not SettingsExist() and not LapsExist();
end;

function KeepSettings(): Boolean;
begin
  if WizardSilent() then
    Result := not HasSwitch('RESETSETTINGS')
  else
    Result := KeepPage.Values[0];
end;

function KeepLaps(): Boolean;
begin
  if WizardSilent() then
    Result := not HasSwitch('RESETLAPS')
  else
    Result := KeepPage.Values[1];
end;

procedure MoveToBackup(const Source, BackupDir, Name: String);
begin
  ForceDirectories(BackupDir);
  if RenameFile(Source, BackupDir + '\' + Name) then
    Log('Moved ' + Source + ' to ' + BackupDir)
  else
    Log('Could not move ' + Source + ' to ' + BackupDir);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  BackupDir: String;
begin
  { ssInstall runs after a running LocalBloops has been closed, so it can't save over the reset. }
  if CurStep <> ssInstall then
    Exit;
  BackupDir := DataDir() + '\backup-' + GetDateTimeString('yyyymmdd-hhnnss', #0, #0);
  if SettingsExist() and not KeepSettings() then
  begin
    { The app falls back to its own backup when settings.json is missing, so move both. }
    if FileExists(DataDir() + '\settings.json') then
      MoveToBackup(DataDir() + '\settings.json', BackupDir, 'settings.json');
    if FileExists(DataDir() + '\settings.json.bak') then
      MoveToBackup(DataDir() + '\settings.json.bak', BackupDir, 'settings.json.bak');
  end;
  if LapsExist() and not KeepLaps() then
    MoveToBackup(DataDir() + '\laps', BackupDir, 'laps');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DeleteData: Boolean;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;

  { The startup entry may have been added from the tray menu rather than by this installer. }
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#AppName}');

  if not DirExists(DataDir()) then
    Exit;
  if UninstallSilent() then
    DeleteData := HasSwitch('DELETESETTINGS')
  else
    DeleteData := MsgBox('Also delete your LocalBloops settings and saved laps?' + #13#10#13#10 +
      DataDir() + #13#10#13#10 +
      'Choose No to keep them for a later reinstall.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  if DeleteData then
  begin
    if DelTree(DataDir(), True, True, True) then
      Log('Deleted ' + DataDir())
    else
      Log('Could not fully delete ' + DataDir());
  end;
end;
