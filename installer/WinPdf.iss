#define MyAppName "WinPDF"
#ifndef MyAppVersion
#define MyAppVersion "0.0.0"
#endif
#ifndef BundlePrereqs
#define BundlePrereqs "0"
#endif
#ifndef DotNetPrereqSource
#define DotNetPrereqSource "prereqs\windowsdesktop-runtime-11-win-x64.exe"
#endif
#ifndef WinAppRtPrereqSource
#define WinAppRtPrereqSource "prereqs\WindowsAppRuntimeInstall-x64.exe"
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
#if Str(BundlePrereqs) == "1"
AppComments=Lightweight native PDF reader and editor for Windows 10 (build 19041+) and Windows 11 (x64). Offline installer with bundled .NET 11 Desktop Runtime and Windows App Runtime 2.x.
VersionInfoDescription={#MyAppName} Offline Setup (Windows 10 19041+ / Windows 11, x64)
#else
AppComments=Lightweight native PDF reader and editor for Windows 10 (build 19041+) and Windows 11 (x64). Uses shared .NET 11 Desktop Runtime and Windows App Runtime 2.x.
VersionInfoDescription={#MyAppName} Setup (Windows 10 19041+ / Windows 11, x64)
#endif
MinVersion=10.0.19041
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
OutputDir=output
#if Str(BundlePrereqs) == "1"
OutputBaseFilename=WinPdf-Setup-Offline-{#MyAppVersion}-x64
#else
OutputBaseFilename=WinPdf-Setup-{#MyAppVersion}-x64
#endif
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

[Messages]
#if Str(BundlePrereqs) == "1"
WelcomeLabel2=This will install [name/ver] on your computer.%n%nSystem requirements: Windows 10 (version 2004 / build 19041 or later) or Windows 11, 64-bit (x64).%n%nThis offline installer bundles the required Microsoft runtimes (.NET 11 Desktop Runtime x64 and Windows App Runtime 2.x x64) and installs any missing runtime automatically with no internet connection required.
#else
WelcomeLabel2=This will install [name/ver] on your computer.%n%nSystem requirements: Windows 10 (version 2004 / build 19041 or later) or Windows 11, 64-bit (x64).%n%nWinPDF uses shared Microsoft runtimes (.NET 11 Desktop Runtime x64 and Windows App Runtime 2.x x64) to keep disk usage minimal with no duplicate runtime storage.
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "associatepdf"; Description: "Register WinPDF as an option to open .pdf files"; GroupDescription: "File associations:"
Name: "setdefaultpdf"; Description: "Open Windows Default Apps settings to set WinPDF as default PDF viewer"; GroupDescription: "File associations:"; Flags: unchecked
Name: "thumbnails"; Description: "Show PDF thumbnail previews in File Explorer (with WinPDF icon badge)"; GroupDescription: "File associations:"

[Files]
#if Str(BundlePrereqs) == "1"
Source: "{#DotNetPrereqSource}"; DestName: "windowsdesktop-runtime-11-win-x64.exe"; Flags: dontcopy nocompression
Source: "{#WinAppRtPrereqSource}"; DestName: "WindowsAppRuntimeInstall-x64.exe"; Flags: dontcopy nocompression
#endif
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
Filename: "{app}\{#MyAppExeName}"; Flags: nowait runasoriginaluser; Check: ShouldAutoRelaunch
Filename: "ms-settings:defaultapps?registeredAppUser=WinPDF"; Flags: shellexec nowait postinstall skipifsilent; Tasks: setdefaultpdf; Check: not IsAdminInstallMode
Filename: "ms-settings:defaultapps?registeredAppMachine=WinPDF"; Flags: shellexec nowait postinstall skipifsilent; Tasks: setdefaultpdf; Check: IsAdminInstallMode

[Code]
function ShouldAutoRelaunch(): Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:AUTOUPDATE|0}') = '1');
end;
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

function HasDotNet11DesktopRuntime(): Boolean;
var
  FindRec: TFindRec;
  SharedFxDir: String;
  ValueNames: TArrayOfString;
  I: Integer;
begin
  Result := False;

  // Primary check: standard x64 dotnet shared framework folder for .NET 11 Desktop Runtime
  SharedFxDir := ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App');
  if FindFirst(SharedFxDir + '\11.*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Exit;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  // Fallback check: dotnet Setup registry entries for x64 Microsoft.WindowsDesktop.App 11.x
  if RegGetValueNames(
    HKLM,
    'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App',
    ValueNames) then
  begin
    for I := 0 to GetArrayLength(ValueNames) - 1 do
    begin
      if Pos('11.', ValueNames[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  // Fallback check: Programs and Features uninstall key
  Result := HasRuntimeInSubkeys(
    HKLM,
    'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall',
    'Microsoft Windows Desktop Runtime - 11.',
    'x64');
end;

function FindLocalRedistInstaller(const FilePattern: String): String;
var
  FindRec: TFindRec;
  SearchDirs: array[0..1] of String;
  I: Integer;
begin
  Result := '';
  SearchDirs[0] := ExpandConstant('{src}\prereqs');
  SearchDirs[1] := ExpandConstant('{src}');
  for I := 0 to 1 do
  begin
    if FindFirst(SearchDirs[I] + '\' + FilePattern, FindRec) then
    begin
      try
        Result := SearchDirs[I] + '\' + FindRec.Name;
        Exit;
      finally
        FindClose(FindRec);
      end;
    end;
  end;
end;

function RunRedistInstaller(const InstallerPath: String; const SilentArgs: String; const DisplayName: String; const NeedsElevation: Boolean): Boolean;
var
  ResultCode: Integer;
  ErrorCode: Integer;
begin
  Result := False;
  WizardForm.StatusLabel.Caption := 'Installing ' + DisplayName + ' (offline)...';
  WizardForm.FilenameLabel.Caption := ExtractFileName(InstallerPath);

  if (not NeedsElevation) or IsAdmin then
  begin
    if Exec(InstallerPath, SilentArgs, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      Result := (ResultCode = 0) or (ResultCode = 3010);
      Exit;
    end;
    // ERROR_ELEVATION_REQUIRED (740): retry via ShellExec UAC prompt below
    if ResultCode <> 740 then
      Exit;
  end;

  Result := ShellExec('runas', InstallerPath, SilentArgs, '', SW_HIDE, ewWaitUntilTerminated, ErrorCode);
end;

function TryInstallLocalRedist(const FilePattern: String; const SilentArgs: String; const DisplayName: String; const NeedsElevation: Boolean): Boolean;
var
  InstallerPath: String;
begin
  Result := False;
  InstallerPath := FindLocalRedistInstaller(FilePattern);
  if InstallerPath = '' then Exit;

  Result := RunRedistInstaller(InstallerPath, SilentArgs, DisplayName, NeedsElevation);
end;

#if Str(BundlePrereqs) == "1"
function TryInstallBundledRedist(const TempFileName: String; const SilentArgs: String; const DisplayName: String; const NeedsElevation: Boolean): Boolean;
var
  InstallerPath: String;
begin
  Result := False;
  WizardForm.StatusLabel.Caption := 'Extracting ' + DisplayName + ' (offline)...';
  WizardForm.FilenameLabel.Caption := TempFileName;
  ExtractTemporaryFile(TempFileName);
  InstallerPath := ExpandConstant('{tmp}\') + TempFileName;
  if not FileExists(InstallerPath) then Exit;

  Result := RunRedistInstaller(InstallerPath, SilentArgs, DisplayName, NeedsElevation);
end;
#endif

function HasWinget(): Boolean;
var
  ResultCode: Integer;
begin
  Result := FileExists(ExpandConstant('{localappdata}\Microsoft\WindowsApps\winget.exe'));
  if Result then Exit;

  Result := Exec('cmd.exe', '/c where winget.exe >nul 2>nul', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function InstallRuntimeWithWinget(const PackageId: String; const DisplayName: String): Boolean;
var
  ResultCode: Integer;
  Params: String;
begin
  WizardForm.StatusLabel.Caption := 'Installing ' + DisplayName + '...';
  WizardForm.FilenameLabel.Caption := 'Downloading from Microsoft via winget (this may take a moment)...';
  Params := 'install --id ' + PackageId +
    ' --exact --source winget --architecture x64' +
    ' --accept-package-agreements --accept-source-agreements --silent';
  Result := Exec('winget.exe', Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
#if Str(BundlePrereqs) != "1"
  ErrorCode: Integer;
#endif
  NeedDotNet11: Boolean;
  NeedWinAppRt: Boolean;
  FallbackMsg: String;
begin
  // Release any COM Surrogate (dllhost.exe) instance holding WinPdf.ShellExt.dll loaded
  Exec(
    'taskkill.exe',
    '/F /IM dllhost.exe /FI "MODULES eq WinPdf.ShellExt.dll"',
    '',
    SW_HIDE,
    ewWaitUntilTerminated,
    ResultCode);

  NeedDotNet11 := not HasDotNet11DesktopRuntime();
  NeedWinAppRt := not HasWindowsAppRuntime();

  // Prefer offline redistributable installers placed in prereqs\ or beside Setup if present
  if NeedDotNet11 then
  begin
    if TryInstallLocalRedist('windowsdesktop-runtime-11*-win-x64.exe', '/install /quiet /norestart', '.NET 11 Desktop Runtime (x64)', True) then
      NeedDotNet11 := not HasDotNet11DesktopRuntime();
  end;
  if NeedWinAppRt then
  begin
    if TryInstallLocalRedist('WindowsAppRuntimeInstall*x64*.exe', '--quiet', 'Windows App Runtime 2.x (x64)', False) then
      NeedWinAppRt := not HasWindowsAppRuntime();
  end;

#if Str(BundlePrereqs) == "1"
  // Extract and install any missing runtime(s) bundled directly inside this offline installer
  if NeedDotNet11 then
  begin
    if TryInstallBundledRedist('windowsdesktop-runtime-11-win-x64.exe', '/install /quiet /norestart', '.NET 11 Desktop Runtime (x64)', True) then
      NeedDotNet11 := not HasDotNet11DesktopRuntime();
  end;
  if NeedWinAppRt then
  begin
    if TryInstallBundledRedist('WindowsAppRuntimeInstall-x64.exe', '--quiet', 'Windows App Runtime 2.x (x64)', False) then
      NeedWinAppRt := not HasWindowsAppRuntime();
  end;

  if (NeedDotNet11 or NeedWinAppRt) and (not WizardSilent) then
  begin
    FallbackMsg := 'Setup could not finish installing the following bundled Microsoft runtime(s):' + #13#10 + #13#10;
    if NeedDotNet11 then
      FallbackMsg := FallbackMsg + '  - .NET 11 Desktop Runtime (x64)' + #13#10;
    if NeedWinAppRt then
      FallbackMsg := FallbackMsg + '  - Microsoft Windows App Runtime 2.x (x64)' + #13#10;
    FallbackMsg := FallbackMsg + #13#10 +
      'Make sure you approve the Windows administrator (UAC) prompt if requested, or re-run Setup as Administrator.' + #13#10 + #13#10 +
      'Continue installing WinPDF anyway?';

    if MsgBox(FallbackMsg, mbConfirmation, MB_YESNO) = IDNO then
    begin
      Result := 'Required Microsoft runtime installation did not complete.';
      Exit;
    end;
  end;
#else
  if NeedDotNet11 or NeedWinAppRt then
  begin
    if HasWinget() then
    begin
      if NeedDotNet11 then
        InstallRuntimeWithWinget('Microsoft.DotNet.DesktopRuntime.11', '.NET 11 Desktop Runtime (x64)');
      if NeedWinAppRt then
        InstallRuntimeWithWinget('Microsoft.WindowsAppRuntime.2', 'Windows App Runtime 2.x (x64)');

      // Re-verify after automatic installation
      NeedDotNet11 := not HasDotNet11DesktopRuntime();
      NeedWinAppRt := not HasWindowsAppRuntime();
    end;

    if (NeedDotNet11 or NeedWinAppRt) and (not WizardSilent) then
    begin
      FallbackMsg := 'Automatic installation could not finish for the following shared runtime(s):' + #13#10 + #13#10;
      if NeedDotNet11 then
        FallbackMsg := FallbackMsg + '  - .NET 11 Desktop Runtime (x64)' + #13#10;
      if NeedWinAppRt then
        FallbackMsg := FallbackMsg + '  - Microsoft Windows App Runtime 2.x (x64)' + #13#10;
      FallbackMsg := FallbackMsg + #13#10 +
        'For offline PCs, use the WinPDF Offline Setup installer (WinPdf-Setup-Offline-*-x64.exe), place Microsoft x64 runtime installers in a "prereqs" folder next to Setup, or open the official download page(s) now?' + #13#10 + #13#10 +
        '(Click No to continue installing WinPDF anyway.)';

      if MsgBox(FallbackMsg, mbConfirmation, MB_YESNO) = IDYES then
      begin
        if NeedDotNet11 then
          ShellExec('open', 'https://dotnet.microsoft.com/en-us/download/dotnet/11.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
        if NeedWinAppRt then
          ShellExec('open', 'https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/downloads', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
      end;
    end;
  end;
#endif

  Result := '';
end;

function InitializeSetup(): Boolean;
var
#if Str(BundlePrereqs) != "1"
  ErrorCode: Integer;
  HasLocalDotNet: Boolean;
  HasLocalWinApp: Boolean;
#endif
  HasWinAppRt: Boolean;
  HasDotNet11: Boolean;
  Msg: String;
begin
  Result := True;
  if WizardSilent then Exit;

  HasWinAppRt := HasWindowsAppRuntime();
  HasDotNet11 := HasDotNet11DesktopRuntime();

  if (not HasWinAppRt) or (not HasDotNet11) then
  begin
#if Str(BundlePrereqs) == "1"
    Msg := 'WinPDF uses shared Microsoft runtimes to keep disk usage small with no duplicate storage.' + #13#10 + #13#10 +
      'The following shared runtime(s) are not yet installed:' + #13#10;
    if not HasDotNet11 then
      Msg := Msg + '  - .NET 11 Desktop Runtime (x64)' + #13#10;
    if not HasWinAppRt then
      Msg := Msg + '  - Microsoft Windows App Runtime 2.x (x64)' + #13#10;
    Msg := Msg + #13#10 +
      'This offline installer includes them and will install the missing runtime(s) automatically with no internet connection required. Continue?';
    Result := MsgBox(Msg, mbConfirmation, MB_YESNO) = IDYES;
#else
    HasLocalDotNet := (HasDotNet11) or (FindLocalRedistInstaller('windowsdesktop-runtime-11*-win-x64.exe') <> '');
    HasLocalWinApp := (HasWinAppRt) or (FindLocalRedistInstaller('WindowsAppRuntimeInstall*x64*.exe') <> '');

    if HasLocalDotNet and HasLocalWinApp then
    begin
      Msg := 'WinPDF uses shared Microsoft runtimes to keep disk usage small with no duplicate storage.' + #13#10 + #13#10 +
        'Setup detected offline runtime installer(s) next to Setup and will install the missing shared runtime(s) automatically. Continue?';
      Result := MsgBox(Msg, mbConfirmation, MB_YESNO) = IDYES;
    end
    else if HasWinget() then
    begin
      Msg := 'WinPDF uses shared Microsoft runtimes to stay small (~70 MB on disk) with no duplicate storage.' + #13#10 + #13#10 +
        'The following shared runtime(s) are not yet installed:' + #13#10;
      if not HasDotNet11 then
        Msg := Msg + '  - .NET 11 Desktop Runtime (x64)' + #13#10;
      if not HasWinAppRt then
        Msg := Msg + '  - Microsoft Windows App Runtime 2.x (x64)' + #13#10;
      Msg := Msg + #13#10 +
        'Setup will automatically install them for you during installation (internet required, or use the WinPDF Offline Setup installer). Continue?';
      Result := MsgBox(Msg, mbConfirmation, MB_YESNO) = IDYES;
    end
    else
    begin
      Msg := 'WinPDF requires the following shared Microsoft runtime(s) that were not detected on this device:' + #13#10 + #13#10;
      if not HasDotNet11 then
        Msg := Msg + '  - .NET 11 Desktop Runtime (x64)' + #13#10;
      if not HasWinAppRt then
        Msg := Msg + '  - Microsoft Windows App Runtime 2.x (x64)' + #13#10;
      Msg := Msg + #13#10 +
        'Would you like to open the official Microsoft download page(s) now?' + #13#10 + #13#10 +
        '(Click No to continue installing WinPDF anyway.)';

      if MsgBox(Msg, mbConfirmation, MB_YESNO) = IDYES then
      begin
        if not HasDotNet11 then
          ShellExec('open', 'https://dotnet.microsoft.com/en-us/download/dotnet/11.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
        if not HasWinAppRt then
          ShellExec('open', 'https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/downloads', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
      end;
    end;
#endif
  end;
end;
