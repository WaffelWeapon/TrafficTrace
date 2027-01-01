; TrafficTrace Windows-Setup-Installer (Inno Setup 6)
#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish\TrafficTrace"
#endif
#ifndef OutputDir
  #define OutputDir "..\publish"
#endif

[Setup]
AppId={{C7A41E29-6B85-4F3C-9D14-5E2B8C7A1F30}
AppName=TrafficTrace
AppVersion={#AppVersion}
AppVerName=TrafficTrace {#AppVersion}
AppPublisher=Waffel_Weapon
DefaultDirName={autopf}\TrafficTrace
DefaultGroupName=TrafficTrace
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
DisableProgramGroupPage=yes
SetupIconFile=..\Resources\app.ico
UninstallDisplayIcon={app}\TrafficTrace.exe
UninstallDisplayName=TrafficTrace
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
OutputDir={#OutputDir}
OutputBaseFilename=TrafficTrace-Setup-v{#AppVersion}-win-x64

[Languages]
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "autostart"; Description: "Mit Windows automatisch starten (stiller Hintergrund-Autostart mit ETW-Rechten)"; GroupDescription: "Startoptionen:"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\TrafficTrace"; Filename: "{app}\TrafficTrace.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\TrafficTrace"; Filename: "{app}\TrafficTrace.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\TrafficTrace.exe"; Parameters: "--enable-autostart"; WorkingDir: "{app}"; Tasks: autostart; Flags: runhidden waituntilterminated
Filename: "{app}\TrafficTrace.exe"; Parameters: "--replace"; Description: "TrafficTrace jetzt starten"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\TrafficTrace.exe"; Parameters: "--uninstall-cleanup"; WorkingDir: "{app}"; Flags: runhidden waituntilterminated; RunOnceId: "CleanupTrafficTrace"

[UninstallDelete]
Type: files; Name: "{app}\installed.mode"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  // Laufende TrafficTrace-Instanz sauber beenden, damit SQLite vor einem Update das WAL-Journal flusht
  Exec(ExpandConstant('{sys}\curl.exe'), '-s -X POST -H "X-TrafficTrace: 1" --max-time 2 http://127.0.0.1:5180/api/shutdown', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(600);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM TrafficTrace.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(300);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // Markierungsdatei trennt bei installierten Builds die SQLite-Historie sauber nach %LocalAppData%\TrafficTrace\storage
  if CurStep = ssPostInstall then
  begin
    SaveStringToFile(ExpandConstant('{app}\installed.mode'), '1', False);
  end;
end;