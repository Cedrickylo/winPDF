#define MyAppName "WinPDF"
#ifndef MyAppVersion
#define MyAppVersion "1.0.1"
#endif
#define MyAppPublisher "WinPDF"
#define MyAppExeName "WinPdf.App.exe"
#define MyPublishDir "..\publish\win-x64"

[Setup]
AppId={{9B6D1B7A-4A5E-4F4A-9B0D-2F6C5D7A8E11}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename=WinPdf-Setup-{#MyAppVersion}-x64
SetupIconFile=..\src\WinPdf.App\Assets\winpdf.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
WizardStyle=modern dynamic
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
CloseApplications=yes
RestartApplications=no
ChangesAssociations=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "associatepdf"; Description: "Register WinPDF as an option to open .pdf files"; GroupDescription: "File associations:"
Name: "setdefaultpdf"; Description: "Open Windows Default Apps settings to set WinPDF as default PDF viewer"; GroupDescription: "File associations:"; Flags: unchecked
Name: "thumbnails"; Description: "Show PDF thumbnail previews in File Explorer (with WinPDF icon badge)"; GroupDescription: "File associations:"

[Files]
Source: "{#MyPublishDir}\*"; DestDir: "{app}"; Excludes: "WinPdf.ShellExt*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#MyPublishDir}\WinPdf.ShellExt*"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\winpdf.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\winpdf.ico"; Tasks: desktopicon

[Registry]
; Always register in Windows "Open with" menu cleanly without hijacking defaults
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#MyAppName}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\SupportedTypes"; ValueType: string; ValueName: ".pdf"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\DefaultIcon"; ValueType: string; ValueData: "{app}\Assets\winpdf.ico,0"
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""

; Always register ProgID + Windows Default Apps Capabilities so WinPDF appears in Settings -> Apps -> Default apps
Root: HKA; Subkey: "Software\Classes\WinPDF.Document"; ValueType: string; ValueName: ""; ValueData: "PDF Document"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\WinPDF.Document\DefaultIcon"; ValueType: string; ValueData: "{app}\Assets\winpdf.ico,0"
Root: HKA; Subkey: "Software\Classes\WinPDF.Document\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""
Root: HKA; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: string; ValueName: "WinPDF.Document"; ValueData: ""; Flags: uninsdeletevalue; Tasks: associatepdf

Root: HKA; Subkey: "Software\WinPDF\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#MyAppName}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\WinPDF\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Lightweight native PDF reader and editor for Windows"
Root: HKA; Subkey: "Software\WinPDF\Capabilities"; ValueType: string; ValueName: "ApplicationIcon"; ValueData: "{app}\Assets\winpdf.ico,0"
Root: HKA; Subkey: "Software\WinPDF\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pdf"; ValueData: "WinPDF.Document"
Root: HKA; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "WinPDF"; ValueData: "Software\WinPDF\Capabilities"; Flags: uninsdeletevalue

; Optional File Explorer PDF Thumbnail Provider (with small WinPDF icon overlay in bottom-right corner)
Root: HKA; Subkey: "Software\Classes\CLSID\{{E5B4C2A1-7D3F-4B9E-8F6A-2C4D9E1A3B5F}"; ValueType: string; ValueName: ""; ValueData: "WinPDF Thumbnail Provider"; Flags: uninsdeletekey; Tasks: thumbnails
Root: HKA; Subkey: "Software\Classes\CLSID\{{E5B4C2A1-7D3F-4B9E-8F6A-2C4D9E1A3B5F}"; ValueType: dword; ValueName: "DisableProcessIsolation"; ValueData: "0"; Tasks: thumbnails
Root: HKA; Subkey: "Software\Classes\CLSID\{{E5B4C2A1-7D3F-4B9E-8F6A-2C4D9E1A3B5F}"; ValueType: string; ValueName: "TypeOverlay"; ValueData: "{app}\Assets\winpdf.ico,0"; Tasks: thumbnails
Root: HKA; Subkey: "Software\Classes\CLSID\{{E5B4C2A1-7D3F-4B9E-8F6A-2C4D9E1A3B5F}\InprocServer32"; ValueType: string; ValueName: ""; ValueData: "{app}\WinPdf.ShellExt.comhost.dll"; Tasks: thumbnails
Root: HKA; Subkey: "Software\Classes\CLSID\{{E5B4C2A1-7D3F-4B9E-8F6A-2C4D9E1A3B5F}\InprocServer32"; ValueType: string; ValueName: "ThreadingModel"; ValueData: "Apartment"; Tasks: thumbnails
Root: HKA; Subkey: "Software\Classes\.pdf\ShellEx\{{E357FCCD-A995-4576-B01F-234630154E96}"; ValueType: string; ValueName: ""; ValueData: "{{E5B4C2A1-7D3F-4B9E-8F6A-2C4D9E1A3B5F}"; Flags: uninsdeletevalue; Tasks: thumbnails

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
Filename: "ms-settings:defaultapps?registeredAppUser=WinPDF"; Flags: shellexec nowait postinstall skipifsilent; Tasks: setdefaultpdf; Check: not IsAdminInstallMode
Filename: "ms-settings:defaultapps?registeredAppMachine=WinPDF"; Flags: shellexec nowait postinstall skipifsilent; Tasks: setdefaultpdf; Check: IsAdminInstallMode

[Code]
function HasRuntimeInSubkeys(RootKey: Integer; const SubkeyPath: String; const MatchText: String; const ExtraText: String): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetSubkeyNames(RootKey, SubkeyPath, Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if (Pos(MatchText, Names[I]) > 0) and ((ExtraText = '') or (Pos(ExtraText, Names[I]) > 0)) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function HasWindowsAppRuntime(): Boolean;
begin
  // Check MSIX package repository (where Windows App Runtime 2.x registers on Windows 10/11)
  Result := HasRuntimeInSubkeys(
    HKCU,
    'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages',
    'Microsoft.WindowsAppRuntime.2_',
    '_x64__');
  if Result then Exit;

  // Check machine-wide AppX store
  Result := HasRuntimeInSubkeys(
    HKLM,
    'SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications',
    'Microsoft.WindowsAppRuntime.2_',
    '_x64__');
  if Result then Exit;

  // Fallback for older or non-MSIX uninstall registrations
  Result := HasRuntimeInSubkeys(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'WindowsAppRuntime', '');
  if Result then Exit;

  Result := HasRuntimeInSubkeys(HKCU, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'WindowsAppRuntime', '');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  // Release any COM Surrogate (dllhost.exe) instance holding WinPdf.ShellExt.dll loaded
  Exec(
    'taskkill.exe',
    '/F /IM dllhost.exe /FI "MODULES eq WinPdf.ShellExt.dll"',
    '',
    SW_HIDE,
    ewWaitUntilTerminated,
    ResultCode);
  Result := '';
end;

function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;
  if not HasWindowsAppRuntime() then
  begin
    if MsgBox(
      'WinPDF uses the Microsoft Windows App Runtime to stay lightweight.' + #13#10 + #13#10 +
      'It was not detected on this device. Would you like to open Microsoft''s download page for Windows App Runtime now?' + #13#10 + #13#10 +
      '(Click No to continue installing WinPDF anyway.)',
      mbConfirmation, MB_YESNO) = IDYES then
    begin
      ShellExec('open', 'https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/downloads', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
    end;
  end;
end;
