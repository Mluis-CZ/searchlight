; AppId never changes, so installs of earlier versions (released as "BFI Search" / BFISearch.App.exe)
; are upgraded in place: see [InstallDelete] and CurStepChanged.
#define AppName "Searchlight"
#define AppPublisher "Maykol Alberto Luis Nunez"
#define AppPublisherURL "https://github.com/Mluis-CZ"
#define AppExeName "Searchlight.App.exe"
#define SourceDir SourcePath + "..\artifacts\publish\win-x64"
; Version comes from <Version> in Searchlight.App.csproj via the published exe
#define AppVersion GetStringFileInfo(SourceDir + "\" + AppExeName, "ProductVersion")

[Setup]
AppId={{3B7F1E2A-9C4D-4E6F-8A2B-5D1C9E7F4A6B}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppPublisherURL}
AppCopyright=Copyright (C) 2026 {#AppPublisher}
AppVerName={#AppName} {#AppVersion}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
UsePreviousGroup=no
OutputDir={#SourcePath}..\dist
OutputBaseFilename=Searchlight-v{#AppVersion}-Setup
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=lowest
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\Assets\Searchlight.ico
SetupIconFile={#SourceDir}\Assets\Searchlight.ico
WizardStyle=modern
DisableProgramGroupPage=yes
; The app hides to the tray and cancels window close, so Restart Manager alone can't stop it:
; [Code] InitializeSetup/InitializeUninstall end it first. AppMutex = SingleInstanceService's
; Local\ mutex (an unprefixed name opens in the same session's Local namespace).
AppMutex=Searchlight_SingleInstance_Mutex_v4,BFISearch_SingleInstance_Mutex_v4
CloseApplications=force
RestartApplications=yes
; Publisher metadata on Setup.exe (AV heuristics treat anonymous unsigned installers more harshly)
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup
VersionInfoCopyright=Copyright (C) 2026 {#AppPublisher}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional icons:"; Flags: unchecked
Name: "startupicon"; Description: "Launch at Windows &startup"; GroupDescription: "Additional options:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Optional IT defaults (see installer\company.sample.json); only shipped when installer\company.json exists
Source: "{#SourcePath}company.json"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
; AppUserModelID matches ToastNotifier.AppUserModelId so notifications are attributed to this shortcut
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; AppUserModelID: "Searchlight.Desktop"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Searchlight"; ValueData: """{app}\{#AppExeName}"" --background"; Flags: uninsdeletevalue; Tasks: startupicon

[InstallDelete]
; Earlier versions were released as "BFI Search" (BFISearch.App.exe): remove their files and shortcuts
Type: files; Name: "{app}\BFISearch.*"
Type: files; Name: "{app}\Assets\BFISearch*.ico"
Type: filesandordirs; Name: "{autoprograms}\BFI Search"
Type: files; Name: "{autodesktop}\BFI Search.lnk"
Type: files; Name: "{autoprograms}\BFI Search.lnk"

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
; Silent installs (scripts\install.ps1, IT rollout): bring the app back if setup had to stop it
Filename: "{app}\{#AppExeName}"; Parameters: "--background"; Flags: nowait skipifnotsilent; Check: WasAppRunning

[Code]
const
  { Current and former single-instance mutex (comma-separated list) }
  AppMutexName = 'Searchlight_SingleInstance_Mutex_v4,BFISearch_SingleInstance_Mutex_v4';

var
  AppWasRunning: Boolean;

function WasAppRunning: Boolean;
begin
  Result := AppWasRunning;
end;

{ No /FI "USERNAME eq ..." filter: it makes taskkill query every process owner (~45 s). Setup
  runs unelevated (PrivilegesRequired=lowest), so it can only end this user's processes anyway.
  Ends this user's running Searchlight (it ignores WM_CLOSE and lives in the tray) and waits
  until its single-instance mutex is gone, so files can be replaced without an error dialog. }
procedure StopRunningApp;
var
  ResultCode, Waited: Integer;
begin
  { The in-app updater starts Setup and then exits by itself: give it a few seconds first }
  Waited := 0;
  while CheckForMutexes(AppMutexName) and (Waited < 5000) do
  begin
    Sleep(250);
    Waited := Waited + 250;
  end;
  if not CheckForMutexes(AppMutexName) then
    exit;
  Log('Searchlight is running; stopping it before install/uninstall.');
  { No /T: Setup itself may be a child of the app (in-app update); WebView2 children exit with their host }
  Exec(ExpandConstant('{sys}\taskkill.exe'),
    '/F /IM {#AppExeName} /IM BFISearch.App.exe',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Log(Format('taskkill exit code %d', [ResultCode]));
  Waited := 0;
  while CheckForMutexes(AppMutexName) and (Waited < 10000) do
  begin
    Sleep(200);
    Waited := Waited + 200;
  end;
  { Give the OS a moment to release file handles of the ended process tree }
  Sleep(500);
end;

function InitializeSetup: Boolean;
begin
  AppWasRunning := CheckForMutexes(AppMutexName);
  StopRunningApp;
  Result := True;
end;

{ Start-with-Windows entry of an earlier version: point it at the new exe under the new name }
procedure CurStepChanged(CurStep: TSetupStep);
var
  OldValue: String;
begin
  if (CurStep = ssPostInstall) and
     RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'BFISearch', OldValue) then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'BFISearch');
    RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Searchlight',
      '"' + ExpandConstant('{app}\{#AppExeName}') + '" --background');
  end;
end;

function InitializeUninstall: Boolean;
begin
  StopRunningApp;
  Result := True;
end;
