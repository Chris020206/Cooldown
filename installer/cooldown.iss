; Installs the desktop app and the Windows service that enforces locks.
; Build with installer\build.ps1, which publishes both and passes the defines.

#ifndef AppVersion
  #error Run installer\build.ps1 instead of compiling this file directly.
#endif

#define ServiceName "CooldownService"

[Setup]
; Never change AppId: Windows uses it to recognize upgrades.
AppId={{6E0B3C52-6B0F-4B0B-9B5C-3C1D5B0E7A41}
AppName=Cooldown.gg
AppVersion={#AppVersion}
AppPublisher=Cooldown.gg
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\Cooldown
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
SetupIconFile=..\src\Cooldown.Desktop\Assets\cooldown.ico
UninstallDisplayIcon={app}\Cooldown.Desktop.exe
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
; The code below stops the app and the service itself.
CloseApplications=no
OutputDir=output
OutputBaseFilename=CooldownSetup-{#AppVersion}

[Files]
Source: "publish\desktop\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "publish\service\*"; DestDir: "{app}\service"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\Cooldown.gg"; Filename: "{app}\Cooldown.Desktop.exe"

[Registry]
; Written by the app's "Start with Windows" setting.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "Cooldown.gg"; ValueType: none; Flags: uninsdeletevalue

[Run]
Filename: "{app}\Cooldown.Desktop.exe"; Description: "Open Cooldown.gg"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
function RunHidden(const FileName, Params: String): Integer;
begin
  if not Exec(ExpandConstant('{sys}\' + FileName), Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
end;

procedure StopEverything;
begin
  RunHidden('taskkill.exe', '/F /IM Cooldown.Desktop.exe');
  { net stop waits until the service has stopped; it fails harmlessly when there is no service. }
  RunHidden('net.exe', 'stop {#ServiceName}');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopEverything;
  Result := '';
end;

{ Only the service and administrators may read or change the saved lock and the unlock reasons. }
procedure ProtectData;
var
  Dir: String;
begin
  Dir := ExpandConstant('{commonappdata}\CooldownGG');
  ForceDirectories(Dir);
  RunHidden('icacls.exe', '"' + Dir + '" /setowner *S-1-5-32-544 /T /C /Q');
  if RunHidden('icacls.exe', '"' + Dir + '" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F /Q') <> 0 then
    RaiseException('Could not protect the Cooldown data folder.');
  RunHidden('icacls.exe', '"' + Dir + '\*" /reset /T /C /Q');
end;

procedure InstallService;
var
  Params: String;
begin
  Params := '{#ServiceName} binPath= "\"' + ExpandConstant('{app}\service\Cooldown.Service.exe') + '\"" start= auto DisplayName= "Cooldown Service"';
  if RunHidden('sc.exe', 'create ' + Params) <> 0 then
    if RunHidden('sc.exe', 'config ' + Params) <> 0 then
      RaiseException('Could not register the Cooldown service.');

  RunHidden('sc.exe', 'description {#ServiceName} "Closes blocked apps while a Cooldown lock is active."');
  RunHidden('sc.exe', 'failure {#ServiceName} reset= 86400 actions= restart/2000/restart/5000/restart/10000');
  if RunHidden('sc.exe', 'start {#ServiceName}') <> 0 then
    RaiseException('Could not start the Cooldown service.');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    ProtectData;
    InstallService;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopEverything;
    RunHidden('sc.exe', 'delete {#ServiceName}');
  end;
end;
