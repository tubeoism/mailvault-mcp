; Mail Vault MCP — Inno Setup script
; Built by build.bat:  ISCC.exe /DMyAppVersion=0.1.0[-dev.N] /DMyFileVersion=0.1.0.N /DPublishDir=... /DOutputDir=... installer\MailVault.iss
; Installs per-user by default (no admin rights needed); "Install for all users" is offered in the wizard.
; The executables are framework-dependent: the .NET 10 Desktop Runtime (x64) is detected and, if missing, downloaded from
; Microsoft and installed (that step alone asks for elevation). /SKIPRUNTIME=1 skips the check (offline / managed PCs).
; Uninstalling never deletes user data: settings (%LOCALAPPDATA%\mailvault-mcp), workspaces, extracted emails or exports.
; Installing removes the earlier "Mail Vault CLI" product (other AppId) first: its uninstaller is run silently, then any
; leftovers (program folder, PATH entry, shortcuts, uninstall key) are cleaned. User data is kept.

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0"
#endif
#ifndef MyFileVersion
  #define MyFileVersion "0.0.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\installer"
#endif

#define MyAppName "Mail Vault MCP"
; Desktop app = mailvault.exe, CLI + MCP server = mailvault-mcp.exe (both in {app}).
#define MyAppExeName "mailvault.exe"
#define MyCliExeName "mailvault-mcp.exe"
#define MyAppPublisher "Mail Vault MCP"
; The product before the rename (Mail Vault CLI, up to 0.5.x): removed before this one is installed.
#define LegacyAppId "{7C4E2B8A-3F1D-4E6B-9A52-5D8C1F0E7B34}"
#define LegacyAppName "Mail Vault CLI"
#define DotNetChannel "10.0"
#define DotNetRuntimeUrl "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe"
#define DotNetRuntimePage "https://dotnet.microsoft.com/download/dotnet/10.0"

[Setup]
AppId={{00F21084-F4E6-4F9D-BAD8-906A5713DA6B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=MailVault-MCP-Setup-{#MyAppVersion}-x64
CloseApplications=yes
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ChangesEnvironment=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
VersionInfoVersion={#MyFileVersion}
VersionInfoProductName={#MyAppName}
; Icon and wizard bitmaps are rendered from assets\icon\mailvault.svg by installer\Build-Icon.ps1 (committed outputs).
#ifexist "..\assets\icon\MailVault.ico"
SetupIconFile=..\assets\icon\MailVault.ico
#endif
#ifexist "wizard\WizardLarge-164x314.bmp"
WizardImageFile=wizard\WizardLarge-164x314.bmp,wizard\WizardLarge-246x459.bmp,wizard\WizardLarge-328x604.bmp
WizardSmallImageFile=wizard\WizardSmall-55x55.bmp,wizard\WizardSmall-83x80.bmp,wizard\WizardSmall-110x106.bmp
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
; Inno Setup ships no official Vietnamese translation; drop an unofficial Vietnamese.isl next to this script to enable it.
#ifexist "Vietnamese.isl"
Name: "vietnamese"; MessagesFile: "Vietnamese.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "addtopath"; Description: "Add the 'mailvault-mcp' command-line tool to PATH"; GroupDescription: "Command line:"

[Files]
; Desktop app and CLI share one folder of libraries (build.bat merges the two publish outputs).
Source: "{#PublishDir}\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\src\MailVault.Ingestion\Vendor\XstReader\LICENSE-MsPL.md"; DestDir: "{app}\licenses"; DestName: "XstReader-MsPL.md"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent; Check: HasDesktopRuntime

[Code]
{ ---------------------------------------------------------------- PATH handling }
const
  UserEnvKey = 'Environment';
  SystemEnvKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';

function EnvRoot(): Integer;
begin
  if IsAdminInstallMode then Result := HKEY_LOCAL_MACHINE else Result := HKEY_CURRENT_USER;
end;

function EnvKey(): String;
begin
  if IsAdminInstallMode then Result := SystemEnvKey else Result := UserEnvKey;
end;

function PathContains(const Paths, Dir: String): Boolean;
begin
  Result := Pos(';' + Uppercase(Dir) + ';', ';' + Uppercase(Paths) + ';') > 0;
end;

procedure AddToPath(const Dir: String);
var
  Paths: String;
begin
  if not RegQueryStringValue(EnvRoot(), EnvKey(), 'Path', Paths) then Paths := '';
  if PathContains(Paths, Dir) then Exit;
  if (Paths <> '') and (Copy(Paths, Length(Paths), 1) <> ';') then Paths := Paths + ';';
  RegWriteExpandStringValue(EnvRoot(), EnvKey(), 'Path', Paths + Dir);
end;

{ Removes Dir (with or without a trailing backslash) from the Path value under Root\Key. }
procedure RemoveFromPathIn(const Root: Integer; const Key, Dir: String);
var
  Paths, D: String;
  P: Integer;
begin
  if not RegQueryStringValue(Root, Key, 'Path', Paths) then Exit;
  D := RemoveBackslashUnlessRoot(Dir);
  Paths := ';' + Paths + ';';
  P := Pos(';' + Uppercase(D) + '\;', Uppercase(Paths));
  if P > 0 then Delete(Paths, P, Length(D) + 2)
  else
  begin
    P := Pos(';' + Uppercase(D) + ';', Uppercase(Paths));
    if P = 0 then Exit;
    Delete(Paths, P, Length(D) + 1);
  end;
  Paths := Copy(Paths, 2, Length(Paths) - 2);
  RegWriteExpandStringValue(Root, Key, 'Path', Paths);
end;

procedure RemoveFromPath(const Dir: String);
begin
  RemoveFromPathIn(EnvRoot(), EnvKey(), Dir);
end;

{ ---------------------------------------------------------------- remove the pre-rename "Mail Vault CLI" }
const
  LegacyUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#LegacyAppId}_is1';

{ Finds the old product's uninstall entry: per-user (HKCU) or all-users (HKLM, 64- then 32-bit view). }
function FindLegacy(var Root: Integer; var Uninstaller, InstallDir: String): Boolean;
var
  Roots: array of Integer;
  I: Integer;
begin
  Result := False;
  SetArrayLength(Roots, 3);
  Roots[0] := HKEY_CURRENT_USER;
  Roots[1] := HKLM64;
  Roots[2] := HKLM32;
  for I := 0 to 2 do
    if RegQueryStringValue(Roots[I], LegacyUninstallKey, 'UninstallString', Uninstaller) then
    begin
      Root := Roots[I];
      Uninstaller := RemoveQuotes(Uninstaller);
      if not RegQueryStringValue(Root, LegacyUninstallKey, 'InstallLocation', InstallDir) then
        InstallDir := ExtractFileDir(Uninstaller);
      InstallDir := RemoveBackslashUnlessRoot(InstallDir);
      Result := True;
      Exit;
    end;
end;

{ Ends the old app / MCP server processes started from the old program folder (Claude or Antigravity may be running it). }
procedure StopLegacyProcesses(const InstallDir: String);
var
  Locator, Service, Items, Item: Variant;
  I, Code: Integer;
  ExePath: String;
begin
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Items := Service.ExecQuery('SELECT ProcessId, ExecutablePath FROM Win32_Process WHERE Name = ''MailVaultApp.exe'' OR Name = ''mailvault.exe''');
    for I := 0 to Items.Count - 1 do
    begin
      Item := Items.ItemIndex(I);
      ExePath := '';
      if not VarIsNull(Item.ExecutablePath) then ExePath := Item.ExecutablePath;
      if (ExePath <> '') and (Pos(Uppercase(AddBackslash(InstallDir)), Uppercase(ExePath)) = 1) then
      begin
        Log('Stopping old process ' + ExePath);
        Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /PID ' + IntToStr(Item.ProcessId), '', SW_HIDE, ewWaitUntilTerminated, Code);
      end;
    end;
  except
    Log('Could not list running processes: ' + GetExceptionMessage);
  end;
end;

procedure DeleteLegacyShortcut(const Folder: String);
begin
  DeleteFile(AddBackslash(Folder) + '{#LegacyAppName}.lnk');
end;

{ Uninstalls "Mail Vault CLI" silently, then removes what it may leave behind. Workspaces and settings are user data and
  are never touched. }
procedure RemoveLegacyProduct();
var
  Root, Code, Waited: Integer;
  Uninstaller, InstallDir: String;
  Ok: Boolean;
begin
  if not FindLegacy(Root, Uninstaller, InstallDir) then Exit;
  Log('Removing {#LegacyAppName} from ' + InstallDir);
  StopLegacyProcesses(InstallDir);

  if FileExists(Uninstaller) then
  begin
    if (Root <> HKEY_CURRENT_USER) and not IsAdmin then
      Ok := ShellExec('runas', Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, Code)
    else
      Ok := Exec(Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Log(Format('Old uninstaller started: %d, exit code %d', [Ord(Ok), Code]));
    { The Inno uninstaller finishes from a copy in TEMP: wait until it has removed itself (at most 60 s). }
    Waited := 0;
    while FileExists(Uninstaller) and (Waited < 60000) do
    begin
      Sleep(500);
      Waited := Waited + 500;
    end;
  end;

  { Leftovers: only a folder that is recognisably the old program folder is deleted; anything else only if empty. }
  if DirExists(InstallDir) then
  begin
    if FileExists(AddBackslash(InstallDir) + 'MailVaultApp.exe') or FileExists(AddBackslash(InstallDir) + 'mailvault.exe')
       or FileExists(AddBackslash(InstallDir) + 'unins000.exe') then
      DelTree(InstallDir, True, True, True)
    else
      RemoveDir(InstallDir);
  end;
  RemoveFromPathIn(HKEY_CURRENT_USER, UserEnvKey, InstallDir);
  if IsAdmin then RemoveFromPathIn(HKEY_LOCAL_MACHINE, SystemEnvKey, InstallDir);
  DeleteLegacyShortcut(ExpandConstant('{userprograms}'));
  DeleteLegacyShortcut(ExpandConstant('{userdesktop}'));
  if IsAdmin then
  begin
    DeleteLegacyShortcut(ExpandConstant('{commonprograms}'));
    DeleteLegacyShortcut(ExpandConstant('{commondesktop}'));
  end;
  if RegKeyExists(Root, LegacyUninstallKey) then
    RegDeleteKeyIncludingSubkeys(Root, LegacyUninstallKey);
end;

{ ---------------------------------------------------------------- .NET 10 Desktop Runtime prerequisite }
var
  DownloadPage: TDownloadWizardPage;
  RuntimeOk: Boolean;

function HasDesktopRuntime(): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\{#DotNetChannel}.*'), FindRec) then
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
end;

function SkipRuntimeCheck(): Boolean;
begin
  Result := ExpandConstant('{param:SKIPRUNTIME|0}') = '1';
end;

{ Runs the downloaded Microsoft installer; it raises its own UAC prompt. 0 = ok, 3010 = ok, reboot pending. }
function RunRuntimeInstaller(const FileName: String): Boolean;
var
  Code: Integer;
  Args: String;
begin
  if WizardSilent then Args := '/install /quiet /norestart' else Args := '/install /passive /norestart';
  Result := ShellExec('', FileName, Args, '', SW_SHOW, ewWaitUntilTerminated, Code) and ((Code = 0) or (Code = 3010));
  Log(Format('.NET Desktop Runtime installer exit code: %d', [Code]));
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
  RuntimeOk := SkipRuntimeCheck() or HasDesktopRuntime();
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo,
  MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine + NewLine + MemoGroupInfo + NewLine + NewLine + MemoTasksInfo;
  if not RuntimeOk then
    Result := Result + NewLine + NewLine + 'Prerequisite:' + NewLine + Space +
      '.NET {#DotNetChannel} Desktop Runtime (x64) will be downloaded from Microsoft and installed.';
end;

{ Interactive installs: download with a progress page after "Install" is clicked. }
function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID <> wpReady) or RuntimeOk then Exit;
  DownloadPage.Clear;
  DownloadPage.Add('{#DotNetRuntimeUrl}', 'windowsdesktop-runtime-{#DotNetChannel}-win-x64.exe', '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      RuntimeOk := RunRuntimeInstaller(ExpandConstant('{tmp}\windowsdesktop-runtime-{#DotNetChannel}-win-x64.exe'))
                   and HasDesktopRuntime();
    except
      Log('Runtime download failed: ' + GetExceptionMessage);
      RuntimeOk := False;
    end;
  finally
    DownloadPage.Hide;
  end;
  if not RuntimeOk then
    RuntimeOk := MsgBox('The .NET {#DotNetChannel} Desktop Runtime (x64) could not be installed automatically.' + #13#10 + #13#10 +
      'Mail Vault MCP will be installed, but it will not start until the runtime is installed from:' + #13#10 +
      '{#DotNetRuntimePage}' + #13#10 + #13#10 + 'Continue anyway?', mbConfirmation, MB_YESNO) = IDYES;
  Result := RuntimeOk;
end;

{ Silent installs (/SILENT, /VERYSILENT): download without UI. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: String;
begin
  Result := '';
  RemoveLegacyProduct();
  if RuntimeOk or not WizardSilent then Exit;
  Target := ExpandConstant('{tmp}\windowsdesktop-runtime-{#DotNetChannel}-win-x64.exe');
  try
    if DownloadTemporaryFile('{#DotNetRuntimeUrl}', ExtractFileName(Target), '', nil) > 0 then
      RuntimeOk := RunRuntimeInstaller(Target) and HasDesktopRuntime();
  except
    Log('Runtime download failed: ' + GetExceptionMessage);
  end;
  if not RuntimeOk then
    Log('.NET Desktop Runtime missing; continuing. Install it from {#DotNetRuntimePage}');
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and not HasDesktopRuntime() and not SkipRuntimeCheck() then
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10 + #13#10 +
      'Note: install the .NET {#DotNetChannel} Desktop Runtime (x64) before starting Mail Vault MCP: {#DotNetRuntimePage}';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
    AddToPath(ExpandConstant('{app}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RemoveFromPath(ExpandConstant('{app}'));
    // "Start with Windows" (set by the app in Settings) must not outlive the app. User data is never removed.
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Mail Vault MCP');
  end;
end;
