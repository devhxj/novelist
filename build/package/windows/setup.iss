#define MyAppName "Novelist"
#define MyAppVersion GetEnv("VERSION")
#if MyAppVersion == ""
  #undef MyAppVersion
  #define MyAppVersion "dev"
#endif
#define MyAppExeName "novelist.exe"
#ifndef PublishDir
  #define PublishDir "..\..\bin\novelist"
#endif

[Setup]
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher=Novelist
DefaultDirName={code:GetDefaultDir}
DefaultGroupName={#MyAppName}
OutputDir=..\..\dist
OutputBaseFilename=novelist-v{#MyAppVersion}-windows-amd64
Compression=lzma2/ultra
SolidCompression=yes
UninstallDisplayName={#MyAppName}
ArchitecturesInstallIn64BitMode=x64compatible
DirExistsWarning=no

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Tasks]
Name: "desktopicon"; Description: "为所有用户创建桌面快捷方式"; GroupDescription: "快捷方式:"; Flags: checkedonce

[Icons]
Name: "{autoprograms}\{#MyAppName}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--desktop"
Name: "{autoprograms}\{#MyAppName}卸载 Novelist"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Parameters: "--desktop"; Tasks: desktopicon

[Code]
function GetDefaultDir(Param: string): string;
begin
  if DirExists('D:\') then Result := 'D:\Novelist'
  else if DirExists('E:\') then Result := 'E:\Novelist'
  else Result := 'C:\Novelist';
end;
