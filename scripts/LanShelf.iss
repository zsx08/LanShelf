[Setup]
AppId=LanShelf.Desktop.x64
AppName=LanShelf
AppVersion=1.0.0
AppPublisher=LanShelf
DefaultDirName={localappdata}\Programs\LanShelf
DefaultGroupName=LanShelf
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=..\dist\windows
OutputBaseFilename=LanShelf-Setup-x64
WizardStyle=modern
UninstallDisplayIcon={app}\LanShelf.Windows.exe
Compression=lzma2/fast
SolidCompression=yes
CloseApplications=no
RestartApplications=no
SetupLogging=no

[Languages]
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked
Name: "startup"; Description: "{cm:AutoStart}"

[CustomMessages]
zh.AutoStart=登录 Windows 时自动启动 LanShelf
en.AutoStart=Start LanShelf at sign-in

[Files]
Source: "..\apps\windows\build\payload\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{group}\LanShelf"; Filename: "{app}\LanShelf.Windows.exe"
Name: "{userdesktop}\LanShelf"; Filename: "{app}\LanShelf.Windows.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "LanShelf"; ValueData: """{app}\LanShelf.Windows.exe"" --startup"; Tasks: startup; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "LanShelf"; Tasks: not startup; Flags: deletevalue

[Run]
Filename: "{app}\LanShelf.Windows.exe"; Description: "{cm:LaunchProgram,LanShelf}"; Flags: postinstall nowait skipifsilent
