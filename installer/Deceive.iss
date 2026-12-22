; Inno Setup script for Deceive.
; Build Release first (dotnet build Deceive.sln -c Release), then compile with:
;   iscc installer\Deceive.iss
; The installer is written to installer\Output\.

#define AppName "Deceive"
#define AppExe "Deceive.exe"
#define BuildDir "..\Deceive\bin\Release\net472"
#define AppVersion GetVersionNumbersString(BuildDir + "\" + AppExe)

[Setup]
AppId={{8C6B8E43-5D2F-4F2B-9E2A-4B0D6A1C7E11}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Deceive
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputBaseFilename=DeceiveSetup-{#AppVersion}
SetupIconFile=..\Deceive\Resources\deceive.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
LicenseFile=..\LICENSE
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#BuildDir}\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#BuildDir}\{#AppExe}.config"; DestDir: "{app}"; Flags: ignoreversion
Source: "HOW-TO-USE.txt"; DestDir: "{app}"; Flags: ignoreversion isreadme

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autoprograms}\{#AppName} - How to Use"; Filename: "{app}\HOW-TO-USE.txt"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\HOW-TO-USE.txt"; Description: "Open the how-to-use guide"; Flags: shellexec postinstall skipifsilent unchecked
