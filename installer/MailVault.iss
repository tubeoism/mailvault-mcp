; Mail Vault CLI — Inno Setup script
; Built by build.bat:  ISCC.exe /DMyAppVersion=0.1.0[-dev.N] /DMyFileVersion=0.1.0.N /DPublishDir=... /DOutputDir=... installer\MailVault.iss
; Installs per-user by default (no admin rights needed); "Install for all users" is offered in the wizard.
; The executables are framework-dependent: the .NET 10 Desktop Runtime (x64) is detected and, if missing, downloaded from
; Microsoft and installed (that step alone asks for elevation). /SKIPRUNTIME=1 skips the check (offline / managed PCs).
; Uninstalling never deletes user data: settings (%LOCALAPPDATA%\MailVault), workspaces, extracted emails or exports.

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

#define MyAppName "Mail Vault CLI"
; Desktop exe must differ from mailvault.exe: Windows file names are case-insensitive and both install into {app}.
#define MyAppExeName "MailVaultApp.exe"
#define MyCliExeName "mailvault.exe"
#define MyAppPublisher "Mail Vault CLI"
#define DotNetChannel "10.0"
#define DotNetRuntimeUrl "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe"
#define DotNetRuntimePage "https://dotnet.microsoft.com/download/dotnet/10.0"

[Setup]
AppId={{7C4E2B8A-3F1D-4E6B-9A52-5D8C1F0E7B34}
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
OutputBaseFilename=MailVault-CLI-Setup-{#MyAppVersion}-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ChangesEnvironment=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
VersionInfoVersion={#MyFileVersion}
VersionInfoProductName={#MyAppName}
#ifexist "MailVault.ico"
SetupIconFile=MailVault.ico
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
; Inno Setup ships no official Vietnamese translation; drop an unofficial Vietnamese.isl next to this script to enable it.
#ifexist "Vietnamese.isl"
Name: "vietnamese"; MessagesFile: "Vietnamese.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "addtopath"; Description: "Add the 'mailvault' command-line tool to PATH"; GroupDescription: "Command line:"

[Files]
Source: "{#PublishDir}\desktop\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PublishDir}\cli\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\src\MailVault.Ingestion\Vendor\XstReader\LICENSE-MsPL.md"; DestDir: "{app}\licenses"; DestName: "XstReader-MsPL.md"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent; Check: HasDesktopRuntime

[Code]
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
      'Mail Vault CLI will be installed, but it will not start until the runtime is installed from:' + #13#10 +
      '{#DotNetRuntimePage}' + #13#10 + #13#10 + 'Continue anyway?', mbConfirmation, MB_YESNO) = IDYES;
  Result := RuntimeOk;
end;

{ Silent installs (/SILENT, /VERYSILENT): download without UI. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: String;
begin
  Result := '';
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
      'Note: install the .NET {#DotNetChannel} Desktop Runtime (x64) before starting Mail Vault CLI: {#DotNetRuntimePage}';
end;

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

procedure RemoveFromPath(const Dir: String);
var
  Paths: String;
  P: Integer;
begin
  if not RegQueryStringValue(EnvRoot(), EnvKey(), 'Path', Paths) then Exit;
  Paths := ';' + Paths + ';';
  P := Pos(';' + Uppercase(Dir) + ';', Uppercase(Paths));
  if P = 0 then Exit;
  Delete(Paths, P, Length(Dir) + 1);
  Paths := Copy(Paths, 2, Length(Paths) - 2);
  RegWriteExpandStringValue(EnvRoot(), EnvKey(), 'Path', Paths);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
    AddToPath(ExpandConstant('{app}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveFromPath(ExpandConstant('{app}'));
end;
