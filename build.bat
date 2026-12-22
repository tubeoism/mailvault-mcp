@echo off
rem ===========================================================================
rem  Mail Vault MCP - build, test, publish and create the Windows installer
rem
rem  Usage:  build.bat [--skip-tests] [--no-installer] [--keep-publish] [--debug]
rem
rem  Output:
rem    artifacts\installer\MailVault-MCP-Setup-<version>-x64.exe   (Velopack setup: per-user, self-updating)
rem    artifacts\velopack\                                         (packages + feed for GitHub releases, see scripts\publish-release.ps1)
rem  artifacts\publish is intermediate: it is removed once the packages are created, and kept with --no-installer,
rem  --keep-publish, or when the build fails:
rem    artifacts\publish\app\mailvault.exe       (WPF app, framework-dependent)
rem    artifacts\publish\app\mailvault-mcp.exe   (CLI + MCP server, framework-dependent)
rem    artifacts\publish\app\models\multilingual-e5-small  (embedding model for search by meaning, ~135 MB, cached in .cache\)
rem  Both executables share one folder and one copy of the libraries (~60 MB instead of ~165 MB as two single files);
rem  installer\Merge-Publish.ps1 fails the build if the two apps would need different versions of a shared file.
rem  The .NET runtime is NOT bundled: target machines need the .NET 10 Desktop Runtime (x64),
rem  which the Velopack setup installs from Microsoft when it is missing. ReadyToRun precompiles only the MailVault
rem  assemblies (Directory.Build.targets): libraries ship as published, keeping Microsoft's signature, because
rem  R2R-rewritten unsigned DLLs made Symantec SONAR quarantine the app. Startup is ~2 s either way.
rem
rem  Requirements: .NET 10 SDK. The packaging tool (vpk) is a project-local .NET tool (.config\dotnet-tools.json),
rem  restored by this script; nothing is installed globally.
rem ===========================================================================
rem No EnableDelayedExpansion: nothing needs it and it would strip "!" from paths.
setlocal EnableExtensions
cd /d "%~dp0"

set "CONFIG=Release"
set "RUN_TESTS=1"
set "MAKE_INSTALLER=1"
set "KEEP_PUBLISH=0"
set "RID=win-x64"
set "ROOT=%~dp0"
set "ARTIFACTS=%ROOT%artifacts"
set "PUBLISH=%ARTIFACTS%\publish"
set "REPO_URL=https://github.com/tubeoism/mailvault-mcp"

:parse
if "%~1"=="" goto :args_done
if /I "%~1"=="--skip-tests"   ( set "RUN_TESTS=0"      & shift & goto :parse )
if /I "%~1"=="--no-installer" ( set "MAKE_INSTALLER=0" & shift & goto :parse )
if /I "%~1"=="--keep-publish" ( set "KEEP_PUBLISH=1"   & shift & goto :parse )
if /I "%~1"=="--debug"       ( set "CONFIG=Debug"     & shift & goto :parse )
if /I "%~1"=="-h"     goto :usage
if /I "%~1"=="--help" goto :usage
echo Unknown option: %~1
goto :usage
:args_done

where dotnet >nul 2>&1 || ( echo [ERROR] .NET SDK not found. Install the .NET 10 SDK: https://dotnet.microsoft.com/download & exit /b 1 )

rem Version = VERSION file + git build metadata (see Directory.Build.targets)
for /f "usebackq tokens=1,2,3 delims=;" %%a in (`dotnet msbuild "src\MailVault.Core\MailVault.Core.csproj" -t:PrintVersion -nologo -v:m`) do (
    for /f "tokens=2 delims==" %%x in ("%%a") do set "VERSION=%%x"
    for /f "tokens=2 delims==" %%x in ("%%b") do set "FILEVERSION=%%x"
    for /f "tokens=2 delims==" %%x in ("%%c") do set "INFOVERSION=%%x"
)
if not defined VERSION set "VERSION=0.0.0"
if not defined FILEVERSION set "FILEVERSION=%VERSION%.0"
if not defined INFOVERSION set "INFOVERSION=%VERSION%"
rem File-name friendly version: drop the "+commit" build metadata
for /f "tokens=1 delims=+" %%x in ("%INFOVERSION%") do set "PKGVERSION=%%x"
echo.
echo === Mail Vault MCP %INFOVERSION% (%CONFIG%, %RID%) ===

echo.
echo [1/4] Restore and build
dotnet build MailVault.slnx -c %CONFIG% -nologo || goto :fail

if "%RUN_TESTS%"=="1" (
    echo.
    echo [2/4] Run tests
    dotnet test MailVault.slnx -c %CONFIG% --no-build -nologo || goto :fail
) else (
    echo.
    echo [2/4] Tests skipped
)

echo.
echo [3/4] Publish framework-dependent executables into one folder (ReadyToRun for MailVault assemblies; .NET 10 runtime not bundled)
if exist "%PUBLISH%" rmdir /s /q "%PUBLISH%"
dotnet publish "src\MailVault.Desktop\MailVault.Desktop.csproj" -c %CONFIG% -r %RID% --self-contained false ^
    -p:PublishReadyToRun=true -p:DebugType=None -o "%PUBLISH%\app" -nologo || goto :fail
dotnet publish "src\MailVault.Cli\MailVault.Cli.csproj" -c %CONFIG% -r %RID% --self-contained false ^
    -p:PublishReadyToRun=true -p:DebugType=None -o "%PUBLISH%\cli-staging" -nologo || goto :fail
rem Started from PowerShell 7, PSModulePath points Windows PowerShell 5.1 at the 7.x modules and built-in cmdlets
rem (Get-FileHash, Write-Host...) fail to load: let 5.1 rebuild its default module path.
set "PSModulePath="
powershell -NoProfile -ExecutionPolicy Bypass -File "installer\Merge-Publish.ps1" -Target "%PUBLISH%\app" -Source "%PUBLISH%\cli-staging" || goto :fail
rmdir /s /q "%PUBLISH%\cli-staging"
rem Search by meaning: the embedding model ships with the app (downloaded once at build time, pinned + SHA-256 checked).
powershell -NoProfile -ExecutionPolicy Bypass -File "installer\Get-Model.ps1" -Destination "%PUBLISH%\app\models\multilingual-e5-small" -Cache "%ROOT%.cache\models\multilingual-e5-small" || goto :fail
rem Code signing, only when a certificate is configured (see installer\Sign-Files.ps1); an unsigned build still works.
powershell -NoProfile -ExecutionPolicy Bypass -File "installer\Sign-Files.ps1" -Files "%PUBLISH%\app\mailvault.exe","%PUBLISH%\app\mailvault-mcp.exe","%PUBLISH%\app\mailvault.dll","%PUBLISH%\app\mailvault-mcp.dll","%PUBLISH%\app\MailVault.Core.dll","%PUBLISH%\app\MailVault.Ingestion.dll" || goto :fail
echo     %PUBLISH%\app\mailvault.exe
echo     %PUBLISH%\app\mailvault-mcp.exe

if "%MAKE_INSTALLER%"=="0" (
    echo.
    echo [4/4] Installer skipped
    goto :done
)

echo.
echo [4/4] Package with Velopack (setup + self-update packages)
dotnet tool restore >nul || goto :fail
set "VELO=%ARTIFACTS%\velopack"
if exist "%VELO%" rmdir /s /q "%VELO%"
rem The latest release (Beta included) from GitHub, so vpk can also build a small delta package. Offline or before the first
rem Velopack release this finds nothing and only the full package is built.
dotnet vpk download github --repoUrl %REPO_URL% --pre --outputDir "%VELO%" >nul 2>&1 || echo     no earlier release downloaded: full package only
rem With a certificate, vpk has the setup, the updater and the launcher signed while it packs: signing the setup afterwards
rem would leave Update.exe and the packages installed copies update from unsigned.
set "SIGN_ARGS="
set "SIGN_CMD=powershell -NoProfile -ExecutionPolicy Bypass -File installer\Sign-Files.ps1 -OwnOnly -Files {{file}}"
if defined MAILVAULT_SIGN_THUMBPRINT set SIGN_ARGS=--signTemplate "%SIGN_CMD%"
if defined MAILVAULT_SIGN_PFX set SIGN_ARGS=--signTemplate "%SIGN_CMD%"
dotnet vpk pack --packId MailVaultMCP --packVersion %PKGVERSION% --packDir "%PUBLISH%\app" --mainExe mailvault.exe ^
    --packTitle "Mail Vault MCP" --packAuthors "Tu Nguyen" --icon "assets\icon\MailVault.ico" ^
    --framework net10.0-x64-desktop --shortcuts StartMenuRoot %SIGN_ARGS% --outputDir "%VELO%" || goto :fail
if not exist "%ARTIFACTS%\installer" mkdir "%ARTIFACTS%\installer"
copy /y "%VELO%\MailVaultMCP-win-Setup.exe" "%ARTIFACTS%\installer\MailVault-MCP-Setup-%PKGVERSION%-x64.exe" >nul || goto :fail
echo     %ARTIFACTS%\installer\MailVault-MCP-Setup-%PKGVERSION%-x64.exe
echo     %VELO% - upload with scripts\publish-release.ps1
rem The packages hold everything: drop the intermediate publish folder (~200 MB with the model) unless asked to keep it.
if "%KEEP_PUBLISH%"=="0" (
    rmdir /s /q "%PUBLISH%"
    if exist "%PUBLISH%" ( echo [WARN] Could not remove %PUBLISH% - a file may be in use. ) else ( echo     Removed %PUBLISH% ^(use --keep-publish to keep it^) )
)

:done
echo.
echo === Build succeeded ===
endlocal
exit /b 0

:fail
set "RC=%errorlevel%"
if "%RC%"=="0" set "RC=1"
echo.
echo === Build FAILED (exit code %RC%) ===
endlocal & exit /b %RC%

:usage
echo Usage: build.bat [--skip-tests] [--no-installer] [--keep-publish] [--debug]
exit /b 2
