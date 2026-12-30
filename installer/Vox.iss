; Inno Setup script for Vox. Build (from the repo root, after the self-contained publish to release\app):
;   dotnet publish src/Vox.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o release/app
;   ISCC.exe /DMyAppVersion=0.1.0 installer\Vox.iss
; Installs per user (no administrator rights needed).

#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif
#define MyAppName "Vox"
#define MyAppExe "Vox.exe"

[Setup]
AppId={{6F1C2B7A-4D3E-4F5A-9B8C-0A1D2E3F4B5C}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher=123dutchman
AppPublisherURL=https://github.com/123dutchman/Vox
AppSupportURL=https://github.com/123dutchman/Vox/issues
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=..\release
OutputBaseFilename=Vox-{#MyAppVersion}-setup
SetupIconFile=..\src\Vox.App\Vox.ico
UninstallDisplayIcon={app}\{#MyAppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "dutch"; MessagesFile: "compiler:Languages\Dutch.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\release\app\{#MyAppExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; Tasks: desktopicon

; Vox itself switches starting with Windows on and off; uninstalling removes it.
[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Vox"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\{#MyAppExe}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent
; An update started from Vox itself (Instellingen > Updates) runs without questions and brings Vox back.
Filename: "{app}\{#MyAppExe}"; Flags: nowait; Check: FromVox

; Settings, memory and logs in %APPDATA%\Vox and %LOCALAPPDATA%\Vox stay after uninstalling.

[Code]
const
  VoxMutex = 'Local\Vox.SingleInstance'; // held by Vox while it runs (App.xaml.cs)
var
  Updated: Boolean;

function FromVox: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:VOXUPDATE|0}') = '1');
end;

// Vox starts this installer and then closes, which can take a few seconds: its file cannot be replaced before that.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Tries: Integer;
begin
  Result := '';
  if not FromVox then exit;
  Tries := 0;
  while CheckForMutexes(VoxMutex) and (Tries < 120) do
  begin
    Sleep(250);
    Tries := Tries + 1;
  end;
  Sleep(1000);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then Updated := True;
end;

// An update that did not work out leaves the old Vox in place: say so and start it again.
procedure DeinitializeSetup;
var
  Code: Integer;
begin
  if Updated or not FromVox then exit;
  MsgBox('Het bijwerken van Vox is niet gelukt. Je huidige versie start weer; probeer het later opnieuw via Instellingen > Updates.', mbError, MB_OK);
  Exec(AddBackslash(WizardDirValue) + '{#MyAppExe}', '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;
