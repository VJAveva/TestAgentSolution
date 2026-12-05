---
feature: BuildInstall
status: In progress
owner: Vinodkumar Javvadi
code: [Utilites/InstallScripts]
tests: [Utilites/InstallScripts/Tests/InstallScripts.Tests.ps1]
last-verified: 2026-12-05
---

# Build and patch install scripts

## What it does
- `Install-Build.bat` installs a System Platform build silently on an agent, watches it with `Monitor-SilentInstall.ps1`, runs the Configurator and writes a summary page. `Install_WSP_Patch.bat` + `Monitor-PatchInstall.ps1` do the same for a patch.
- Pester fixtures are the real monitor logs of the 5 Dec 2026 run (`Tests/Fixtures/`, `.txt` because `*.log` is git-ignored): warmgr (38/38, false "timed out") and jvhist (41/41).
- Setup.exe decides: 0, 3010 or 1641 with no failed component is a success, even when the watcher's time limit is reached at that moment.
- Limits, in two phases:
  - Phase 1 "installing components": stop after 25 min without progress (`/stall:N`, default 25). Progress = a new
    component, a new event, an install log growing, or Setup/msiexec using CPU.
  - Phase 2 "finishing" (components are in, none failed, and Setup/FormLoader is still alive or every expected
    component is in): the no-progress rule is off; wait for Setup.exe to exit up to the total limit (4th argument,
    default and minimum 50 min).
  - Total limit reached while Setup is still running and every component installed: status
    `InstalledSetupStillRunning`, exit 5, "38/38 installed, Setup still finishing at 50 min". The Configurator is not
    run, and the non-zero exit stops the pipeline, so no restart hits a running Setup.
- Event Viewer (MsiInstaller): only events written after Setup.exe started. Repeats collapse into one line, e.g.
  "Event 1015 0x80070005 (access denied) x 906 between 03:22 and 03:39, source MsiInstaller". An event is a FAIL only
  when it matches `KnownInstallFailures.txt` (one regex per line; built-in fallback: "Installation operation failed",
  "Installation failed", a non-success "error status"); everything else is a warning.
- Messages listed in `KnownInstallMessages.txt` are warnings, never failures. Installer codes are shown in plain words (1602, 1603, 1618, 1619, 1641, 3010, ...; others "code N (see MSI log)").
- Fixed: `Get-InstallVerdict` threw on PowerShell 5.1 for the monitor's own component list (`@()` over a
  `List[object]`), so the verdict lost its component count. Never shipped to the agents.

## How to use
- WatchList: `Command="[_Installer]" Parameters="[_DropLocation] [_AgentN] [_Response] 50 /ctrl:jvgr22"`, `Timeout="4500"` (75 min, above the 50-min script limit).
- Agents get the scripts from `\\<controller>\c$\TestSetup\Install\<release>\Base|Patch` in the prepare stage. Keep every release folder identical to `TestSetup\Install\Common`.

## Config / files
- Exit codes: 0 success | 10 success, restart needed (only with `/exit10`) | 1 install failed | 2 timed out (may still be running) | 3 prerequisite missing | 4 installed, Configurator failed | 5 installed, Setup.exe still finishing.
- Last line of the output, always (also when the report script fails):
  `RESULT status=Success|SuccessReboot|Failed|TimedOut|PrereqMissing|InstalledSetupStillRunning machine=... build=... components=ok/total setup=... configurator=... duration=hh:mm:ss exit=N reason="..." log="..."`
- On the agent, `C:\InstallLogs\`: `InstallSummary_<machine>_<build>.html` + `.json` (patch: `PatchSummary_...`), plus the timestamped `InstallReport_*` files. With `/ctrl:NAME` they are copied to `\\NAME\c$\TestResults\<build>\Install\<machine>\` (patch: `\Patch\`).
- The HTML uses tables and inline styles only (no script or style blocks), so it can be mailed.

## How to test
```powershell
powershell -NoProfile -Command "Import-Module Pester -RequiredVersion 3.4.0; Invoke-Pester .\Utilites\InstallScripts\Tests"
```

## Known gaps
- The agent's "Still running (.. / ..)" line showed "15:00" for a 75-min step on agents built before 2026-10-06
  (`52f3dd0`, hours were dropped). warmgr runs a 10/03 build; the agent rollout fixes it (shows `01:15:00`).
- The patch monitor (`Monitor-PatchInstall.ps1`) does not have the two phases or the event grouping yet.
- Expected component count is not known unless `-ExpectedComponents` is passed, so phase 2 normally starts from
  "Setup/FormLoader still alive"; a hang inside Setup after the first component then waits for the total limit.
- When the 15-minute no-progress limit fires, Setup.exe is left running (exit 2 "may still be running"); a later install on that node can then hit 1618.
- The controller reads the RESULT line and links the summary page (see [RunFailureAnalysis](../RunFailureAnalysis/README.md)); it does not check that the page was copied. `InstalledSetupStillRunning` reads "Build installed on <node> (38/38 installed, Setup still finishing at 50 min); the run stopped so nothing disturbs Setup.exe."
- TODO verify: the SP2026 `_PatchInstaller` points at `C:\TestSetup\install\SP2026\Patch\`, while the prepare stage copies to `C:\TestSetup\SP2026\`.

## Links
- Patch install on top of the product build: [../PatchBuild/README.md](../PatchBuild/README.md).
