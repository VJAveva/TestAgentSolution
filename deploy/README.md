# Deployment Scripts

Batch files for deploying the **TestControllerGrpc** (Controller) and **TestAgentGrpc** (Agent) services to their respective nodes.

## Prerequisites

- .NET 9.0 SDK (or later) installed on the build machine
- Network access to target nodes via admin shares (`\\<node>\C$`)
- The target machines must have the .NET Desktop Runtime installed (unless you switch to self-contained publish)

## Scripts

| Script                  | Purpose                                                  |
|:------------------------|:---------------------------------------------------------|
| `deploy-controller.bat` | Build and deploy the Controller to a single node         |
| `deploy-agent.bat`      | Build and deploy an Agent to a single node               |
| `deploy-webapi.bat`     | Build React frontend + WebApi and deploy to IIS          |
| `deploy-all.bat`        | Orchestrate full deployment (1 Controller + N Agents + WebApi) |
| `Invoke-Deploy.ps1`     | **Deploy or rollback** one component with backup + smoke-test + auto-rollback |
| `Validate-DeployManifest.ps1` | Validate artifact checksums and proto compatibility |
| `Invoke-PreDeployCheck.ps1`   | Pre-deployment safety check (active sessions, locks)  |
| `Invoke-SmokeTest.ps1`        | Post-deployment smoke test (fleet, SignalR, capabilities) |
| `Invoke-LogCleanup.ps1`       | Log/audit retention cleanup (configurable retention days) |
| `Invoke-NodeCleanup.ps1`      | **Run ON a node**: housekeeping, version check, surgical config edit, health report |
| `New-NodeManifest.ps1`        | Build a node manifest (path + file version + SHA256) from a publish folder |
| `Set-PatchBuildLiveConfig.ps1` | PatchBuild Part 6: switch the live SP2023R2SP2 pipeline to patch builds. Report only unless `-Apply`; refuses on a pre-PatchBuild controller or while locks are held; backs up first |
| `Invoke-Patch.ps1`            | Surgical patch of the controller and/or web tier (dry run unless `-Apply`). Runs **Validate All** on the target's pipelines first; see below |

## Validate All before a controller patch

`Invoke-Patch.ps1` (controller or both) runs the freshly published `TestControllerGrpc.exe --validate-all` against
the target's live `WatchList.xml` and `Parameters\` over the admin share, in the **VALIDATE ALL** step after BUILD.

| Exit code | Meaning | Effect |
|:--|:--|:--|
| 0 | every pipeline ready | continue |
| 1 | warnings only | continue |
| 2 | a pipeline is blocked (FAIL) | `-Apply` refuses; the dry run ends with exit code 2. `-AllowPipelineFailures` deploys anyway |
| 3 | could not validate (no WatchList on the target, bad arguments) | warning only |

The full report is written to `%TEMP%\tcpatch\validate-all.md`. Run the check on its own:

```powershell
$p = Start-Process .\TestControllerGrpc.exe -Wait -PassThru -NoNewWindow -RedirectStandardOutput out.txt `
     -ArgumentList '--validate-all', '--watchlist', '\\JVGR22\C$\TestControllerService\WatchList.xml', `
                   '--parameters', '\\JVGR22\C$\TestControllerService\Parameters', '--report', 'validate-all.md'
Get-Content out.txt; "exit $($p.ExitCode)"
```

The exe is a WinExe, so `&` returns before it finishes; `Start-Process -Wait` is what makes the exit code real.
Details: [docs/features/ValidateAll/README.md](../docs/features/ValidateAll/README.md).

## Locked files during a patch or rollback

After placing `app_offline.htm`, `Invoke-Patch.ps1` waits (up to `-UnlockTimeoutSeconds`, default 60) until every
file it is about to replace can be opened exclusively, and copies **nothing** if one is still locked - a target is
never left half-patched. `-Rollback` does the same: the web tier goes behind `app_offline.htm`, every restored file
is SHA256-checked, the run exits 1 if it did not complete, and the `DEPLOYED_COMMIT.txt` of the stamp being undone
is renamed `DEPLOYED_COMMIT.rolledback-<stamp>.txt`. The deploy record is written only after every tier patched
and the web health checks passed.

Before patching the controller, `-Apply` also copies the step duration history (`run-history.db`, default
`C:\TestControllerService\Data\`, or `RunHistory:DatabasePath`) to `_patchbackup\data-<stamp>\`. A rollback never restores it.

```powershell
Invoke-Pester -Path .\deploy\Invoke-Patch.Tests.ps1
```

## Node cleanup (run locally on the node)

`Invoke-NodeCleanup.ps1` runs **on the node itself, as Administrator**. It is a **dry run by
default** - nothing is changed, and the report lists every file it *would* delete.

**What it protects.** The same `preserveFiles` / `preserveFolders` lists the fleet deployment uses.
They are read from `fleet-inventory.json` when it sits next to the script, and fall back to an
embedded copy on a node that has no repo. `Invoke-NodeCleanup.Tests.ps1` fails if the embedded copy
drifts from the inventory, so the two cannot diverge.

**What it will delete** - only these categories, never anything chosen by size:

| Category | Rule |
|:---|:---|
| `OldLogs` | `*.log` and rotated `*.log.N` older than `-LogRetentionDays` (default 14) |
| `CrashDumps` | `*.dmp` older than `-DumpRetentionDays` (default 7) |
| `TempFiles` | `*.tmp`, any age |
| `BackupSets` | all but the newest `-BackupKeep` sets in `_patchbackup` / `_dllbackup` |

Crash dumps get their **own** window because a recent dump is the evidence for whatever just went
wrong - on JVGR22 that was a 748 MB dump that mattered. Dumps newer than the window are kept and
listed in the report as *"kept - recent crash evidence"* with size and date. `*.tmp` has no such
value, so it goes at any age.

**What it never touches:** any `preserveFiles` match (including every `*.bat` and `*.cmd`),
`runtimes\` (a deployment artifact), `*.jsonl` audit logs (reported only), and anything resolving
outside `-InstallRoot`.

A preserved *folder* is never removed, but files inside it may be pruned when they match a category
above - otherwise log pruning could never work, since every log lives under `Logs\`.

**Exit codes:** `0` = OK, `1` = completed with warnings, `2` = failed.

### Dry run on an agent

```powershell
# Nothing is changed. The report lists every file that would be deleted.
.\Invoke-NodeCleanup.ps1 -Role Agent

# Keep crash dumps for a fortnight instead of a week.
.\Invoke-NodeCleanup.ps1 -Role Agent -DumpRetentionDays 14
```

### Apply on an agent, with a config patch and restart

```powershell
# patch.json:  { "set": { "WindowsUpdate.ScanTimeoutSeconds": 600 } }
.\Invoke-NodeCleanup.ps1 -Role Agent -Apply `
    -ConfigPatchPath .\patch.json `
    -ManifestPath   .\agent-manifest.json `
    -StartAfter
```

Only the listed keys are changed; the rest of `appsettings.json`, including its formatting, is left
byte-for-byte alone. A key already holding the target value is skipped.

### Controller cleanup on JVGR22

```powershell
# The controller is NEVER stopped by this script. Close it from the tray first,
# or the run fails with exit code 2.
.\Invoke-NodeCleanup.ps1 -Role Controller -Apply
```

### Build a manifest from a publish folder

```powershell
.\New-NodeManifest.ps1 -PublishFolder ..\publish\agent -OutFile .\agent-manifest.json
```

Host-local state (`appsettings.json`, `WatchList.xml`, the databases) is excluded, so it never shows
up as a false "Extra" on a node. The version check **reports only** - it never copies files, because
that is deployment's job.

### Tests

```powershell
Invoke-Pester -Path .\deploy\Invoke-NodeCleanup.Tests.ps1
```

Pester 3.4 (the version shipped with Windows PowerShell 5.1), so `Should Be`, not `Should -Be`.
The tests lift the pure helpers out with the PowerShell AST rather than dot-sourcing the script,
which would otherwise execute a cleanup. No test touches the filesystem.


---

## Individual Deployment

### Deploy Controller

```bat
deploy\deploy-controller.bat <ControllerNode> [GrpcPort] [PublishDir]
```

**Parameters:**
- `ControllerNode` - Machine name or IP *(required)*
- `GrpcPort` - Controller gRPC port *(default: 5100)*
- `PublishDir` - Local publish output folder *(default: publish\controller)*

**Example:**
```bat
deploy\deploy-controller.bat CONTROLLER01 5100
```

Deploys to `\\CONTROLLER01\C$\TestControllerService\`.

---

### Deploy Agent

```bat
deploy\deploy-agent.bat <AgentNode> <ControllerNode> [AgentPort] [ControllerPort] [PublishDir]
```

**Parameters:**
- `AgentNode` - Agent machine name or IP *(required)*
- `ControllerNode` - Controller machine name or IP *(required)*
- `AgentPort` - Agent gRPC port *(default: 5200)*
- `ControllerPort` - Controller gRPC port *(default: 5100)*
- `PublishDir` - Local publish output folder *(default: publish\agent)*

**Example:**
```bat
deploy\deploy-agent.bat AGENT01 CONTROLLER01 5200 5100
```

Deploys to `\\AGENT01\C$\TestAgentService\` and patches `appsettings.json` so the agent connects to `http://CONTROLLER01:5100`.

---

### Deploy WebApi (IIS)

```bat
deploy\deploy-webapi.bat <TargetNode> [IISSiteName] [PublishDir]
```

**Parameters:**
- `TargetNode` — Machine name or IP where IIS is running *(required)*
- `IISSiteName` — IIS site name *(default: TestControllerWeb)*
- `PublishDir` — Local publish output folder *(default: publish\webapi)*

**Example:**
```bat
deploy\deploy-webapi.bat WEBSERVER01 TestControllerWeb
```

Builds the React frontend, publishes the .NET WebApi, and deploys to `\\WEBSERVER01\C$\inetpub\TestControllerWeb\`.

**IIS Prerequisites:**
1. Install the [ASP.NET Core Hosting Bundle](https://dotnet.microsoft.com/download/dotnet) on the target server
2. Create an IIS site pointing to `C:\inetpub\TestControllerWeb`
3. Set the Application Pool to **No Managed Code**
4. Enable **WebSockets** in IIS (required for SignalR)
5. Edit `appsettings.Production.json` on the server for environment-specific config

---

## Full Deployment

Edit the **CONFIGURATION** section at the top of `deploy-all.bat` to define your topology:

```bat
set "CONTROLLER_NODE=CONTROLLER01"
set "CONTROLLER_PORT=5100"

set "AGENT_NODES=AGENT01 AGENT02 AGENT03"
set "AGENT_PORT=5200"
```

Then run:

```bat
deploy\deploy-all.bat
```

This will:
1. Publish and deploy the Controller to `CONTROLLER01`
2. Publish and deploy the Agent to each node in `AGENT_NODES`
3. Patch each agent's `appsettings.json` to point at the Controller
4. Build and deploy the WebApi + React frontend to IIS on `WEBSERVER01`
5. Print a summary with the full topology

---

## Remote Directories

| Service    | Default Remote Path                       |
|:-----------|:------------------------------------------|
| Controller | `\\<node>\C$\TestControllerService\`      |
| Agent      | `\\<node>\C$\TestAgentService\`           |
| WebApi     | `\\<node>\C$\inetpub\TestControllerWeb\`  |

## Notes

- Both applications require an **interactive desktop session** (Controller is WPF, Agent is WinForms system tray). They cannot run as headless Windows Services without modification.
- For automated startup, create a **Scheduled Task** on each node that runs the `.exe` at logon in an interactive session.
- To switch to **self-contained** deployment (no runtime required on target), change `--self-contained false` to `--self-contained true` in the batch files.

## Backlog

### Invoke-Patch should classify "changed" by hash, not by file size

`Invoke-Patch.ps1` already compares SHA256 to decide *whether* a file differs, but then uses **file size** to
decide whether the difference is meaningful:

```powershell
# Invoke-Patch.ps1 ~L188
$reason = 'changed'
if ($dstItem.Length -eq $file.Length) { $reason = 'rebuilt' }   # "MVID churn"
```

The premise in the comment — *"Identical size means recompiled, not behaviour changed"* — is false. Plenty of
real changes preserve byte length, and it has now misreported **three** times:

| Date | File | Script said | Actually carried |
|---|---|---|---|
| 2026-10-01 | `TestControllerGrpc.dll` | "same size, MVID churn" | 114 lines of changed XAML + 5 lines of C# |
| 2026-10-02 | `TestControllerGrpc.dll` | "No real content changes detected" | the R1-01 status-glyph fix (`Grid.Column="5"`→`"1"` is the same byte count) |
| 2026-10-02 | `TestController.Api.dll` | "same size, MVID churn" | `MaxConcurrentUpdates` + `IMachineUpdateOperation` (verified staged-True / deployed-False by marker scan) |

**Severity: reporting only.** Both buckets are copied, so no deploy has ever shipped the wrong bits. The risk is
a human reading "No real content changes detected" and concluding a fix did not need to ship, or skipping
verification.

**Suggested fix:** drop the size heuristic. Report every hash difference as `changed`, and if an "unchanged
source" signal is still wanted, get it honestly — compare the assembly MVID, or diff a metadata/BAML string
scan — rather than inferring it from length.

**Until then:** never let the size verdict decide whether to ship. Verify with a marker scan for a string the
change must introduce, or chain hashes `tested build -> staged -> deployed`.

### Repair the remaining user-visible U+FFFD corruption

A repo-wide sweep on 2026-10-02 found the Unicode replacement character `U+FFFD` in **46 files**. It is never
typed deliberately — it is what a character decays into when a file is read as one encoding and written back
as another — so every occurrence is corruption from a past round-trip.

The e-mail styling work cleared 6 files; `SourceEncodingTests` now pins the rest at a baseline of **393
matches** so the count can only go down, and holds those 6 at a hard zero.

Classified by where the damage sits (C# files only):

| Where | Count | Ships to a user? |
|---|---|---|
| Comment lines (section-divider rules) | 149 | No - cosmetic, safe to defer |
| **Code lines (string literals)** | **95** | **Yes** |

The code-line hits are the ones worth fixing. Known clusters:

| File | Hits | Example (the corrupt byte shown as `<?>`) |
|---|---|---|
| `TestAgentGrpc/Services/ReportGenerator.cs` | 6 | `<title>Execution Report <?> {agent}</title>` |
| `TestAgentGrpc/UI/ConnectionDetailForm.cs` | 6 | placeholder dashes, `"Running<?>"` |
| `TestController.Api/Services/LockRecoveryService.cs` | 6 | `"{Agent}: BUSY <?> lock validated"` |
| `TestAgentDisplay/ViewModels/AuditTimelineViewModel.cs` | 6 | `summary += $" <?> {e.Command}"` |
| `TestController.Api/Controllers/ExecutionController.cs` | 2 | `"Cannot start '{tag}' <?> {n} agent(s) are locked"` |

**Severity: cosmetic but customer-facing.** These render as a black-diamond question mark in report titles,
WPF labels and log lines.

**Suggested fix:** repair in per-project batches, lowering `ReplacementCharBaseline` in the same commit. Write
the replacement as an escape (`\u2014`, `\u2026`, `\u2022`) rather than a literal, so it cannot decay again.
Prefer plain ASCII `-` in comments.

