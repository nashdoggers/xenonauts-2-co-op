@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Read-only check of this PC and of the link to the other player. Changes nothing.
title Co-op connection check
set "CC_SCRIPT=%~dp0Tools\check.ps1"
set "CC_PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if not exist "%CC_SCRIPT%" goto :unzip
if not exist "%CC_PS%" goto :broken
"%CC_PS%" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%CC_SCRIPT%" %*
if %errorlevel% equ 0 exit /b 0
if %errorlevel% equ 3 exit /b 3
:broken
echo.
echo The check could not run on this PC. Nothing was changed.
echo You can still play: go on with Start-Coop-Test.cmd. You can report this on the mod's GitHub page.
pause
exit /b 1
:unzip
echo Part of this folder is missing. Right-click the zip, choose Extract All,
echo then run Check-Connection.cmd from the extracted folder.
pause
exit /b 1
