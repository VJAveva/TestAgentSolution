---
feature: PipelineTimeLineView
status: In progress
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/Timeline/ActionDurationHistory.cs, TestControllerGrpc.Core/Timeline/DurationEstimator.cs, TestControllerGrpc.Core/Timeline/RunForecaster.cs, TestController.Persistence/RunHistory/RunHistoryStore.cs, TestController.Persistence/RunHistory/RunHistoryLocation.cs, TestControllerGrpc.Core/Services/ExecutionSessionManager.cs, TestControllerGrpc.Core/Services/PipelineExecutorBase.cs, TestControllerGrpc/Services/AgentGrpcDispatcher.cs, TestController.WebApi/Services/StandaloneAgentDispatcher.cs, TestControllerGrpc/App.xaml.cs, deploy/Invoke-Patch.ps1]
tests: [TestControllerGrpc.Tests/Timeline/TimelineCaptureTests.cs, TestControllerGrpc.Tests/Timeline/RunForecastTests.cs, deploy/Invoke-Patch.Tests.ps1]
last-verified: 2026-12-03
---

# Run timeline (elapsed / remaining / expected finish)

## What it does
- Goal: the Timeline tab shows one run on a real time axis with a "now" line, one row per agent in the run, and for
  every step its duration, expected time, remaining time and finish time (see the mockup and the prompt below).
- Built in parts. **Part 1a (done):** every step result records which plan node it ran, the resolved agent name,
  reboot sent / agent back online times, and the last output time while it runs; every successful step is saved
  to a duration history used for expected times.
- **Part 1b (done, not yet wired to any screen):** expected durations and the run forecast, as pure Core logic
  (`DurationEstimator`, `RunForecaster`). Rules:
  - Expected = median of the newest 5 successful runs of the same step (pipeline + GroupPath + Tag + occurrence) on
    the same agent; else of the same step on any agent; a reboot step with no history uses the agent's median
    reboot time; else **no estimate** (elapsed only, timeout as the limit). A host without history reports
    **estimate unavailable**.
  - Remaining = expected - elapsed, never negative; past the expected time the step shows "over by" instead.
  - Forecast: a sequence adds up, a parallel group ends with its longest branch, skipped steps and RunWhen groups
    that do not run take 0, `EachPatch` runs once per patch, a failure in a group without FailAndContinue stops the
    rest of that group (NotRun). A template used twice is matched by NodeId + occurrence.
  - Expected finish: when a remaining step has no estimate it is a lower bound (shown as `>= time - N steps without
    estimate`), never a made-up time. A finished run reports its actual finish; steps that never started are NotRun.
  - Progress = finished expected time / all expected time; by step count when nothing has an estimate.
- Next: Part 2a model + REST, Part 2b WPF view, Part 3 web view.

## How to use
- Nothing visible yet. The history fills by itself: from each finished run, and once at startup from the existing
  `session-snapshots.json` (runs saved before this change count too).

## Config / files
- `RunHistory:DatabasePath` (WPF controller `appsettings.json`), default `C:\TestControllerService\Data\run-history.db`;
  a relative path is taken from that Data folder, which is created if missing. Not in `Logs`: that folder is cleared
  by hand when the disk is low. A `run-history.db` left in the log folder by the first build is moved there once at
  startup and the move is logged (category `RunHistory`); if both exist the Data copy wins and the old one is left.
  Never in the install or repo folder; `run-history.db*` is git-ignored as a backstop.
- One table, `ActionDurationSamples`: successful steps only, keyed by pipeline + GroupPath + step Tag + occurrence
  + agent; the newest 20 per step and agent are kept. Written in the background, never in the run's path.
- Step identity: **renaming a step's Tag (or its group) starts a new history for it.** NodeIds change on every
  WatchList load, so they identify a step within a run only.
- Runs saved before this change have no GroupPath; their samples match the step Tag in any group.
- The step result in `session-snapshots.json` now also saves `NodeId`, `GroupPath`, `RebootSentUtc`, `BackOnlineUtc`.
  A rollback to an older controller still loads the file: it ignores the extra fields (tested).
- Deploy: `deploy/Invoke-Patch.ps1 -Apply` copies `run-history.db` to `_patchbackup\data-<stamp>\` before patching
  the controller (SHA256-checked). A rollback never restores it, and `-Rollback` without a stamp ignores
  `data-*` folders.
- Only the WPF controller records history. The standalone WebApi has none, so it will show "estimate unavailable".

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~TestControllerGrpc.Tests.Timeline"
Invoke-Pester -Path .\deploy\Invoke-Patch.Tests.ps1
```

## Known gaps
- Parts 2a, 2b and 3 are not built: no API, the Timeline tab is unchanged, and the estimator is not registered in
  DI yet (it gets its first consumer in Part 2a).
- RunWhen is forecast from the run's patch count only; an unknown RunWhen value is forecast as skipped, the same as
  the executor.

## Links
- [Prompt and requirements](Prompt_Timeline_Redesign.md)
- [Mockup](Timeline_Mockup.html)
