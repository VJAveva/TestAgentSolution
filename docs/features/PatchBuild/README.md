---
feature: PatchBuild
status: In progress
owner: wwApps
code: [TestControllerGrpc.Core/Models/WatchListConfig.cs, TestControllerGrpc.Core/Services/WatchListXmlParser.cs, TestControllerGrpc.Core/Services/WatchListValidator.cs, TestControllerGrpc.Core/Services/PatchPlan.cs, TestControllerGrpc.Core/Services/PipelineExecutorBase.cs]
tests: [TestControllerGrpc.Tests/Services/PatchBuildXmlTests.cs, TestControllerGrpc.Tests/Services/PatchExecutionTests.cs]
last-verified: 2026-11-20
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
- WPF Node Properties, pre-flight, mail/history and web: not built yet (Parts 3-5).

## Config / files
- `_PatchBuilds` in the pipeline's `pipelines[tag]` entry, GlobalVariables.json, or a trigger file.
- `_PatchInstaller`, `_PatchResponse` in the pipeline config (Global or Profile).
- `_PatchSetup` is read from `<folder>\Deliverables\System Platform\<Release>_PatchNN.exe`, never configured.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~PatchBuildXmlTests|FullyQualifiedName~PatchExecutionTests"
```

## Known gaps
- Running a RunWhen step directly (Execute group / Execute template) runs it once, without patch passes.
- The standalone WebApi host never loads templates or patch settings (pre-existing: it does not call LoadTemplates).
- A custom `PatchBuildsField` key is not covered by the Global Variables release guard (only `_PatchBuilds` is).
- Do not add `RunWhen` to a live WatchList before this code is deployed: an older controller drops the attribute on save.
- Live JVGR22 template passes `30` as the installer's ResponseFolder and points `_PatchDropLocation` at the share
  root; fixed in Part 6 with explicit go-ahead.

## Links
- [Requirement and plan](PatchBuild_Requirement.md)
