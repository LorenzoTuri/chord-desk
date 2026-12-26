; ChordDesk per-user x64 installer (Inno Setup)
; Build via packaging/windows/Build-Installer.ps1 — the payload is a fresh
; self-contained win-x64 publish; this script never acquires dependencies.

#ifndef PublishDir
  #error PublishDir must be defined (ISCC /DPublishDir=...)
#endif
#ifndef AppVersion
  #error AppVersion must be defined (ISCC /DAppVersion=...)
#endif
#ifndef OutputDir
  #error OutputDir must be defined (ISCC /DOutputDir=...)
#endif

[Setup]
; stable AppId — upgrades install over previous versions
AppId={{12FA489D-4E51-4C01-8A3A-DB042903DB17}
AppName=ChordDesk
AppVersion={#AppVersion}
AppPublisher=ChordDesk
DefaultDirName={localappdata}\Programs\ChordDesk
DefaultGroupName=ChordDesk
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=ChordDesk-Setup-{#AppVersion}-win-x64
Compression=lzma2
SolidCompression=yes
UninstallDisplayIcon={app}\ChordDesk.App.exe
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked

[Files]
; payload: the fresh publish — never a reused folder. Data* and the marker
; are excluded so a portable build can never be packaged by accident; the
; marker is then installed explicitly.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "\Data*,\chorddesk.installed"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "chorddesk.installed"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\ChordDesk"; Filename: "{app}\ChordDesk.App.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\ChordDesk"; Filename: "{app}\ChordDesk.App.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
// WebView2 runtime is a prerequisite we check, not install — the official
// evergreen installer must come from Microsoft, never bundled or fetched here.
function WebView2Installed(): Boolean;
var
  Pv: string;
begin
  Result := RegQueryStringValue(HKCU,
      'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
      'pv', Pv) and (Pv <> '') and (Pv <> '0.0.0.0');
  if not Result then
    Result := RegQueryStringValue(HKLM32,
        'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
        'pv', Pv) and (Pv <> '') and (Pv <> '0.0.0.0');
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if not WebView2Installed() then
  begin
    SuppressibleMsgBox(
      'ChordDesk requires the Microsoft Edge WebView2 Runtime, which was not found.' + #13#10#13#10 +
      'Install the free Evergreen Standalone Installer from Microsoft:' + #13#10 +
      'https://developer.microsoft.com/microsoft-edge/webview2/' + #13#10#13#10 +
      'Then run this setup again.',
      mbError, MB_OK, IDOK);
    Result := False;
  end;
end;
