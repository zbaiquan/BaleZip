; BaleZip Inno Setup 6 installer script
; Built in GitHub Actions on tag push (v*). Pure ASCII + CRLF.

#define MyAppName "BaleZip"
#define MyAppId "{{14F4B645-FE7E-4384-B6E8-85E95EC079FB}"
#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#define MyAppPublisher "BaleZip"
#define MyAppURL "https://github.com/zbaiquan/BaleZip"
#define PublishDir "..\publish"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=BaleZip-{#MyAppVersion}-Setup
SetupIconFile=BaleZip.ico
UninstallDisplayIcon={app}\Assets\BaleZip.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE-7zip.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE-SevenZipSharp.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\BaleZip.exe"; IconFilename: "{app}\Assets\BaleZip.ico"; Comment: "BaleZip - clean, ad-free archive tool"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\BaleZip.exe"; IconFilename: "{app}\Assets\BaleZip.ico"; Tasks: desktopicon
Name: "{autoprograms}\Uninstall BaleZip"; Filename: "{app}\BaleZip.exe"; Parameters: "--uninstall"; IconFilename: "{app}\Assets\BaleZip.ico"; Comment: "Remove BaleZip cleanly"

[Registry]
; Classic Windows 11 context menu ("Show more options"): our IExplorerCommand COM server.
; HKA resolves to HKCU for per-user installs and HKLM for all-users installs.
; Inno removes all keys marked uninsdeletekey on uninstall, so this is fully reversible.
Root: HKA; Subkey: "Software\Classes\CLSID\{{D72168A8-2870-49C3-B201-1A0679FD53D6}"; ValueType: string; ValueName: ""; ValueData: "BaleZip Shell Extension"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\CLSID\{{D72168A8-2870-49C3-B201-1A0679FD53D6}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\BaleZipShell.dll"
Root: HKA; Subkey: "Software\Classes\CLSID\{{D72168A8-2870-49C3-B201-1A0679FD53D6}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"
; Files and folders: a static verb that hands the menu over to the COM command above.
Root: HKA; Subkey: "Software\Classes\*\shell\BaleZip"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D6}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Directory\shell\BaleZip"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D6}"; Flags: uninsdeletekey
