---
feature: PatchBuild
status: In progress
owner: wwApps
code: [TestControllerGrpc.Core/Models/WatchListConfig.cs, TestControllerGrpc.Core/Services/WatchListXmlParser.cs, TestControllerGrpc.Core/Services/WatchListValidator.cs, TestControllerGrpc.Core/Services/PatchPlan.cs, TestControllerGrpc.Core/Services/ParameterResolver.cs, TestControllerGrpc.Core/Services/PipelineExecutorBase.cs, TestControllerGrpc.Core/Services/PatchBuildStore.cs, TestControllerGrpc/ViewModels/MainViewModel.PatchBuild.cs, TestControllerGrpc.Core/Preflight/PreflightRunner.Patch.cs, TestControllerGrpc.Core/Preflight/PipelineValidator.cs, TestControllerGrpc.Core/Services/AgentWait.cs, TestControllerGrpc/Services/AgentGrpcDispatcher.cs, deploy/Set-WaitNodesLiveConfig.ps1]
tests: [TestControllerGrpc.Tests/Services/PatchBuildXmlTests.cs, TestControllerGrpc.Tests/Services/PatchExecutionTests.cs, TestControllerGrpc.Tests/Services/PatchBuildStoreTests.cs, TestControllerGrpc.Tests/Preflight/PreflightPatchTests.cs, TestControllerGrpc.Tests/Services/PatchBuildNumberTokenTests.cs, TestControllerGrpc.Tests/ViewModels/PatchBuildNumberTreeTests.cs, TestControllerGrpc.Tests/Services/AgentWaitTests.cs]
last-verified: 2026-12-11
---

# Patch builds on top of the product build

## What it does
- A pipeline installs the product (release) build, then one or more patch builds in order, then tests.
- The patch list is one parameter, `_PatchBuilds` (`;`-separated folder names). Default is one patch.
- Steps marked `RunWhen="EachPatch"` run once per patch; `RunWhen="AnyPatch"` runs once if any patch is set.
  With no patch selected they are skipped with "patch not selected".

## How to use
- WatchList XML (Part 1): `PatchEnabled`, `PatchBuildsField`, `PatchBuildBasePath` on `<WatchItem>`;
  `RunWhen` on `<ActionGroup>` / `<Ref>`. An unknown `RunWhen` is a validation error and blocks Save.
- Run time (Part 2): `EachPatch` runs once per patch in order with `[_PatchBuildNumber]`, `[_PatchDropLocation]`,
  `[_PatchSetup]` (read from the folder), `[_PatchIndex]`, `[_PatchCount]`; results are labelled "Patch k/N - folder";
  a failed patch stops the later ones. Exit 3010 inside a patch step = success, note "installed - restart needed".
  `[_BuildLabel]` = build number, plus the patch list when patches are selected.
- Built-in `[_PatchBuildNumber]` outside an `EachPatch` step (mail, smoke tests, result folders): the folder name
  of the LAST `_PatchBuilds` entry, trailing `\` dropped. Resolved only on pipelines with `PatchEnabled`; with
  no patch it stays unresolved and Validate All reports only PATCH_BUILD_SET. A value set by hand (pipeline
  entry or Global) still wins, and Validate All then WARNs "_PatchBuildNumber set by hand (X) differs from the
  patch build (Y) - remove the manual value" when they differ. Save Patch / Save Patch to All Pipelines need
  nothing extra: the WPF tree and Node Properties compute it on display with the run's own resolver
  (`ParameterResolver.TryGetComputed`), from the parameter file, GlobalVars or the values a run used, so a reload
  never drops it (tooltip "from the patch build"). The web "Show resolved command" uses the same resolver.
- Restart steps (`IsReboot`) succeed only after the agent has stopped answering AND answers again; a delayed
  `shutdown /t 120` used to report "REBOOT OK" while the agent was still up (run 39abaa). Each phase waits up to
  `RebootWaitReadySeconds`; "never went offline" and "not back" fail the step.
- Built-in controller step `WaitForAgents [_AgentsGroup] /poll:15 /timeout:1200 /settle:300` (RunCommand, no agent):
  waits until every agent is registered and answers a ping, then settles; fails with "Agents still offline after
  20 min: <names>". Templates WaitWarmNodes / WaitSanityNodes run it before WarmTestPrep and SmokeSanity(Patch).
- WPF Node Properties (Part 3), pipeline: section PRODUCT BUILD (was BUILD SOURCE), then the checkbox
  "Install a patch on top of the product build". Ticked shows PATCH BUILD:
  - Patch list field (empty = `_PatchBuilds`) and patch base path: saved to the WatchList with Apply Changes.
  - **Browse Patch**: pick one folder, or several with Ctrl+click (installed in name order). Saves the list to this
    pipeline's `pipelines[tag]` entry at once. Never touches `_BuildNumber` / `_DropLocation`.
  - Patches box: edit to reorder or remove, then **Save** (same target).
  - **Save Patch to All Pipelines**: writes `_PatchBuilds` to GlobalVariables.json. Refused when that file names
    another release. The log lists pipelines not changed (patching off / own patch entry / other release).
  - Current patches: each patch with its installer, release (red when it differs from the pipeline's) and source
    (Pipeline / GlobalVars / Trigger / Config).
- ActionGroup and Ref panels: **Run** = always / once per patch (`EachPatch`) / once if any patch (`AnyPatch`).
- Pre-flight (Part 4, WPF, web and mail share one runner), group "Install sources", when patching is on:
  - FAIL: no patch set; patch folder missing; no installer or more than one in `Deliverables\System Platform`
    (the run refuses to guess, so several is FAIL, not the WARN the requirement first said); installer release
    differs from `_ReleaseName`; `_PatchInstaller` not set.
  - WARN: folder access denied (never FAIL - the run account may see it); installer name not `<Release>_PatchNN.exe`;
    patch numbers not ascending; product and patch paths look swapped.
  - INFO when patching is off: RunWhen steps that will be skipped, and steps using `[_Patch*]` that are not marked
    to run per patch (today's live pipeline).
  - Per-pass tokens (`[_PatchDropLocation]`, `[_PatchSetup]`, ...) inside a RunWhen step are not reported as unresolved.
  - `[_PatchInstaller]` and `[_PatchResponse]` always get their own PASS/FAIL row, like `[_DropLocation]`
    (agent paths under `C:\TestSetup\<Release>\` are looked up in the `[_InstallFolder]` copy source). A step
    without RunWhen that uses `[_PatchDropLocation]` / `[_PatchSetup]` gets the same row - see
    [PreFlightCheck](../PreFlightCheck/README.md) "Path tokens".
- Pre-flight argument checks (all pipelines, group "Settings"): WARN when a value with spaces is passed unquoted in
  Parameters, and when a UNC value has a doubled backslash inside (JSON over-escape).
- Mail, history, dashboard, web (Part 5): each run records the patches it installs (`ExecutionSession.Patches`,
  saved with the session). The result email subject shows "<build> + <patches>" and its body adds
  "Patch <list>"; the report-card link still uses the plain build number. WPF dashboard cards (live and
  recovered) and web session cards show the same label. Session API: `buildNumber` unchanged, new `patches`
  and `buildLabel`. Web Node Properties shows Install patch / Patches / patch fields on a pipeline and
  "Run" on a group or Ref (view only).
- Run history: a patch run is listed under `[_PatchBuildNumber]` (its last patch) with "base <build>" beside it,
  on WPF dashboard cards (live and recovered) and web session cards (`patchBuildNumber` in the session API;
  the full label is the web tooltip).

## Config / files
- `_PatchBuilds` in the pipeline's `pipelines[tag]` entry, GlobalVariables.json, or a trigger file.
- `_PatchInstaller`, `_PatchResponse` in the pipeline config (Global or Profile).
- `_PatchSetup` is read from `<folder>\Deliverables\System Platform\<Release>_PatchNN.exe`, never configured.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~PatchBuildXmlTests|FullyQualifiedName~PatchExecutionTests|FullyQualifiedName~PatchBuildStoreTests|FullyQualifiedName~PreflightPatchTests|FullyQualifiedName~ConsolidatedRunEmailBuilderTests|FullyQualifiedName~PatchBuildNumber|FullyQualifiedName~AgentWaitTests"
```

## Known gaps
- Results viewer (results-share build list, WPF and web): a patch run's folder is named by `[_PatchBuildNumber]`
  when the WatchList copies results to `TestResults\[_PatchBuildNumber]\...`, but the list has no base-build
  column - it reads folders only, and the web host has no run history to look the base build up in.
- The call that sets each pipeline's patch settings for the WPF tree (`LoadTokensFromConfig`) is not covered by a
  test; the lookup it feeds is.
- Running a RunWhen step directly (Execute group / Execute template) runs it once, without patch passes.
- The Node Properties layout is checked only by the static UI guards, not visually.
- A SendMail step's own Title/Body are used as written (there is no default); put `[_BuildLabel]` in them to show
  the patch. The live template uses `[_BuildNumber]` until Part 6.
- Web: the trigger dialog neither shows nor overrides the patch list (a web run installs the pipeline's saved
  patches); patch settings cannot be edited from the web.
- Runs saved before this version have no patch record, so their label is the build number only.
- The standalone WebApi host never loads templates or patch settings (pre-existing: it does not call LoadTemplates).
- A custom `PatchBuildsField` key is not covered by the Global Variables release guard (only `_PatchBuilds` is).
- Do not add `RunWhen` to a live WatchList before this code is deployed: an older controller drops the attribute on save.
- Live JVGR22 template passes `30` as the installer's ResponseFolder and points `_PatchDropLocation` at the share
  root. Part 6 is ready as `deploy/Set-PatchBuildLiveConfig.ps1` but NOT applied: JVGR22 still runs the 11-18
  controller (pre-Part 1). Order: deploy the PatchBuild build (deploy-controller skill) -> run the script without
  `-Apply` and review -> `-Apply` (refuses on an old controller or while agent locks are held; backs up to
  `C:\TestControllerService\_patchbuild_backup\<time>`) -> run pre-flight on the pipeline.
- Part 6 adds a settle + agent check after each patch restart. The reboot wait now also waits for the agent to go
  offline, so that check is belt and braces.
- Wait templates are added to the live WatchList by `deploy/Set-WaitNodesLiveConfig.ps1` (report only by default;
  `-Apply` after the controller with WaitForAgents is deployed, refuses while agent locks are held, backs up to
  `_waitnodes_backup\<time>`). Not applied yet.

## Part 6 - live change (`deploy/Set-PatchBuildLiveConfig.ps1`)
Default is report only (writes proposed files to `%TEMP%\PatchBuildPart6`). Changes on the SP2023R2SP2 pipeline:
- InstallPatch installer arguments -> `"[_PatchDropLocation]" "[_PatchSetup]" "[_PatchResponse]"`.
- After each patch restart: wait 180 s on the controller, then a no-op on the agent.
- Ref InstallPatch gets `RunWhen="EachPatch"`; WatchItem gets `PatchEnabled="true"` and the patch base path.
- Mail title uses `[_BuildLabel]`.
- Config: `_PatchSetup` and `_PatchDropLocation` removed from Global; `_PatchBuilds` set in the pipeline entry
  (default `OAK_SP2023R2SP2-P01_20261118.3`, what runs today; `-PatchBuilds` to choose another).
- Idempotent; checks that nothing else in the JSON changed and that the XML keeps its BOM and escaped newlines.

## Links
- [Requirement and plan](PatchBuild_Requirement.md)
