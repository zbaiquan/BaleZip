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
ChangesAssociations=yes
; The shell extension DLL is loaded by explorer.exe, so Restart Manager always
; reports "Windows Explorer" as the app holding the files to be updated.
; Letting it terminate explorer crashes the desktop. Disable the automatic
; close/restart entirely and use restartreplace for any locked file instead.
CloseApplications=no
RestartApplications=no
; Main window holds this mutex while running; installer then asks the user to
; close BaleZip explicitly instead of guessing which processes to kill.
AppMutex=BaleZip.SingleInstance

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; restartreplace: if a file (typically BaleZipShell.dll held by explorer) is
; still in use, queue it for replacement on the next reboot instead of
; terminating the process that holds it. Installation never fails or kills the shell.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs restartreplace
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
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
; Second CLSID: the same DLL, but its class factory returns the single "--open"
; IExplorerCommand (id 6). Used by the top-level "Open with BaleZip" verb below.
Root: HKA; Subkey: "Software\Classes\CLSID\{{D72168A8-2870-49C3-B201-1A0679FD53D7}"; ValueType: string; ValueName: ""; ValueData: "BaleZip Open Verb"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\CLSID\{{D72168A8-2870-49C3-B201-1A0679FD53D7}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\BaleZipShell.dll"
Root: HKA; Subkey: "Software\Classes\CLSID\{{D72168A8-2870-49C3-B201-1A0679FD53D7}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"
; Files and folders: a static verb that hands the menu over to the COM command above.
Root: HKA; Subkey: "Software\Classes\*\shell\BaleZip"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D6}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Directory\shell\BaleZip"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D6}"; Flags: uninsdeletekey

; File associations: declare capabilities only, never write UserChoice.
; Windows 8+ protects the per-user default with UserChoice hashes, so the user
; must pick BaleZip in system settings. These keys only make us a candidate.
; RegisteredApplications is a shared key: remove ONLY our own value on uninstall.
Root: HKA; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "BaleZip"; ValueData: "Software\BaleZip\Capabilities"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\BaleZip\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "BaleZip - clean, ad-free Windows archive tool"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities\FileAssociations"; ValueType: string; ValueName: ".zip"; ValueData: "BaleZip.Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities\FileAssociations"; ValueType: string; ValueName: ".7z"; ValueData: "BaleZip.Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities\FileAssociations"; ValueType: string; ValueName: ".tar"; ValueData: "BaleZip.Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities\FileAssociations"; ValueType: string; ValueName: ".gz"; ValueData: "BaleZip.Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities\FileAssociations"; ValueType: string; ValueName: ".xz"; ValueData: "BaleZip.Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities\FileAssociations"; ValueType: string; ValueName: ".bz2"; ValueData: "BaleZip.Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities\FileAssociations"; ValueType: string; ValueName: ".wim"; ValueData: "BaleZip.Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\BaleZip\Capabilities\FileAssociations"; ValueType: string; ValueName: ".001"; ValueData: "BaleZip.Archive"; Flags: uninsdeletekey
; ProgId: the open verb only forwards the file path to the main window.
Root: HKA; Subkey: "Software\Classes\BaleZip.Archive"; ValueType: string; ValueName: ""; ValueData: "BaleZip Archive"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\BaleZip.Archive\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\Assets\BaleZip.ico"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\BaleZip.Archive\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\BaleZip.exe"" ""%1"""; Flags: uninsdeletekey

; "Open with BaleZip": a verb on our own supported extensions, so the classic
; context menu offers viewing the archive without extracting it.
; SystemFileAssociations adds a verb only; it never writes UserChoice or takes
; over the default app. The key is marked uninsdeletekey, so uninstall removes
; the whole subtree and leaves no residue.
; ExplorerCommandHandler makes Explorer call IExplorerCommand::Invoke in our DLL
; (CreateProcessW --open "path") instead of ShellExecuteEx on the archive file.
; ShellExecuteEx runs the Attachment Manager first: files with a Mark-of-the-Web
; (Zone.Identifier, ZoneId=3) show the modal "Open File - Security Warning"
; dialog on Explorer's UI thread and wait for the user to click, which looks
; like Explorer hanging and delays the app by minutes when the dialog is shown.
; Direct COM invocation launches the app from this DLL and does not trigger
; that dialog (nor the synchronous antivirus pre-scan before it). deletekey
; removes the old command subkey left by earlier versions on upgrade.
; ASCII-only MUIVerb keeps this script pure ASCII + CRLF; the COM command
; supplies the localized Chinese title via \x escapes in the C++ DLL.
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.zip\shell\BaleZip.Open"; ValueType: string; ValueName: ""; ValueData: "Open with BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.zip\shell\BaleZip.Open"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\BaleZip.exe,0"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.zip\shell\BaleZip.Open"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D7}"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.zip\shell\BaleZip.Open\command"; ValueType: none; Flags: deletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.7z\shell\BaleZip.Open"; ValueType: string; ValueName: ""; ValueData: "Open with BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.7z\shell\BaleZip.Open"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\BaleZip.exe,0"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.7z\shell\BaleZip.Open"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D7}"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.7z\shell\BaleZip.Open\command"; ValueType: none; Flags: deletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.tar\shell\BaleZip.Open"; ValueType: string; ValueName: ""; ValueData: "Open with BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.tar\shell\BaleZip.Open"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\BaleZip.exe,0"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.tar\shell\BaleZip.Open"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D7}"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.tar\shell\BaleZip.Open\command"; ValueType: none; Flags: deletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.gz\shell\BaleZip.Open"; ValueType: string; ValueName: ""; ValueData: "Open with BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.gz\shell\BaleZip.Open"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\BaleZip.exe,0"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.gz\shell\BaleZip.Open"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D7}"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.gz\shell\BaleZip.Open\command"; ValueType: none; Flags: deletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.xz\shell\BaleZip.Open"; ValueType: string; ValueName: ""; ValueData: "Open with BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.xz\shell\BaleZip.Open"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\BaleZip.exe,0"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.xz\shell\BaleZip.Open"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D7}"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.xz\shell\BaleZip.Open\command"; ValueType: none; Flags: deletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.bz2\shell\BaleZip.Open"; ValueType: string; ValueName: ""; ValueData: "Open with BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.bz2\shell\BaleZip.Open"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\BaleZip.exe,0"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.bz2\shell\BaleZip.Open"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D7}"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.bz2\shell\BaleZip.Open\command"; ValueType: none; Flags: deletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.wim\shell\BaleZip.Open"; ValueType: string; ValueName: ""; ValueData: "Open with BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.wim\shell\BaleZip.Open"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\BaleZip.exe,0"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.wim\shell\BaleZip.Open"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D7}"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.wim\shell\BaleZip.Open\command"; ValueType: none; Flags: deletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.001\shell\BaleZip.Open"; ValueType: string; ValueName: ""; ValueData: "Open with BaleZip"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.001\shell\BaleZip.Open"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\BaleZip.exe,0"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.001\shell\BaleZip.Open"; ValueType: string; ValueName: "ExplorerCommandHandler"; ValueData: "{{D72168A8-2870-49C3-B201-1A0679FD53D7}"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.001\shell\BaleZip.Open\command"; ValueType: none; Flags: deletekey
