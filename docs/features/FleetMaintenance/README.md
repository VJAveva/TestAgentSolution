---
feature: FleetMaintenance
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/Maintenance, TestController.Api/Controllers/MaintenanceController.cs, TestController.WebApi/Services/MaintenanceForwardingMiddleware.cs, TestControllerGrpc/Views/AgentWorkspace/MaintenanceView.xaml, TestControllerGrpc/ViewModels/AgentWorkspace/FleetVM.cs, deploy/Invoke-FleetDeployment.ps1]
tests: [TestControllerGrpc.Tests/Maintenance, TestControllerGrpc.Tests/Ui/UpdatesPanelLayoutTests.cs, TestController.WebApi.Tests/Maintenance, deploy/Invoke-NodeCleanup.Tests.ps1]
last-verified: 2026-12-05
---

# Fleet maintenance: revert, reboot, updates, golden image

## What it does
- Runs maintenance on agent machines from the controller: VM revert, reboot, Windows Update scan (report only).
- **Installing Windows updates is disabled by policy** (IT owns patching): `Maintenance:AllowUpdateInstall` defaults to `false`, `FleetMaintenanceService.StartInstallUpdatesAsync` refuses with "Disabled by policy", and the Fleet button only shows "N pending — recheck". The install code is kept; removing it is a separate decision.
- Each operation is persisted so a controller restart can recover it; agents under maintenance are held out of runs and alerts.
- Also covers the on-demand agent update button.
- The Windows updates panel refreshes on every agent report (not only on a state change) and every 60 s, so
  "Last report" and staleness stay current. The controller log line `[WindowsUpdate] Posture for <agent>` shows
  `pending`, `rebootRequired`, `scan=<Ok|Stale|Failed|Unknown>` and `scanError`.
- "Check now" runs an online search on the agent (no elevation needed) and gives up after 6 min with
  "WSUS search still running after 6 min ..." (the agent kills the search at 7 min). Errors show a plain meaning for
  0x80244007, 0x80244010, 0x8024402C, 0x80240438, 0x80072EE2, else "HRESULT 0x... (see log)"
  (`WindowsUpdateErrors`); the raw message is in the controller log.
- Reboot succeeds when the agent is back online AND its process started after the reboot was sent (the agent
  answers for a few seconds before `shutdown /t 5` takes effect), within the reboot step's own 15-min wait. The
  dispatcher's 5-min wait no longer fails it ("A task was canceled"); it reports "agent not back within 5 min" and the
  step keeps waiting. A reboot that was never issued fails with "agent unreachable before reboot (gRPC down)".
- Failed or cancelled operations store a plain reason (`MaintenanceOperation.FailureReason`, column
  `MaintenanceOperations.FailureReason`, migration `AddMaintenanceFailureReason`), shown in the WPF history
  "Failure reason" column and returned by `/api/maintenance/*`: "agent unreachable before reboot (gRPC down)",
  "agent not back within 15 min", "interrupted by controller restart", "revert API error: ...", "cancelled by the
  operator". Older rows show "stopped at <phase> (reason not recorded)".
- Before applying any pending migration to an existing `orchestrator.db`, the host copies it to
  `orchestrator.db.bak-yyyyMMdd-HHmmss-before-<last migration>` (`VACUUM INTO`); if the copy fails, startup stops.
- The agent's update check (same 5-min cached search, hourly full report) now also sends `Details`
  (`UpdateCheckDetails`): machine (OS + build, last boot, free C:, agent account, session id, agent version),
  every reboot reason found (Windows Update, CBS, computer rename, domain join, `UpdateExeVolatile`, ConfigMgr when
  `CcmExec` is installed), pending file renames as information only (count + first 5 files), update source
  (`WSUS <url>` or Microsoft Update), last successful install from WU history, and the search HRESULT. Each pending
  update carries classification (Security / Critical / Other), size and restart behaviour. `RebootRequired` is true
  when any reason is found. Older agents send no `Details`.
- Fixed: the agent reporter dropped `ScanStatus` / `ScanError` from every report, so every agent showed
  "scan not proven". `WindowsUpdatePayload.From` now copies every field.
- `AgentUpdateState.Derive(status, online)` gives one state per agent with a plain reason, in this order:
  Offline, Not reported, Reboot required (still shown when the search failed), Scan failed, Updates pending, Up to date.
  The controller log line `Posture for <agent>` adds `reasons=<codes>`.
- The WPF controller saves the last report per agent, with a history of state changes (last 50), to
  `C:\TestControllerService\Data\update-reports.json` (`Maintenance:UpdateReportsFile`), so a restart no longer
  shows "never" until the next hourly report. "Last report" is the agent's own check time; a report older than
  24 h is stale (amber). The old rule (2 x poll interval = 10 min) marked healthy agents "Not reporting" between
  hourly reports. `/api/maintenance/updates` adds `updateState`, `updateReason`, `probeUtc`, `isStale`, `details`
  and `history`; `updateState` assumes the agent is online (the client applies Offline).
- WPF Windows updates panel (Agents > Maintenance):
  - Six tiles that add up to the agent count: Up to date, Updates pending, Reboot required, Scan failed, Not
    reported, Offline. Click a tile to filter the table; click it again to show all.
  - Table: Agent, State (coloured pill), Reason (one plain line), Pending ("3 (1 security)"), Last boot, Last report
    (amber when stale), In pipeline (the pipeline holding the agent lock), Actions. Last boot and In pipeline hide
    first in a narrow pane.
  - Select a row to see every restart reason with its registry key, the pending updates (KB, class, title), last
    install, update source, the agent's check time, OS, agent version, session and free C:, and any signal that
    could not be read.
  - Actions: "Check now" always. "Reboot" only when a restart is needed, the agent is online and no pipeline holds
    it; otherwise disabled with the reason as tooltip. The lock is checked again on click. "Snooze 4h" only on
    Reboot required. "Reboot all ready" asks first and lists the agents it will reboot (same rule).
  - History: "Failures first" puts failed and cancelled operations on top; Result and Failure reason columns.

## How to use
- WPF: Agents workspace, **Maintenance** view and fleet cards.
- REST: `/api/maintenance/*`.
  - `POST /api/maintenance/reboot` and `POST /api/maintenance/updates/reboot-ready` apply the WPF rule, read at
    the moment of the call: restart needed, agent online, no pipeline holding it. A refused single reboot returns
    409 `{ error: "reboot-not-allowed", nodeId, reason }`; `ForceIfBusy` overrides only the pipeline hold.
    `reboot-ready` returns `{ queued: [node], skipped: [{ nodeId, reason }] }`.
  - The IIS web tier (`ControllerProxyUrl` set) forwards every `/api/maintenance/*` call to the controller
    (`MaintenanceForwardingMiddleware`) with the caller's token. Controller down: 502
    `{ error: "controller-unreachable", detail: "Fleet maintenance runs on the controller, which is not reachable. ..." }`.
- Agent binaries are rolled out with `deploy/Invoke-FleetDeployment.ps1`; see the `patch-agent-fleet` and `vm-revert-snapshot` skills.

## Config / files
- Fleet roster: `deploy/fleet-inventory.json`.
- Revert / VM scripts the engine calls: `Utilites/RevertAgents/` (`Revert-AgentVM.ps1`, `Vm-Ops.vcloud.ps1`), deployed to `C:\TestSetup\RevertAgents\`. Run commands: [Utilites/README.md](../../../Utilites/README.md).
- Agent side: `WindowsUpdate` section in the agent's `appsettings.json`.
- Revert credentials come from the shared automation account (see the `vm-revert-snapshot` skill), never from files in the repo.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~Maintenance|FullyQualifiedName~UpdatesPanel"
```

## Known gaps
- Web panel: not built yet (planned when other teams use the web client).
- The WPF rows re-read the pipeline lock on each report and once a minute, so "In pipeline" can lag by up to a minute.
- The UI update install is a full persisted operation now (`MachineUpdateOperation`: precheck, out of rotation, search, install, reboot if needed, verify, quarantine on failure), gated by `Fleet_InstallUpdates`. [FLEET-UPDATE-SNAPSHOT.md](FLEET-UPDATE-SNAPSHOT.md) section 3 carries a dated status note saying so.
- Golden-image refresh is **not reachable**: `GoldenImageRefreshOperation` exists but `IGoldenImageRefreshOperation` is deliberately not registered (`FleetMaintenanceExtensions`), and the trigger from [NodeUpdateInstaller_Build_Spec.md](NodeUpdateInstaller_Build_Spec.md) Part 4 (`StartRefreshAsync`, `POST /refresh`, `AllowBaselineReplace` flag) is not built.
- Install stays refused, and tests pin it: `FleetMaintenanceServiceTests.StartInstallUpdatesAsync_Should_HonourTheParkedFlag_When_Called` (service refuses with "Disabled by policy"), and `UpdateInstallRefusedTests` in `TestController.WebApi.Tests` (no REST action or route mentions install; golden-image refresh, which installs without the policy gate, stays unregistered).
- **Candidates for deletion** (kept for now; delete together if install is never coming back):
  `NodeUpdateInstaller.InstallAsync` and the script's `Install` verb branch (`TestControllerGrpc.Core/Maintenance/NodeUpdateInstaller.cs`);
  `MachineUpdateOperation` / `IMachineUpdateOperation`; `InstallUpdatesRequest`; `IFleetMaintenanceService.StartInstallUpdatesAsync`;
  `MaintenanceOptions.AllowUpdateInstall`; `Permission.Fleet_InstallUpdates` (append-only enum: retire, don't renumber);
  `FleetUpdatesVM.InstallUpdatesAsync` and the install branch of the node action;
  `GoldenImageRefreshOperation` / `IGoldenImageRefreshOperation` (its `InstallUpdates` phase).

## Links
- [FleetUpdateOrchestration-Design.md](FleetUpdateOrchestration-Design.md), [NodeUpdateInstaller_Build_Spec.md](NodeUpdateInstaller_Build_Spec.md), [AgentUpdateButton_Requirements.md](AgentUpdateButton_Requirements.md), [FLEET-UPDATE-SNAPSHOT.md](FLEET-UPDATE-SNAPSHOT.md)
- UI spec: [mockups/FleetRevert-UI-Spec.html](mockups/FleetRevert-UI-Spec.html)
- Prompts: [prompts/FleetRevert-Workflow-and-CopilotPrompts.md](prompts/FleetRevert-Workflow-and-CopilotPrompts.md), [prompts/FleetMaintenance_Hardening_Prompt.md](prompts/FleetMaintenance_Hardening_Prompt.md)
- Operations: [AGENT_FLEET_PATCH_SETUP.md](../../operations/AGENT_FLEET_PATCH_SETUP.md)
