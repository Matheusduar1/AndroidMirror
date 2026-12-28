; Compilado por release.ps1, que define AppVersion.
#ifndef AppVersion
  #error Use release.ps1 para gerar o instalador
#endif

[Setup]
AppId={{1B853B92-65D3-4659-80FA-4DC8A273A7E2}
AppName=PulseMirror
AppVersion={#AppVersion}
AppPublisher=Matheus Duarte
AppPublisherURL=https://github.com/Matheusduar1/AndroidMirror
AppSupportURL=https://github.com/Matheusduar1/AndroidMirror/issues
AppUpdatesURL=https://github.com/Matheusduar1/AndroidMirror/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\PulseMirror
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
AppMutex=PulseMirror.SingleInstance
OutputDir=..\dist
OutputBaseFilename=PulseMirror-Setup-{#AppVersion}
SetupIconFile=..\pc-client\app.ico
UninstallDisplayIcon={app}\AndroidMirror.exe
UninstallDisplayName=PulseMirror
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
ptbr.InstallingWebView2=Instalando o Microsoft Edge WebView2...
en.InstallingWebView2=Installing Microsoft Edge WebView2...

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\dist\PulseMirror\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "..\dist\cache\MicrosoftEdgeWebview2Setup.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: not IsWebView2Installed

[Icons]
Name: "{autoprograms}\PulseMirror"; Filename: "{app}\AndroidMirror.exe"
Name: "{autodesktop}\PulseMirror"; Filename: "{app}\AndroidMirror.exe"; Tasks: desktopicon

[Run]
Filename: "{tmp}\MicrosoftEdgeWebview2Setup.exe"; Parameters: "/silent /install"; StatusMsg: "{cm:InstallingWebView2}"; Check: not IsWebView2Installed
Filename: "{app}\AndroidMirror.exe"; Description: "{cm:LaunchProgram,PulseMirror}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\AndroidMirror"

[Code]
const
  WebView2Key = 'Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

function HasVersion(RootKey: Integer; const Key: String): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(RootKey, Key, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0');
end;

function IsWebView2Installed: Boolean;
begin
  Result := HasVersion(HKLM32, 'SOFTWARE\' + WebView2Key) or HasVersion(HKCU, 'Software\' + WebView2Key);
end;

// O servidor ADB pode continuar rodando em segundo plano e travar o adb.exe instalado.
procedure StopBundledAdb;
var
  Adb: String;
  ResultCode: Integer;
begin
  Adb := ExpandConstant('{app}\platform-tools\adb.exe');
  if FileExists(Adb) then
  begin
    Exec(Adb, 'kill-server', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(500);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopBundledAdb;
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    StopBundledAdb;
end;
