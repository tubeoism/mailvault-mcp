@echo off
rem Mail Vault CLI - cut a release: bump VERSION from Conventional Commits, update CHANGELOG.md, commit and tag vX.Y.Z.
rem Usage: release.bat [auto|patch|minor|major] [-DryRun] [-NoTag]
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\release.ps1" %*
exit /b %errorlevel%
