---
feature: PatchBuild
status: In progress
owner: wwApps
code: [TestControllerGrpc.Core/Models/WatchListConfig.cs, TestControllerGrpc.Core/Services/WatchListXmlParser.cs, TestControllerGrpc.Core/Services/WatchListValidator.cs]
tests: [TestControllerGrpc.Tests/Services/PatchBuildXmlTests.cs]
last-verified: 2026-11-20
---

# Patch builds on top of the product build

## What it does
- A pipeline installs the product (release) build, then one or more patch builds in order, then tests.
- The patch list is one parameter, `_PatchBuilds` (`;`-separated folder names). Default is one patch.
- Steps marked `RunWhen="EachPatch"` run once per patch; `RunWhen="AnyPatch"` runs once if any patch is set.
  With no patch selected they are skipped with "patch not selected".

## How to use
- WatchList XML today (Part 1): `PatchEnabled`, `PatchBuildsField`, `PatchBuildBasePath` on `<WatchItem>`;
  `RunWhen` on `<ActionGroup>` / `<Ref>`. An unknown `RunWhen` is a validation error and blocks Save.
- WPF Node Properties, execution, pre-flight and web: not built yet (Parts 2-5).

## Config / files
- `_PatchBuilds` in the pipeline's `pipelines[tag]` entry, GlobalVariables.json, or a trigger file.
- `_PatchInstaller`, `_PatchResponse` in the pipeline config (Global or Profile).
- `_PatchSetup` is read from `<folder>\Deliverables\System Platform\<Release>_PatchNN.exe`, never configured.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~PatchBuildXmlTests"
```

## Known gaps
- Part 1 only: the attributes load, save and validate, but nothing acts on them yet. `RunWhen` is not enforced
  until Part 2, so do not add it to a live WatchList before Part 2 is deployed.
- Live JVGR22 template passes `30` as the installer's ResponseFolder and points `_PatchDropLocation` at the share
  root; fixed in Part 6 with explicit go-ahead.

## Links
- [Requirement and plan](PatchBuild_Requirement.md)
