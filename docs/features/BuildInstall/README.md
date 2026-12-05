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
- Setup.exe decides: 0, 3010 or 1641 with no failed component is a success, even when the watcher's time limit is reached at that moment.
- Limits: a total limit (4th argument, default and minimum 50 min) and 15 min without progress (`/stall:N`). The reason says which one fired and names the last component.
- Messages listed in `KnownInstallMessages.txt` are warnings, never failures. Installer codes are shown in plain words (1602, 1603, 1618, 1619, 1641, 3010, ...; others "code N (see MSI log)").

## How to use
- WatchList: `Command="[_Installer]" Parameters="[_DropLocation] [_AgentN] [_Response] 50 /ctrl:jvgr22"`, `Timeout="4500"` (75 min, above the 50-min script limit).
- Agents get the scripts from `\\<controller>\c$\TestSetup\Install\<release>\Base|Patch` in the prepare stage. Keep every release folder identical to `TestSetup\Install\Common`.

## Config / files
- Exit codes: 0 success | 10 success, restart needed (only with `/exit10`) | 1 install failed | 2 timed out (may still be running) | 3 prerequisite missing | 4 installed, Configurator failed.
- Last line of the output, always (also when the report script fails):
  `RESULT status=Success|SuccessReboot|Failed|TimedOut|PrereqMissing machine=... build=... components=ok/total setup=... configurator=... duration=hh:mm:ss exit=N reason="..." log="..."`
- On the agent, `C:\InstallLogs\`: `InstallSummary_<machine>_<build>.html` + `.json` (patch: `PatchSummary_...`), plus the timestamped `InstallReport_*` files. With `/ctrl:NAME` they are copied to `\\NAME\c$\TestResults\<build>\Install\<machine>\` (patch: `\Patch\`).
- The HTML uses tables and inline styles only (no script or style blocks), so it can be mailed.

## How to test
```powershell
powershell -NoProfile -Command "Import-Module Pester -RequiredVersion 3.4.0; Invoke-Pester .\Utilites\InstallScripts\Tests"
```

## Known gaps
- When the 15-minute no-progress limit fires, Setup.exe is left running (exit 2 "may still be running"); a later install on that node can then hit 1618.
- The controller reads the RESULT line and links the summary page (see [RunFailureAnalysis](../RunFailureAnalysis/README.md)); it does not check that the page was copied.
- TODO verify: the SP2026 `_PatchInstaller` points at `C:\TestSetup\install\SP2026\Patch\`, while the prepare stage copies to `C:\TestSetup\SP2026\`.

## Links
- Patch install on top of the product build: [../PatchBuild/README.md](../PatchBuild/README.md).
