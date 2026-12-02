---
feature: PreFlightCheck
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/Preflight, TestController.Api/Controllers/PreflightController.cs, TestController.WebApi/Endpoints/PreflightEndpoints.cs, TestControllerGrpc/Views/Dialogs/PreflightDialog.xaml, TestControllerGrpc/ViewModels/MainViewModel.Preflight.cs]
tests: [TestControllerGrpc.Tests/Preflight, TestControllerGrpc.Tests/Preflight/PreflightPathTokenTests.cs, TestControllerGrpc.Tests/ViewModels/PreflightDialogViewModelTests.cs, TestControllerGrpc.Tests/Features/FeatureUsagePreflightTests.cs]
last-verified: 2026-12-02
---

# Pre-flight check

## What it does
- Before a run, checks what would make it fail, without touching any machine.
- **Settings**: parameter file, unresolved tokens, steps that call a turned-off feature; WARN for a value with
  spaces passed unquoted in Parameters, and for a doubled backslash inside a UNC value.
- **Controller files**: watch folder, scripts, `WASSmokeTest.dll`.
- **Install sources** and **Agents**: online, idle, not locked, not in maintenance.
- **Install sources** also holds the patch checks when a pipeline installs a patch (folder, exactly one installer,
  release, order, `_PatchInstaller`, swapped paths) - see [PatchBuild](../PatchBuild/README.md).
- **Path tokens**: every token the run uses (inside Ref templates too) whose name ends in `Installer`, `Setup`,
  `Folder`, `Path`, `DropLocation` or `Response` gets its own PASS/FAIL row, named `[_Token]`:
  - UNC or controller-relative value: probed as is (group Controller files).
  - Agent path under `C:\TestSetup\<_ReleaseName>\`: probed in the `[_InstallFolder]` copy source (Install sources).
  - Any other agent-local path: INFO "not checked".
  - Missing input (`Installer`, `Setup`, `DropLocation`, `Response`) is FAIL; missing `Folder`/`Path` is WARN
    (the run may create it); access denied is WARN.
  - Skipped: per-patch tokens inside a once-per-patch step (the patch rows cover them), RunWhen steps when
    patching is off, secrets, bare file names, tokens already checked by the rows above.
- **Structure** and **Disk**. A structure issue counts for a pipeline only when its node path is that exact
  `WatchItem[tag]` or a node under it, so `SP2026` never picks up `SP2026R2`'s issues.
- A failure blocks the run; a warning asks; **Info** is a neutral note that never blocks (WPF dialog, result email and web client).
- Info lines: `GlobalVars <key> ignored: pipeline '<name>' sets its own value`, and a pipeline with no `pipelines` entry.

## How to use
- WPF: run a pipeline or node; the pre-flight dialog opens when there is anything to report.
- REST: `POST /api/preflight/{tag}`.

## Config / files
- Reads the pipeline's layered `*-pipeline-config.json` (global, profiles, pipelines) and `GlobalVariables.json`.
- Schema and sample: [pipeline-config.schema.json](pipeline-config.schema.json), [pipeline-config.sample.json](pipeline-config.sample.json). Authoring workflow: `.github/skills/pipeline-config-json/SKILL.md`.
- The config guide under `docs/PreFlightCheck/` is git-ignored on purpose and is not part of the repo.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests --filter "FullyQualifiedName~Preflight"
```

## Known gaps
- None recorded. Fix guidance for each failure: `.github/skills/preflight-triage/SKILL.md`.

## Links
- Every pipeline at once (same engine, static checks): [Validate All](../ValidateAll/README.md)
- Test plan: [WATCHLIST-TEST-PLAN-JVGR22.md](WATCHLIST-TEST-PLAN-JVGR22.md)
