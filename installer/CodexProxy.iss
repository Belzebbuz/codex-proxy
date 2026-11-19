#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif
#ifndef ReleaseDir
  #define ReleaseDir "..\artifacts\release"
#endif

[Setup]
AppId={{8901E967-E6C6-4FA6-B243-8B016A2BA9F6}
AppName=Codex Proxy
AppVersion={#AppVersion}
AppPublisher=Belzebbuz
AppPublisherURL=https://github.com/Belzebbuz/codex-proxy
AppSupportURL=https://github.com/Belzebbuz/codex-proxy/issues
AppUpdatesURL=https://github.com/Belzebbuz/codex-proxy/releases
DefaultDirName={localappdata}\Programs\Codex Proxy
DefaultGroupName=Codex Proxy
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#ReleaseDir}
OutputBaseFilename=CodexProxy-{#AppVersion}-win-x64-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\CodexProxy.exe
CloseApplications=yes
RestartApplications=no
VersionInfoVersion={#AppVersion}.0

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Codex Proxy"; Filename: "{app}\CodexProxy.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\Codex Proxy"; Filename: "{app}\CodexProxy.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\CodexProxy.exe"; Description: "{cm:LaunchProgram,Codex Proxy}"; Flags: nowait postinstall skipifsilent

; User settings in LocalAppData\CodexProxy are preserved on uninstall.
