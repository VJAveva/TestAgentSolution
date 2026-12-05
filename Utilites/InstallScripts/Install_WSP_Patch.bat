@echo off
setlocal EnableDelayedExpansion
REM ==============================================================
REM  Install_WSP_Patch.bat
REM  Installs a System Platform patch silently (no reboot, no
REM  configurator) and monitors it live.
REM
REM  Original author: Siva Thota - AppServer
REM
REM  Keep Monitor-PatchInstall.ps1 and New-InstallReport.ps1 in the
REM  SAME folder as this .bat.
REM
REM  Report: C:\InstallLogs\PatchReport_<time>.html (and
REM  PatchReport_Latest.html) - email-ready, includes the Configurator.
REM
REM  What it does:
REM    1. Checks arguments, admin rights, patch folder and setup file
REM    2. Clears "reboot pending" flags so setup does not refuse
REM       to run (backs them up to a .reg file first)
REM    3. Runs the patch through Monitor-PatchInstall.ps1, which
REM       prints one timeline from the Patch Manager logs, the MSI
REM       log and Event Viewer, and decides the result
REM    4. If the patch succeeded: runs the silent Configurator with
REM       the machine's response file (response_<MACHINE>.txt)
REM
REM  Keep KnownInstallMessages.txt next to this batch as well: the
REM  messages listed there are shown as WARN, never as FAIL.
REM
REM  Usage (any form):
REM    Install_WSP_Patch.bat Folder SetupExe [TimeoutMin] [switches]
REM    Install_WSP_Patch.bat "FullPathToSetup.exe" [switches]
REM      Folder = build root OR ...\Deliverables\System Platform,
REM      quotes optional, doubled backslashes (\\) are fixed.
REM      A number after the exe = total time limit in minutes
REM      (default 90, never less than 50).
REM
REM    Switches:
REM    /ctrl:NAME  - controller machine; the summary page is copied to
REM                  \\NAME\c$\TestResults\<build>\Patch\<machine>\
REM                  (or set the environment variable CONTROLLER_NODE)
REM    /stall:N    - stop when there is no progress for N minutes
REM                  (default 15)
REM    /exit10     - return 10 instead of 0 for "installed, restart
REM                  needed" (only when the caller treats 10 as success)
REM    /keep3010   - return the real 3010 instead (old behaviour)
REM    A folder after the exe that holds response_<MACHINE>.txt is used
REM    for the Configurator. Any other folder = Setup /List mode.
REM
REM    Reboot: this script never restarts the machine.
REM
REM  Optional settings (set before calling):
REM    PATCH_TIMEOUT_MIN      total time limit in minutes (default 90)
REM    CONFIG_RESPONSE_DIR    folder with response_<MACHINE>.txt
REM    CONFIGURE_AFTER_PATCH  1 = run Configurator (default), 0 = skip
REM
REM  Examples:
REM    Install_WSP_Patch.bat \\server\drop\P01 SP2023R2SP2_Patch01.exe /ctrl:jvgr22
REM
REM  Exit codes:
REM    0  = success (also "restart needed" unless /exit10 or /keep3010)
REM    10 = success, restart needed (only with /exit10)
REM    1  = patch failed (or nothing was installed)
REM    2  = timed out / no progress - may still be running
REM    3  = something missing (setup file, patch folder, monitor,
REM         Configurator, response file, admin rights)
REM    4  = patch installed, but the Configurator failed
REM
REM  Last line of the output, always:
REM    RESULT status=Success|SuccessReboot|Failed|TimedOut|PrereqMissing
REM           machine=... build=... components=ok/total setup=...
REM           configurator=... duration=hh:mm:ss exit=N reason="..." log="..."
REM
REM  Note: no parenthesized if/else blocks are used, so paths
REM  containing "(x86)" or other brackets cannot break the script.
REM ==============================================================

REM shift below also moves %0, so remember this script's folder first
set "SCRIPT_DIR=%~dp0"
if "%~1"=="" goto :Usage

set "STALL_MIN=15"
set "EXIT10=0"
set "CTRL=%CONTROLLER_NODE%"
set "SETUP_EXE="
set "RESP_DIR="
REM Default: success + reboot required returns 0 (TestAgent-friendly).
REM /keep3010 returns the real 3010 instead. /ok3010 is still accepted.
set "OK3010=1"
set "TIMEOUT_ARG="
set "IGNORED_ARGS="
set "_PRE="
set "_EXE="

REM ---- Read the arguments one by one ----
REM  Words before the .exe word = folder (spaces allowed, no quotes needed)
REM  The word ending in .exe    = setup file (name or full path)
REM  A number after the .exe    = timeout in minutes
REM  /keep3010                  = return the real 3010 (default: 0)
REM  Any other word after .exe  = response folder
:ArgLoop
if "%~1"=="" goto :ArgsDone
set "_A=%~1"
if /I "!_A!"=="/ok3010" set "OK3010=1"&shift&goto :ArgLoop
if /I "!_A!"=="/keep3010" set "OK3010=0"&shift&goto :ArgLoop
if /I "!_A!"=="/exit10" set "EXIT10=1"&shift&goto :ArgLoop
if /I "!_A:~0,6!"=="/ctrl:" set "CTRL=!_A:~6!"&shift&goto :ArgLoop
if /I "!_A:~0,7!"=="/stall:" set "STALL_MIN=!_A:~7!"&shift&goto :ArgLoop
if not defined _A shift&goto :ArgLoop
REM all digits? remove every digit - nothing left means it is a number
set "_D=!_A!"
for %%c in (0 1 2 3 4 5 6 7 8 9) do set "_D=!_D:%%c=!"
if defined _EXE if not defined _D set "TIMEOUT_ARG=!_A!"&shift&goto :ArgLoop
REM a response folder must be a path (contains \ or :), anything else is ignored
set "_IsPath=0"
if not "!_A:\=!"=="!_A!" set "_IsPath=1"
if not "!_A::=!"=="!_A!" set "_IsPath=1"
if defined _EXE if "!_IsPath!"=="1" set "RESP_DIR=!_A!"&shift&goto :ArgLoop
if defined _EXE set "IGNORED_ARGS=!IGNORED_ARGS! !_A!"&shift&goto :ArgLoop
if /I "!_A:~-4!"==".exe" set "_EXE=!_A!"&shift&goto :ArgLoop
if defined _PRE set "_PRE=!_PRE! !_A!"
if not defined _PRE set "_PRE=!_A!"
shift
goto :ArgLoop
:ArgsDone

if not defined _EXE goto :BadArgs

REM Fix doubled backslashes (\\server\\share\\x -> \\server\share\x)
call :FixSlashes _PRE
call :FixSlashes _EXE
if defined _PRE if "!_PRE:~-1!"=="\" set "_PRE=!_PRE:~0,-1!"

REM Work out the full setup path - first one that exists wins:
REM  1. exe word on its own        (quoted full path)
REM  2. folder + space + exe word  (unquoted full path split at a space)
REM  3. folder \ exe               (folder is ...\System Platform)
REM  4. folder \Deliverables\System Platform\ exe   (folder is the build root)
if not defined _PRE if exist "!_EXE!" set "SETUP_EXE=!_EXE!"
if not defined SETUP_EXE if defined _PRE if exist "!_PRE! !_EXE!" set "SETUP_EXE=!_PRE! !_EXE!"
if not defined SETUP_EXE if defined _PRE if exist "!_PRE!\!_EXE!" set "SETUP_EXE=!_PRE!\!_EXE!"
if not defined SETUP_EXE if defined _PRE if exist "!_PRE!\Deliverables\System Platform\!_EXE!" set "SETUP_EXE=!_PRE!\Deliverables\System Platform\!_EXE!"
REM Nothing found: keep the most likely path so the error message shows it
if not defined SETUP_EXE if defined _PRE set "SETUP_EXE=!_PRE!\!_EXE!"
if not defined SETUP_EXE set "SETUP_EXE=!_EXE!"

REM Patch folder = the folder that contains the setup exe
for %%F in ("!SETUP_EXE!") do set "PATCH_DIR=%%~dpF"
if "!PATCH_DIR:~-1!"=="\" set "PATCH_DIR=!PATCH_DIR:~0,-1!"

set "MONITOR_PS1=!SCRIPT_DIR!Monitor-PatchInstall.ps1"
set "TIMEOUT_MIN=%PATCH_TIMEOUT_MIN%"
if not defined TIMEOUT_MIN set "TIMEOUT_MIN=90"
if defined TIMEOUT_ARG set "TIMEOUT_MIN=!TIMEOUT_ARG!"
REM total limit never below 50 minutes; stall check at least 5
set "_TO_RAISED="
set /a "_TO=TIMEOUT_MIN" 2>nul
if !_TO! LSS 50 set "_TO_RAISED=!TIMEOUT_MIN!"
if !_TO! LSS 50 set "TIMEOUT_MIN=50"
set /a "_ST=STALL_MIN" 2>nul
if !_ST! LSS 5 set "STALL_MIN=15"

REM Build name = the folder two levels above the setup file
REM (...\<build>\Deliverables\System Platform\setup.exe)
set "BUILD_NAME="
for %%B in ("!PATCH_DIR!\..\..") do set "BUILD_NAME=%%~nxB"
set "CTRL_DIR="
if defined CTRL if defined BUILD_NAME set "CTRL_DIR=\\!CTRL!\c$\TestResults\!BUILD_NAME!\Patch\%COMPUTERNAME%"

REM ---- Configurator (runs after a successful patch) ----
set "RUN_CONFIG=%CONFIGURE_AFTER_PATCH%"
if not defined RUN_CONFIG set "RUN_CONFIG=1"
REM Response file response_<MACHINE>.txt - first folder that has it wins:
REM   1. CONFIG_RESPONSE_DIR (if set)
REM   2. ResponseFiles next to this script's folder (..\ResponseFiles)
REM   3. ResponseFiles inside this script's folder
REM   4. C:\TestSetup\ResponseFiles
set "CFG_RESP_NAME=response_%COMPUTERNAME%.txt"
set "CFG_RESP="
set "CFG_SEARCHED="
for %%D in ("!SCRIPT_DIR!..\ResponseFiles") do set "_RD2=%%~fD"
set "_RD3=!SCRIPT_DIR!ResponseFiles"
REM A folder passed on the command line that holds response_<MACHINE>.txt
REM is the Configurator's folder (e.g. TestAgent [_Response]). Use it
REM for the Configurator and do NOT switch the patch to /List mode.
set "_CFG_FROM_ARG="
if defined RESP_DIR if exist "!RESP_DIR!\!CFG_RESP_NAME!" set "_CFG_FROM_ARG=!RESP_DIR!"
if defined _CFG_FROM_ARG set "RESP_DIR="
if defined _CFG_FROM_ARG call :TryRespDir "!_CFG_FROM_ARG!"
if defined CONFIG_RESPONSE_DIR if not defined CFG_RESP call :TryRespDir "%CONFIG_RESPONSE_DIR%"
if not defined CFG_RESP call :TryRespDir "!_RD2!"
if not defined CFG_RESP call :TryRespDir "!_RD3!"
if not defined CFG_RESP call :TryRespDir "C:\TestSetup\ResponseFiles"
set "CFG_EXE=%CommonProgramFiles(x86)%\ArchestrA\Configurator.exe"
if not exist "!CFG_EXE!" set "CFG_EXE=C:\Program Files (x86)\Common Files\ArchestrA\Configurator.exe"
set "CFG_FEATURES=Common Platform:ASBRuntime"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA System Platform:ApplicationServerGrpc"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA Historian:Historian"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA Historian:Security"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA Historian:Search"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA Historian:Extensions"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA System Platform:Bootstrap"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA System Monitor:Alert Email Server"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA InTouch HMI:InTouchRegistration"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA Web Client:Role Management"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA Web Client:Settings"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA Enterprise Licensing:Secure Setting"
set "CFG_FEATURES=!CFG_FEATURES!,AVEVA Enterprise Licensing:LicAPI2"
set "CFG_FEATURES=!CFG_FEATURES!,Common Platform:LicenseModePlugin"
set "CFG_FEATURES=!CFG_FEATURES!,Common Platform:AimFidps"

REM ---- Log file ----
set "LOG_DIR=C:\InstallLogs"
if not exist "!LOG_DIR!\" mkdir "!LOG_DIR!" >nul 2>&1
set "TS="
for /f %%T in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd_HHmmss"') do set "TS=%%T"
if not defined TS set "TS=%RANDOM%"
set "LOG=!LOG_DIR!\Install_WSP_Patch_!TS!.log"
set "RESULT_JSON=!LOG_DIR!\PatchResult_!TS!.json"
set "REPORT_PS1=!SCRIPT_DIR!New-InstallReport.ps1"
set "CFG_START=-"
set "CFG_END=-"

call :Log "=================================================="
call :Log "[INFO] INSTALL SYSTEM PLATFORM PATCH"
call :Log "[INFO] Machine  : %COMPUTERNAME%"
call :Log "[INFO] Setup    : !SETUP_EXE!"
if defined RESP_DIR call :Log "[INFO] Patch list: !RESP_DIR!\response_R2patch.txt (Setup /List mode)"
if defined _CFG_FROM_ARG call :Log "[INFO] Folder argument holds !CFG_RESP_NAME! - used for the Configurator only"
call :Log "[INFO] Monitor  : !MONITOR_PS1!"
call :Log "[INFO] Limits   : !TIMEOUT_MIN! min total, !STALL_MIN! min without progress"
if defined _TO_RAISED call :Log "[INFO] Time limit !_TO_RAISED! min was raised to the minimum of 50 min"
if "!EXIT10!"=="1" call :Log "[INFO] Reboot   : not done here - restart needed is returned as 10 (/exit10)"
if "!EXIT10!"=="0" if "!OK3010!"=="1" call :Log "[INFO] Reboot   : not done here - restart needed is returned as 0, the caller restarts the machine"
if "!EXIT10!"=="0" if "!OK3010!"=="0" call :Log "[INFO] Reboot   : not done here - 3010 is returned as is (/keep3010)"
if defined CTRL_DIR call :Log "[INFO] Copy to  : !CTRL_DIR!"
if not defined CTRL_DIR call :Log "[INFO] Copy to  : no controller given (/ctrl:NAME) - summary stays in !LOG_DIR!"
if defined IGNORED_ARGS call :Log "[INFO] Ignored  :!IGNORED_ARGS!"
if "!RUN_CONFIG!"=="1" call :Log "[INFO] Configure: !CFG_RESP!"
if not "!RUN_CONFIG!"=="1" call :Log "[INFO] Configure: skipped (CONFIGURE_AFTER_PATCH=!RUN_CONFIG!)"
call :Log "[INFO] Log      : !LOG!"
call :Log "=================================================="

REM ---- Checks ----
net session >nul 2>&1
if errorlevel 1 goto :NotAdmin
if not exist "!PATCH_DIR!\" goto :NoPatchDir
if not exist "!SETUP_EXE!" goto :NoSetup
if not exist "!MONITOR_PS1!" goto :NoMonitor
REM Check configurator inputs now, not after a long patch install
if "!RUN_CONFIG!"=="1" if not exist "!CFG_EXE!" goto :NoCfgExe
if "!RUN_CONFIG!"=="1" if not defined CFG_RESP goto :NoCfgResp
call :Log "[PASS] Admin rights, patch folder, setup file and monitor found"
if "!RUN_CONFIG!"=="1" call :Log "[PASS] Configurator and response file found"

REM ==============================================================
REM  Clear "reboot pending" flags (backed up first)
REM ==============================================================
call :Log "[STEP] Clearing pending-reboot flags"

set "SM_KEY=HKLM\SYSTEM\CurrentControlSet\Control\Session Manager"
reg query "!SM_KEY!" /v PendingFileRenameOperations >nul 2>&1
if errorlevel 1 goto :NoPFRO
reg export "!SM_KEY!" "!LOG_DIR!\SessionManager_backup_!TS!.reg" /y >nul 2>&1
reg delete "!SM_KEY!" /v PendingFileRenameOperations /f >>"!LOG!" 2>&1
call :Log "[PASS] PendingFileRenameOperations removed (backup: SessionManager_backup_!TS!.reg)"
goto :CheckWU
:NoPFRO
call :Log "[INFO] PendingFileRenameOperations not set - nothing to clear"

:CheckWU
set "WU_KEY=HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Services\Pending"
reg query "!WU_KEY!" >nul 2>&1
if errorlevel 1 goto :NoWU
reg export "!WU_KEY!" "!LOG_DIR!\WUPending_backup_!TS!.reg" /y >nul 2>&1
reg delete "!WU_KEY!" /f >>"!LOG!" 2>&1
call :Log "[PASS] WindowsUpdate\Services\Pending removed (backup: WUPending_backup_!TS!.reg)"
goto :Unblock
:NoWU
call :Log "[INFO] WindowsUpdate\Services\Pending not present - nothing to clear"

:Unblock
REM Remove the "downloaded from internet" mark so no security prompt appears
powershell -NoProfile -ExecutionPolicy Bypass -Command "Unblock-File -LiteralPath '!SETUP_EXE!' -ErrorAction SilentlyContinue" >nul 2>&1

REM ==============================================================
REM  Install + monitor
REM ==============================================================
if defined RESP_DIR goto :InstallWithResponse

call :Log "[STEP] Installing patch and monitoring - output follows"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "!MONITOR_PS1!" -SetupExe "!SETUP_EXE!" -TimeoutMinutes !TIMEOUT_MIN! -StallMinutes !STALL_MIN! -LogDir "!LOG_DIR!" -ResultFile "!RESULT_JSON!" -BatchLog "!LOG!"
set "RC=!ERRORLEVEL!"
goto :CheckResult

:InstallWithResponse
if not exist "!RESP_DIR!\" mkdir "!RESP_DIR!" >nul 2>&1
set "RESP=!RESP_DIR!\response_R2patch.txt"
if exist "!RESP!" del /q "!RESP!" >nul 2>&1
call :Log "[STEP] Creating response file: !RESP!"
pushd "!PATCH_DIR!" || goto :NoPatchDir
"!SETUP_EXE!" /List /filename:"!RESP!" >>"!LOG!" 2>&1
popd
REM Setup may hand the work to a child process and return at once -
REM wait up to 2 minutes for the file to appear.
set /a "_W=0"
:WaitResp
if exist "!RESP!" goto :RespReady
if !_W! GEQ 24 goto :NoResponse
set /a "_W+=1"
ping -n 6 127.0.0.1 >nul
goto :WaitResp
:RespReady
call :Log "[PASS] Response file created"
call :Log "[STEP] Installing patch with response file and monitoring - output follows"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "!MONITOR_PS1!" -SetupExe "!SETUP_EXE!" -ResponseFile "!RESP!" -TimeoutMinutes !TIMEOUT_MIN! -StallMinutes !STALL_MIN! -LogDir "!LOG_DIR!" -ResultFile "!RESULT_JSON!" -BatchLog "!LOG!"
set "RC=!ERRORLEVEL!"

REM ==============================================================
REM  Result (exit code comes from the monitor)
REM ==============================================================
:CheckResult
call :Log "[INFO] Monitor exit code !RC!"
set "CFG_ST=Skipped"
set "CFG_X=-"
set "CFG_NOTE=-"
set "CFG_RC="
if "!RC!"=="0"    goto :Done
if "!RC!"=="3010" goto :DoneReboot
if "!RC!"=="2"    goto :TimedOut
if "!RC!"=="3"    goto :NothingInstalled
call :Log "[FAIL] Patch install FAILED on %COMPUTERNAME% - see the FAILURES list above"
call :Report Skipped - "patch failed" 1
exit /b 1

:Done
call :Log "[PASS] Patch installed on %COMPUTERNAME%"
set "FINAL_RC=0"
goto :Configure

:DoneReboot
call :Log "[PASS] Patch installed on %COMPUTERNAME% - RESTART NEEDED"
set "FINAL_RC=3010"
goto :Configure

REM ==============================================================
REM  Silent Configurator (only after a successful patch)
REM ==============================================================
:Configure
if not "!RUN_CONFIG!"=="1" set "CFG_NOTE=turned off (CONFIGURE_AFTER_PATCH=!RUN_CONFIG!)"
if not "!RUN_CONFIG!"=="1" goto :Finish
call :Log "[STEP] Running Configurator (silent)"
call :Log "[INFO] Features : !CFG_FEATURES!"
call :Log "[INFO] Started at %TIME% - this can take a while"
set "_t=%TIME: =0%"
set "CFG_START=!_t:~0,8!"
"!CFG_EXE!" /silent=true /action=add /feature="!CFG_FEATURES!" /response="!CFG_RESP!" >>"!LOG!" 2>&1
set "CFG_RC=!ERRORLEVEL!"
set "_t=!TIME: =0!"
set "CFG_END=!_t:~0,8!"
call :Log "[INFO] Configurator finished at %TIME% - exit code !CFG_RC!"
if "!CFG_RC!"=="3010" set "FINAL_RC=3010"
if "!CFG_RC!"=="3010" goto :CfgOk
if not "!CFG_RC!"=="0" goto :CfgFailed
:CfgOk
call :Log "[PASS] Configuration completed on %COMPUTERNAME%"
set "CFG_ST=Pass"
set "CFG_X=!CFG_RC!"

:Finish
REM restart needed: 0 by default, 10 with /exit10, 3010 with /keep3010
if "!FINAL_RC!"=="3010" if "!EXIT10!"=="1" set "FINAL_RC=10"
if "!FINAL_RC!"=="3010" if "!OK3010!"=="1" set "FINAL_RC=0"
set "_RB=0"
if "!RC!"=="3010" set "_RB=1"
if "!CFG_RC!"=="3010" set "_RB=1"
if "!_RB!"=="1" call :Log "[PASS] Patch and configuration OK - RESTART NEEDED. Exit code !FINAL_RC! so the next step (restart) runs"
call :Report !CFG_ST! !CFG_X! "!CFG_NOTE!" !FINAL_RC!
exit /b !FINAL_RC!

:CfgFailed
call :Log "[FAIL] Configurator FAILED on %COMPUTERNAME% (exit code !CFG_RC!) - the patch itself is installed"
call :Report Fail !CFG_RC! - 4
exit /b 4

:TimedOut
call :Log "[FAIL] Patch install did not finish within the limits on %COMPUTERNAME% - it may still be running"
call :Report Skipped - "patch did not finish" 2
exit /b 2

:NothingInstalled
call :Log "[FAIL] No patch was installed on %COMPUTERNAME% (none applicable, or already installed)"
call :Report Skipped - "nothing was installed" 1
exit /b 1

REM ==============================================================
REM  Errors
REM ==============================================================
:Usage
echo [FAIL] Usage: Install_WSP_Patch.bat Folder SetupExe [TimeoutMin] [/ctrl:NAME] [/stall:N] [/exit10]
echo        Example: Install_WSP_Patch.bat \\server\drop\P01 SP2023R2SP2_Patch01.exe
set "MISSING_WHAT=no arguments given"
goto :MissingResult

:BadArgs
echo [FAIL] No setup .exe found in the arguments: %*
set "MISSING_WHAT=no setup .exe in the arguments"
goto :MissingResult

:NotAdmin
set "MISSING_WHAT=administrator rights - run from an elevated prompt or the TestAgent service"
goto :Missing

:NoPatchDir
set "MISSING_WHAT=patch folder not found or not reachable: !PATCH_DIR!"
goto :Missing

:NoSetup
set "MISSING_WHAT=setup file not found: !SETUP_EXE!"
goto :Missing

:NoMonitor
set "MISSING_WHAT=Monitor-PatchInstall.ps1 not found next to this batch: !MONITOR_PS1!"
goto :Missing

:NoCfgExe
call :Log "       Set CONFIGURE_AFTER_PATCH=0 to install the patch without configuring."
set "MISSING_WHAT=Configurator not found: !CFG_EXE!"
goto :Missing

:NoCfgResp
call :Log "       Looked in: !CFG_SEARCHED!"
set "MISSING_WHAT=Configurator response file !CFG_RESP_NAME! not found"
goto :Missing

:NoResponse
call :Log "       This only happens when a folder WITHOUT response_%COMPUTERNAME%.txt is passed after the exe."
call :Log "       For a normal patch install, leave the folder out."
set "MISSING_WHAT=Setup did not create the patch list file: !RESP!"
goto :Missing

:Missing
call :Log "[FAIL] Missing: !MISSING_WHAT!"
:MissingResult
set "_BN=!BUILD_NAME!"
if not defined _BN set "_BN=-"
echo RESULT status=PrereqMissing machine=%COMPUTERNAME% build=!_BN! components=0/0 setup=- configurator=NotRun duration=00:00:00 exit=3 reason="!MISSING_WHAT!" log="-"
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
set "_rr=!CFG_RESP!"
if not defined _rr set "_rr=-"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "!REPORT_PS1!" -ResultJson "!RESULT_JSON!" -ConfiguratorStatus %~1 -ConfiguratorExit "%~2" -ConfiguratorStart "!CFG_START!" -ConfiguratorEnd "!CFG_END!" -ConfiguratorFeatures "!CFG_FEATURES!" -ConfiguratorResponse "!_rr!" -ConfiguratorNote "%~3" -FinalExitCode %~4 -CopyTo "!_cd!" -PrintStatus -ResultLine
exit /b 0
:ReportFallback
REM No summary page possible (monitor did not write its result) - still print the RESULT line
set "_st=Failed"
if "%~4"=="0" set "_st=Success"
if "%~4"=="10" set "_st=SuccessReboot"
if "%~4"=="3010" set "_st=SuccessReboot"
if "%~4"=="2" set "_st=TimedOut"
set "_BN=!BUILD_NAME!"
if not defined _BN set "_BN=-"
echo RESULT status=!_st! machine=%COMPUTERNAME% build=!_BN! components=?/? setup=- configurator=%~1 duration=- exit=%~4 reason="no result file from the monitor" log="!LOG!"
exit /b 0

REM --------------------------------------------------------------
REM  :TryRespDir Folder - sets CFG_RESP if response_<MACHINE>.txt is there
REM --------------------------------------------------------------
:TryRespDir
set "_TD=%~1"
if "!_TD:~-1!"=="\" set "_TD=!_TD:~0,-1!"
if defined CFG_SEARCHED set "CFG_SEARCHED=!CFG_SEARCHED! ; "
set "CFG_SEARCHED=!CFG_SEARCHED!!_TD!"
if exist "!_TD!\!CFG_RESP_NAME!" set "CFG_RESP=!_TD!\!CFG_RESP_NAME!"
exit /b 0

REM --------------------------------------------------------------
REM  :FixSlashes VarName
REM --------------------------------------------------------------
:FixSlashes
REM Collapse doubled backslashes but keep the leading \\ of a UNC path
set "_N=!%~1!"
if not defined _N exit /b 0
set "_UNC=0"
if "!_N:~0,2!"=="\\" set "_UNC=1"
set "_N=!_N:\\=\!"
set "_N=!_N:\\=\!"
if "!_UNC!"=="1" set "_N=\!_N!"
set "%~1=!_N!"
exit /b 0

REM --------------------------------------------------------------
REM  :Log "message"  - writes to console and log file
REM --------------------------------------------------------------
:Log
set "_MSG=%~1"
echo(!_MSG!
>>"!LOG!" echo [%DATE% %TIME%] !_MSG!
exit /b 0
