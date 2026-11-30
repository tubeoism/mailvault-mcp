@echo off
rem Mail Vault MCP - cut a release: bump VERSION from Conventional Commits, update CHANGELOG.md, commit and tag vX.Y.Z.
rem Usage: release.bat [auto|patch|minor|major] [-DryRun] [-NoTag]
setlocal
cd /d "%~dp0"
rem Started from PowerShell 7, PSModulePath points Windows PowerShell 5.1 at the 7.x modules and built-in cmdlets
rem (Write-Host, Get-Date...) fail to load: let 5.1 rebuild its default module path.
set "PSModulePath="
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\release.ps1" %*
exit /b %errorlevel%
