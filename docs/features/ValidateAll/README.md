---
feature: ValidateAll
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/Preflight/PipelineValidator.cs, TestControllerGrpc.Core/Preflight/ValidateAllCli.cs, TestControllerGrpc.Core/Preflight/NodePathOwner.cs, TestControllerGrpc/App.ValidateAll.cs, TestControllerGrpc/ViewModels/MainViewModel.ValidateAll.cs, TestControllerGrpc/ViewModels/ValidateAllViewModel.cs, TestControllerGrpc/Views/Dialogs/ValidateAllWindow.xaml, TestController.Api/Controllers/PipelineValidationController.cs, TestController.WebApi/Endpoints/PipelineValidationEndpoints.cs, TestController.WebClient/src/components/watchlist/ValidateAllModal.tsx, TestController.WebClient/src/stores/validationStore.ts, deploy/Invoke-Patch.ps1]
tests: [TestControllerGrpc.Tests/Preflight/PipelineValidatorTests.cs, TestControllerGrpc.Tests/Preflight/Fleet10ValidateAllTests.cs, TestControllerGrpc.Tests/Preflight/ValidateAllCliTests.cs, TestControllerGrpc.Tests/Ui/ValidateAllWindowTests.cs, TestControllerGrpc.Tests/Fixtures/Fleet10, TestController.WebApi.Tests/Preflight, TestController.WebClient/src/stores/validationStore.test.ts, TestController.WebClient/src/components/watchlist/ValidateAllModal.test.tsx]
last-verified: 2026-12-10
---

# Validate All Pipelines

## What it does
- Checks every pipeline in the WatchList at once and shows one row each: OK, WARN or FAIL, the parameter file and
  profile, and the worst problem. Never runs anything, never contacts an agent in Quick mode, never writes a file
  (except a report you ask for).
- Each row expands to every token the pipeline uses: masked value, source layer, and the steps (Refs included) that use it.
- Uses the pre-flight engine's own checks (settings, profiles, bad JSON, patch selection, arguments) plus structure
  from `WatchListValidator`, so there is one rule set. Added only here: empty or nested token values, release in the
  file vs the pipeline name, agents outside `_AgentsGroup`, trigger tokens with no saved build. Placeholder (`<...>`)
  and empty values come from pre-flight: `[_VCloudPassword]: still has placeholder text - used by 'Revert jvgr1'`.
- **Quick** (default): WatchList and parameter files only, about 0.1 s for 10 pipelines. **Full**: Quick plus the
  live pre-flight checks (paths, agents, disk), 4 pipelines in parallel, 60 s limit per pipeline. Full runs only on
  the controller.
- Release rule: the text before the first `-` of the pipeline name, minus a trailing `Pnn`, must equal `_ReleaseName`
  (case-insensitive). A name not in `<Release>[Pnn]-<description>` form gets an Info note, not a warning.
- Patch pipelines: `[_PatchBuildNumber]` resolves to the last `_PatchBuilds` folder. With no patch set only
  PATCH_BUILD_SET is reported (no second unresolved-token error). A hand-set value that differs gets a WARN
  "_PatchBuildNumber set by hand (X) differs from the patch build (Y) - remove the manual value". See
  [PatchBuild](../PatchBuild/README.md).

## How to use
- WPF: ribbon **Validate All** (next to Check only), or right-click the WatchList root / empty tree space >
  **Validate All Pipelines...**. Shift+click, or the window's Full checkbox, runs Full.
  The window has All / Fail / Warn / OK chips, Re-check, Copy (plain text) and Save report (.md); double-click a
  problem (or Enter) to select that pipeline and step in the tree.
- WPF tree: a red FAIL / amber WARN badge on each pipeline from the last result; the tooltip lists the problems.
  Quick re-runs on its own after Import WatchItems, Apply Changes, a parameter file Reload, and a parameter file
  change on disk.
- Web: WatchList toolbar > **Validate all** - same table, chips, Full checkbox, Re-check, Copy, Save; double-click
  selects the pipeline or step in the tree.
- REST: `GET /api/pipelines/validate?mode=quick|full`. Needs `Pipeline_View`; `mode=full` also needs
  `Pipeline_Trigger` (403 otherwise). Bad mode: 400. Served by the controller; the IIS host proxies to it, and a
  standalone host with no controller validates its own WatchList, Quick only, with a note.
- Command line (before a deploy):
  ```
  TestControllerGrpc.exe --validate-all --watchlist <WatchList.xml> [--parameters <folder>] [--full] [--report out.md]
  ```
  Exit code **0** = all OK, **1** = warnings only, **2** = any FAIL, **3** = could not validate (bad arguments,
  missing WatchList or folder). Prints the summary table. Runs beside a live controller (it exits before the
  single-instance check). It is a WinExe: call it with
  `Start-Process -Wait -PassThru -NoNewWindow -RedirectStandardOutput <file>` to get the exit code and output.
- Deploy: `deploy/Invoke-Patch.ps1` runs the new build's `--validate-all` against the target's live
  `WatchList.xml` and `Parameters\` (step **VALIDATE ALL**). Exit 2 makes `-Apply` refuse and the dry run exit 2;
  `-AllowPipelineFailures` deploys anyway. The report is saved to `%TEMP%\tcpatch\validate-all.md`.

## Config / files
- Reads the WatchList, each Initialize `ParameterFile` (layered `*-pipeline-config.json`) and `GlobalVariables.json`
  (`Parameters:GlobalVariablesFile`, default `C:\TestControllerService\Parameters\GlobalVariables.json`).
- `--parameters <folder>` stands in for `C:\TestControllerService\Parameters`: every Initialize path, the WatchList
  `GlobalVariablesFile` attribute and the GlobalVariables file under that root are read from the folder instead.
  Paths outside that root are read as they are.
- Secrets (`TokenDisplay.IsSecret`) are masked in the window, Copy, report, API and console.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~PipelineValidator|FullyQualifiedName~Fleet10|FullyQualifiedName~ValidateAll"
dotnet test TestController.WebApi.Tests -c Release --filter "FullyQualifiedName~PipelineValidation"
cd TestController.WebClient; npx vitest run src/stores/validationStore.test.ts src/components/watchlist/ValidateAllModal.test.tsx
```
Fleet-10 acceptance (`Fixtures/Fleet10`): 10 rows, 8 OK, SP2026P01-Five Nodes and SP2026P01-WARM Setup FAIL (no patch
build), exit code 2. The committed fixture keeps `<copy from current file on JVGR22>` placeholder passwords, which
FAIL every pipeline; the 8/2 tests fill them with a fake value in their temp copy.

## Known gaps
- `--full` on the command line and on a standalone web host cannot run the live checks (they need the controller's
  agent registry and locks); the result is Quick and says so.
- Full over REST needs unscoped `Pipeline_Trigger`, so an Engineer (trigger rights only on assigned pipelines) gets
  403 for Full; Quick works.
- Pre-flight itself still ignores template-level structure issues; Validate All reports them for every pipeline that
  Refs the template.

## Links
- Prompt: [prompts/Prompt_ValidateAllPipelines.md](prompts/Prompt_ValidateAllPipelines.md)
- Pre-flight engine: [../PreFlightCheck/README.md](../PreFlightCheck/README.md)
- Deploy guide: [deploy/README.md](../../../deploy/README.md)
