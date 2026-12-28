#define MyAppName "CutFlow MES"
#define MyAppVersion "1.0.11"
#define MyAppPublisher "Dvulik-en"
#define MyAppURL "https://github.com/Dvulik-en/PDMsystem"
#define MyAppExeName "BKMsystem.exe"
#define MyReleaseDir "D:\BKMsystem\bin\Release\net10.0-windows\win-x64"

[Setup]
AppId={{C22A0CBF-F007-409A-A9D6-3DED03E7B66C}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=D:\BKMsystem\Output
OutputBaseFilename=CutFlowMES_Setup_v1.0.11
SetupIconFile=D:\BKMsystem\Assets\app-logo.ico
SolidCompression=yes
Compression=lzma2
WizardStyle=modern dynamic

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#MyReleaseDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
