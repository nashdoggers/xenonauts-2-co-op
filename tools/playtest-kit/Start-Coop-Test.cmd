@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Starts Xenonauts 2 through Steam with its own profile inside this folder. The co-op campaign is saved in it.
rem Does not touch normal campaigns, Steam settings, the firewall or the network.
set "CC_PROFILE=%~dp0Profile"
set "CC_PACK=%CC_PROFILE%\Mods\@PACK@"
set "CC_MANIFEST=%CC_PACK%\manifest.json"
set "CC_MOD=%CC_PACK%\assembly\common\@DLL@"
set "CC_FILE=%CC_MANIFEST%"
call :verify "@MANIFEST_SHA256@" || goto :files
set "CC_FILE=%CC_MOD%"
call :verify "@DLL_SHA256@" || goto :files
set "CC_STEAM="
for /f "tokens=2,*" %%T in ('reg query "HKCU\Software\Valve\Steam" /v SteamExe 2^>nul') do if /i "%%T"=="REG_SZ" set "CC_STEAM=%%U"
if not defined CC_STEAM goto :steam
if not exist "%CC_STEAM%" goto :steam
echo Files verified: @LABEL@, for Xenonauts 2 7.29.0.
if /i "%~1"=="/check" (
  echo Check only: nothing was started or changed.
  exit /b 0
)
tasklist /fi "IMAGENAME eq Xenonauts2.exe" /nh 2>nul | findstr /i /l /c:"Xenonauts2.exe" >nul
if not errorlevel 1 goto :busy
rem The mod is enabled only in this folder's profile. Rewritten each time in case the folder moved.
powershell.exe -NoLogo -NoProfile -NonInteractive -Command "$ErrorActionPreference='Stop'; $d=Join-Path $env:CC_PROFILE 'Settings'; [void][IO.Directory]::CreateDirectory($d); $j=@{Packs=@(@{UID='@UID@';Path=$env:CC_PACK.Replace('\','/');Enabled=$true},@{UID='7409d306-8813-4ae2-b2e2-8e94d4dc39f1';Path='xenonauts';Enabled=$true})} | ConvertTo-Json -Depth 4; [IO.File]::WriteAllText((Join-Path $d 'contentpacks.json'),$j,(New-Object Text.UTF8Encoding $false))"
if errorlevel 1 goto :profile
rem Keep the last game log: the game overwrites it, and it is the only record of a crash.
if exist "%CC_PROFILE%\Player.log" move /y "%CC_PROFILE%\Player.log" "%CC_PROFILE%\Player-previous.log" >nul
echo Starting Xenonauts 2 through Steam.
echo If Steam asks about launching with custom arguments, choose Continue.
start "" "%CC_STEAM%" -applaunch 538030 "-localGameFolder=%CC_PROFILE%" -startScreen=MainMenu -x2coop.secondBase=1 -logFile "%CC_PROFILE%\Player.log"
echo Waiting for the game to start. This can take two minutes if Steam was closed.
set "CC_TRY=0"
:wait
if exist "%CC_PROFILE%\Player.log" goto :started
set /a CC_TRY+=1 >nul
if %CC_TRY% geq 150 goto :nostart
ping -n 2 127.0.0.1 >nul
goto :wait
:started
echo The game has started. You can close this window.
pause
exit /b 0

:verify
rem The path stays in a variable: CALL would mangle % and ^ in it.
if not exist "%CC_FILE%" exit /b 1
for /f "usebackq tokens=*" %%H in (`certutil -hashfile "%CC_FILE%" SHA256 2^>nul`) do if /i "%%H"=="%~1" exit /b 0
exit /b 1
:files
echo The mod files are missing or changed, or the folder name is too long.
echo Extract the whole zip to C:\X2Coop and try again.
echo Played before? Your campaign is in Profile\Saves in the old folder. Do not delete it.
goto :fail
:steam
echo Steam was not found for this Windows user. Nothing was changed.
goto :fail
:busy
echo Xenonauts 2 is already running. Close it first, then run this again.
goto :fail
:nostart
echo The game has not started yet. Look for a Steam window asking a question or updating the game.
echo If Steam was closed, sign in, wait for its library to open, then run this again.
goto :fail
:profile
echo Could not prepare the co-op folder. Extract the zip to C:\X2Coop and try again.
echo Played before? Your campaign is in Profile\Saves in the old folder. Do not delete it.
:fail
if /i not "%~1"=="/check" pause
exit /b 1
