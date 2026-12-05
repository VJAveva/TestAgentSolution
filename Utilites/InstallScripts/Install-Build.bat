@echo off
setlocal EnableDelayedExpansion
REM ==============================================================
REM  Install-Build.bat - Silent System Platform install + monitoring
REM
REM  Keep these files in the SAME folder as this .bat:
REM    Monitor-SilentInstall.ps1   (watches the install)
REM    New-InstallReport.ps1       (HTML/JSON summary page)
REM    KnownInstallMessages.txt    (harmless messages, shown as WARN)
REM
REM  Usage:
REM    Install-Build.bat BuildPath [MachineName] [ResponsePath] [TimeoutMin] [switches]
REM
REM    BuildPath    - build drop root (contains Deliverables\...)
REM    MachineName  - default: this computer's name
REM    ResponsePath - folder with response_<MachineName>.txt
REM                   If left out, or the file is not there, these
REM                   folders are searched (first match wins):
REM                     1. ResponseFiles next to this script's folder
REM                     2. ResponseFiles inside this script's folder
REM                     3. C:\TestSetup\ResponseFiles
REM    TimeoutMin   - total time limit in minutes (default 50, never
REM                   less than 50 - a value below 50 is raised to 50)
REM
REM    Switches (anywhere after BuildPath):
REM    /ctrl:NAME   - controller machine; the summary page is copied to
REM                   \\NAME\c$\TestResults\<build>\Install\<machine>\
REM                   (or set the environment variable CONTROLLER_NODE)
REM    /stall:N     - stop when there is no progress for N minutes
REM                   (default 15)
REM    /exit10      - return 10 instead of 0 for "installed, restart
REM                   needed". Use it only when the caller treats 10 as
REM                   success; TestAgent today stops on any non-zero code.
REM
REM  Rules:
REM    - Setup.exe decides: 0, 3010 or 1641 with no failed component is
REM      a success, even when the time limit was reached at that moment.
REM    - Time limit: 50 min in total. While components install, also 25 min
REM      without progress (no new component or event, no install log
REM      growing, no Setup/msiexec CPU). Once components are in and Setup
REM      is finishing, only the total limit applies.
REM    - Messages in KnownInstallMessages.txt are WARN, never FAIL.
REM
REM  Exit codes:
REM    0  = success (also "restart needed" unless /exit10 is given)
REM    10 = success, restart needed (only with /exit10)
REM    1  = install failed
REM    2  = timed out / no progress - the install may still be running
REM    3  = something missing (build path, Setup.exe, response file or
REM         a script next to this batch)
REM    4  = installed, but the Configurator failed
REM    5  = every component installed, Setup.exe still finishing at the
REM         total limit; Configurator not run
REM
REM  Last line of the output, always:
REM    RESULT status=Success|SuccessReboot|Failed|TimedOut|PrereqMissing|InstalledSetupStillRunning
REM           machine=... build=... components=ok/total setup=...
REM           configurator=... duration=hh:mm:ss exit=N reason="..." log="..."
REM
REM  Note: no parenthesized if/else blocks are used, so paths
REM  containing "(x86)" cannot break the script.
REM ==============================================================

set "SCRIPT_DIR=%~dp0"

REM ---- Positional arguments and switches ----
set "BUILD_PATH="
set "MACHINE="
set "RESPONSE_ARG="
set "TIMEOUT_MIN="
set "STALL_MIN=25"
set "EXIT10=0"
set "CTRL=%CONTROLLER_NODE%"
set "_POS=0"
:ArgLoop
if "%~1"=="" goto :ArgsDone
set "_A=%~1"
if /I "!_A!"=="/exit10" set "EXIT10=1"&shift&goto :ArgLoop
if /I "!_A:~0,6!"=="/ctrl:" set "CTRL=!_A:~6!"&shift&goto :ArgLoop
if /I "!_A:~0,7!"=="/stall:" set "STALL_MIN=!_A:~7!"&shift&goto :ArgLoop
set /a "_POS+=1"
if !_POS! EQU 1 set "BUILD_PATH=!_A!"
if !_POS! EQU 2 set "MACHINE=!_A!"
if !_POS! EQU 3 set "RESPONSE_ARG=!_A!"
if !_POS! EQU 4 set "TIMEOUT_MIN=!_A!"
shift
goto :ArgLoop
:ArgsDone

if not defined BUILD_PATH goto :Usage
if "!BUILD_PATH:~-1!"=="\" set "BUILD_PATH=!BUILD_PATH:~0,-1!"
if not defined MACHINE set "MACHINE=%COMPUTERNAME%"
for %%B in ("!BUILD_PATH!") do set "BUILD_NAME=%%~nxB"

REM ---- Time limits: total never below 50 minutes ----
if not defined TIMEOUT_MIN set "TIMEOUT_MIN=50"
set "_TO_RAISED="
set /a "_TO=TIMEOUT_MIN" 2>nul
if !_TO! LSS 50 set "_TO_RAISED=!TIMEOUT_MIN!"
if !_TO! LSS 50 set "TIMEOUT_MIN=50"
set /a "_ST=STALL_MIN" 2>nul
if !_ST! LSS 5 set "STALL_MIN=25"

REM ---- Files next to this batch ----
set "MONITOR_PS1=!SCRIPT_DIR!Monitor-SilentInstall.ps1"
set "REPORT_PS1=!SCRIPT_DIR!New-InstallReport.ps1"
if not exist "!MONITOR_PS1!" set "MISSING_WHAT=Monitor-SilentInstall.ps1 not found next to this batch (!SCRIPT_DIR!)"
if not exist "!MONITOR_PS1!" goto :Missing

REM ---- Build path and Setup.exe (two possible folder names) ----
if not exist "!BUILD_PATH!\" set "MISSING_WHAT=Build path not found or not reachable: !BUILD_PATH!"
if not exist "!BUILD_PATH!\" goto :Missing
set "SP_PATH=!BUILD_PATH!\Deliverables\System Platform"
if not exist "!SP_PATH!\Setup.exe" set "SP_PATH=!BUILD_PATH!\Deliverables\AVEVA System Platform"
if not exist "!SP_PATH!\Setup.exe" set "MISSING_WHAT=Setup.exe not found under !BUILD_PATH!\Deliverables\System Platform or \AVEVA System Platform"
if not exist "!SP_PATH!\Setup.exe" goto :Missing

REM ---- Response file: argument folder first, then the usual folders ----
set "RESP_NAME=response_!MACHINE!.txt"
set "RESPONSE_FILE="
set "RESP_SEARCHED="
for %%D in ("!SCRIPT_DIR!..\ResponseFiles") do set "_RD1=%%~fD"
set "_RD2=!SCRIPT_DIR!ResponseFiles"
if defined RESPONSE_ARG call :TryRespDir "!RESPONSE_ARG!"
if not defined RESPONSE_FILE call :TryRespDir "!_RD1!"
if not defined RESPONSE_FILE call :TryRespDir "!_RD2!"
if not defined RESPONSE_FILE call :TryRespDir "C:\TestSetup\ResponseFiles"
if not defined RESPONSE_FILE set "MISSING_WHAT=Response file !RESP_NAME! not found in: !RESP_SEARCHED!"
if not defined RESPONSE_FILE goto :Missing

REM ---- Configurator ----
set "CFG=%CommonProgramFiles(x86)%\ArchestrA\Configurator.exe"
if not exist "!CFG!" set "CFG=C:\Program Files (x86)\Common Files\ArchestrA\Configurator.exe"

REM ---- Controller copy target ----
set "CTRL_DIR="
if defined CTRL set "CTRL_DIR=\\!CTRL!\c$\TestResults\!BUILD_NAME!\Install\!MACHINE!"

REM ---- Log file ----
set "LOG_DIR=C:\InstallLogs"
if not exist "!LOG_DIR!\" mkdir "!LOG_DIR!" >nul 2>&1
set "TS="
for /f %%T in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd_HHmmss"') do set "TS=%%T"
if not defined TS set "TS=%RANDOM%"
set "LOG=!LOG_DIR!\Install-Build_!TS!.log"
set "RESULT_JSON=!LOG_DIR!\InstallResult_!TS!.json"
set "CFG_FEATURES=Common Platform:ASBRuntime"
set "CFG_START=-"
set "CFG_END=-"

call :Log "=================================================="
call :Log "[INFO] INSTALL SYSTEM PLATFORM BUILD"
call :Log "[INFO] Machine  : !MACHINE!"
call :Log "[INFO] Build    : !BUILD_PATH!"
call :Log "[INFO] Setup    : !SP_PATH!\Setup.exe"
call :Log "[INFO] Response : !RESPONSE_FILE!"
call :Log "[INFO] Monitor  : !MONITOR_PS1!"
call :Log "[INFO] Limits   : !TIMEOUT_MIN! min total, !STALL_MIN! min without progress"
if defined _TO_RAISED call :Log "[INFO] Time limit !_TO_RAISED! min was raised to the minimum of 50 min"
if defined CTRL_DIR call :Log "[INFO] Copy to  : !CTRL_DIR!"
if not defined CTRL_DIR call :Log "[INFO] Copy to  : no controller given (/ctrl:NAME) - summary stays in !LOG_DIR!"
call :Log "[INFO] Log      : !LOG!"
call :Log "=================================================="

REM ==============================================================
REM  Clear pending-reboot flags (backed up first)
REM ==============================================================
call :Log "[STEP] Clearing pending reboot flags..."
set "SM_KEY=HKLM\SYSTEM\CurrentControlSet\Control\Session Manager"
reg query "!SM_KEY!" /v PendingFileRenameOperations >nul 2>&1
if errorlevel 1 goto :NoPFRO
reg export "!SM_KEY!" "!LOG_DIR!\SessionManager_backup_!TS!.reg" /y >nul 2>&1
reg delete "!SM_KEY!" /v PendingFileRenameOperations /f >nul 2>&1
call :Log "[PASS] PendingFileRenameOperations removed (backup: SessionManager_backup_!TS!.reg)"
:NoPFRO
set "WU_KEY=HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Services\Pending"
reg query "!WU_KEY!" >nul 2>&1
if errorlevel 1 goto :NoWU
reg export "!WU_KEY!" "!LOG_DIR!\WUPending_backup_!TS!.reg" /y >nul 2>&1
reg delete "!WU_KEY!" /f >nul 2>&1
call :Log "[PASS] WindowsUpdate\Services\Pending removed (backup: WUPending_backup_!TS!.reg)"
:NoWU
call :Log "[PASS] Pending reboot flags cleared"

REM ==============================================================
REM  Unblock build files (fixes security popup)
REM ==============================================================
call :Log "[STEP] Unblocking build path..."
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-ChildItem -LiteralPath '!BUILD_PATH!' -Recurse -File -ErrorAction SilentlyContinue | Unblock-File -ErrorAction SilentlyContinue" >nul 2>&1
call :Log "[PASS] Unblock completed"

REM ==============================================================
REM  Install + monitor
REM ==============================================================
call :Log "[STEP] Launching Setup.exe (background)..."
start "" /B "!SP_PATH!\Setup.exe" /silentnoreboot "!RESPONSE_FILE!"
call :Log "[PASS] Setup.exe launched"

REM ping instead of timeout: timeout fails in remote/service sessions
call :Log "[STEP] Waiting 120s for initialization..."
ping -n 121 127.0.0.1 >nul
call :Log "[PASS] Ready"

call :Log "[STEP] Starting monitor..."
powershell -NoProfile -ExecutionPolicy Bypass -File "!MONITOR_PS1!" -PollSeconds 15 -TimeoutMinutes !TIMEOUT_MIN! -StallMinutes !STALL_MIN! -LogDir "!LOG_DIR!" -ResultFile "!RESULT_JSON!" -BuildPath "!BUILD_PATH!" -ResponseFile "!RESPONSE_FILE!" -BatchLog "!LOG!"
set "MONITOR_EXIT=!ERRORLEVEL!"
call :Log "[INFO] Monitor exit code !MONITOR_EXIT!"
set "REBOOT=0"
if "!MONITOR_EXIT!"=="3010" set "REBOOT=1"
if "!MONITOR_EXIT!"=="2" goto :TimedOut
if "!MONITOR_EXIT!"=="5" goto :StillFinishing
if "!MONITOR_EXIT!"=="0" goto :RunConfigurator
if "!MONITOR_EXIT!"=="3010" goto :RunConfigurator
goto :InstallFailed

REM ==============================================================
REM  Silent Configurator (only after a successful install)
REM ==============================================================
:RunConfigurator
if not exist "!CFG!" goto :NoConfigurator
call :Log "[STEP] Running Configurator..."
set "_t=%TIME: =0%"
set "CFG_START=!_t:~0,8!"
"!CFG!" /silent=true /action=add /feature="!CFG_FEATURES!" /response="!RESPONSE_FILE!" >>"!LOG!" 2>&1
set "CFG_RC=!ERRORLEVEL!"
set "_t=!TIME: =0!"
set "CFG_END=!_t:~0,8!"
call :Log "[INFO] Configurator exit code !CFG_RC!"
if "!CFG_RC!"=="3010" set "REBOOT=1"
if "!CFG_RC!"=="3010" goto :ConfigOk
if not "!CFG_RC!"=="0" goto :ConfigFailed
:ConfigOk
call :Log "[PASS] Configurator done"
goto :Success

:NoConfigurator
call :Log "[WARN] Configurator not found: !CFG! - skipped"
set "CFG_RC=-"
goto :Success

:Success
set "FINAL=0"
if "!REBOOT!"=="1" if "!EXIT10!"=="1" set "FINAL=10"
if "!REBOOT!"=="1" call :Log "[PASS] BUILD INSTALLED on !MACHINE! - RESTART NEEDED (exit code !FINAL!; the next step restarts the machine)"
if "!REBOOT!"=="0" call :Log "[PASS] BUILD INSTALLED on !MACHINE!"
if "!CFG_RC!"=="-" call :Report Skipped - "Configurator.exe not found" !FINAL!
if not "!CFG_RC!"=="-" call :Report Pass !CFG_RC! - !FINAL!
exit /b !FINAL!

:ConfigFailed
call :Log "[FAIL] Configurator FAILED (exit code !CFG_RC!) - build is installed but not configured"
call :Report Fail !CFG_RC! - 4
exit /b 4

:TimedOut
call :Log "[FAIL] Install did not finish within the limits - it may still be running. Configurator skipped"
call :Report Skipped - "install did not finish" 2
exit /b 2

REM Every component is in; Setup.exe is still finishing. Run nothing that could disturb it.
:StillFinishing
call :Log "[WARN] All components installed, Setup.exe still finishing at !TIMEOUT_MIN! min. Configurator skipped"
call :Report Skipped - "Setup.exe still finishing" 5
exit /b 5

:InstallFailed
call :Log "[FAIL] BUILD INSTALLATION FAILED on !MACHINE! - Configurator skipped"
call :Report Skipped - "install did not succeed" 1
exit /b 1

REM ==============================================================
REM  Errors before the install starts (exit 3)
REM ==============================================================
:Usage
echo [FAIL] Usage: Install-Build.bat BuildPath [MachineName] [ResponsePath] [TimeoutMin] [/ctrl:NAME] [/stall:N] [/exit10]
set "MISSING_WHAT=no build path given"
goto :MissingResult

:Missing
echo [FAIL] !MISSING_WHAT!
:MissingResult
if not defined MACHINE set "MACHINE=%COMPUTERNAME%"
if not defined BUILD_NAME set "BUILD_NAME=-"
echo RESULT status=PrereqMissing machine=!MACHINE! build=!BUILD_NAME! components=0/0 setup=- configurator=NotRun duration=00:00:00 exit=3 reason="!MISSING_WHAT!" log="-"
exit /b 3

REM --------------------------------------------------------------
REM  :Report Status CfgExitCode Note FinalExitCode
REM    Adds the Configurator result and final exit code to the summary
REM    page, prints the status table, copies the page to the controller
REM    and prints the RESULT line (always the last line).
REM    Use - for "no value".
REM --------------------------------------------------------------
:Report
set "_cd=-"
if defined CTRL_DIR set "_cd=!CTRL_DIR!"
if not exist "!REPORT_PS1!" goto :ReportFallback
if not exist "!RESULT_JSON!" goto :ReportFallback
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "!REPORT_PS1!" -ResultJson "!RESULT_JSON!" -ConfiguratorStatus %~1 -ConfiguratorExit "%~2" -ConfiguratorStart "!CFG_START!" -ConfiguratorEnd "!CFG_END!" -ConfiguratorFeatures "!CFG_FEATURES!" -ConfiguratorResponse "!RESPONSE_FILE!" -ConfiguratorNote "%~3" -FinalExitCode %~4 -CopyTo "!_cd!" -PrintStatus -ResultLine
exit /b 0
:ReportFallback
REM No summary page possible (monitor did not write its result) - still print the RESULT line
set "_st=Failed"
if "%~4"=="0" set "_st=Success"
if "%~4"=="10" set "_st=SuccessReboot"
if "%~4"=="2" set "_st=TimedOut"
echo RESULT status=!_st! machine=!MACHINE! build=!BUILD_NAME! components=?/? setup=- configurator=%~1 duration=- exit=%~4 reason="no result file from the monitor" log="!LOG!"
exit /b 0

REM --------------------------------------------------------------
REM  :TryRespDir Folder - sets RESPONSE_FILE if response_<MACHINE>.txt is there
REM --------------------------------------------------------------
:TryRespDir
set "_TD=%~1"
if "!_TD:~-1!"=="\" set "_TD=!_TD:~0,-1!"
if defined RESP_SEARCHED set "RESP_SEARCHED=!RESP_SEARCHED! ; "
set "RESP_SEARCHED=!RESP_SEARCHED!!_TD!"
if exist "!_TD!\!RESP_NAME!" set "RESPONSE_FILE=!_TD!\!RESP_NAME!"
exit /b 0

REM --------------------------------------------------------------
REM  :Log "message"  - writes to console and log file
REM --------------------------------------------------------------
:Log
set "_MSG=%~1"
echo(!_MSG!
>>"!LOG!" echo [%DATE% %TIME%] !_MSG!
exit /b 0
