; Inno Setup Script for SARE Smart Kiosk (Windows x64)
; Compiled automatically by .github/workflows/kiosk-release.yml

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef BuildOutputDir
  #define BuildOutputDir "..\..\build\windows\x64\runner\Release"
#endif

#ifndef IconPath
  #define IconPath "..\..\windows\runner\resources\app_icon.ico"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\dist"
#endif

#ifndef OutputBaseFilename
  #define OutputBaseFilename "sare_kiosk-windows-x64-setup"
#endif

#define MyAppName "SARE Smart Kiosk"
#define MyAppPublisher "SARE Graduation Team"
#define MyAppExeName "sare_kiosk.exe"

[Setup]
AppId={{7E8E6A4C-2B6E-4D1C-9B2A-61D4F0A3D8E1}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\SARE Smart Kiosk
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile={#IconPath}
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#BuildOutputDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
