---
feature: PipelineTimeLineView
status: Done
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/Timeline/ActionDurationHistory.cs, TestControllerGrpc.Core/Timeline/DurationEstimator.cs, TestControllerGrpc.Core/Timeline/RunForecaster.cs, TestControllerGrpc.Core/Timeline/RunTimeline.cs, TestControllerGrpc/ViewModels/Execution/RunTimelineVM.cs, TestControllerGrpc/ViewModels/Execution/TimelineLayout.cs, TestControllerGrpc/Views/ExecutionDashboardWindow.xaml, TestController.WebClient/src/components/execution/TimelineView.tsx, TestController.WebClient/src/lib/timelineLayout.ts, TestController.WebClient/src/stores/runTimelineStore.ts, TestController.WebClient/src/types/timeline.ts, TestController.Api/Controllers/TimelineController.cs, TestController.WebApi/Endpoints/TimelineEndpoints.cs, TestController.Persistence/RunHistory/RunHistoryStore.cs, TestController.Persistence/RunHistory/RunHistoryLocation.cs, TestControllerGrpc.Core/Services/ExecutionSessionManager.cs, TestControllerGrpc.Core/Services/PipelineExecutorBase.cs, TestControllerGrpc/Services/AgentGrpcDispatcher.cs, TestController.WebApi/Services/StandaloneAgentDispatcher.cs, TestControllerGrpc/App.xaml.cs, deploy/Invoke-Patch.ps1]
tests: [TestControllerGrpc.Tests/Timeline/TimelineCaptureTests.cs, TestControllerGrpc.Tests/Timeline/RunForecastTests.cs, TestControllerGrpc.Tests/Timeline/RunTimelineTests.cs, TestControllerGrpc.Tests/Timeline/RunTimelineViewTests.cs, TestController.WebClient/src/lib/timelineLayout.test.ts, TestController.WebClient/src/stores/runTimelineStore.test.ts, TestController.WebClient/src/components/execution/TimelineView.test.tsx, TestController.WebApi.Tests/Timeline/TimelineEndpointTests.cs, deploy/Invoke-Patch.Tests.ps1]
last-verified: 2026-12-03
---

# Run timeline (elapsed / remaining / expected finish)

## What it does
- Goal: the Timeline tab shows one run on a real time axis with a "now" line, one row per agent in the run, and for
  every step its duration, expected time, remaining time and finish time (see the mockup and the prompt below).
- Built in parts. **Part 1a (done):** every step result records which plan node it ran, the resolved agent name,
  reboot sent / agent back online times, and the last output time while it runs; every successful step is saved
  to a duration history used for expected times.
- **Part 1b (done):** expected durations and the run forecast, as pure Core logic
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
- **Part 2a (done):** one timeline model (`RunTimeline`, built by `RunTimelineBuilder`) that the WPF view and the REST
  API both serve, so they show the same values.
  - Header: pipeline, status, run id, build, start, actual finish (finished run) or expected finish (lower bound
    flag + steps without estimate), steps done / total, failed count, progress and its done / failed / running /
    waiting shares.
  - Rows: Controller first, then the agents the run uses, never an unnamed row; each row points at the bar its left
    column describes (running step, next waiting step, or last failure). Other registered agents can be added as
    out-of-run rows (WPF "Only agents in this run" off).
  - Bars: one per step occurrence with kind, start / end (forecast for waiting steps), expected time and its
    source, timeout, exit code, failure reason, reboot sent / back online, last output time.
  - Running steps are now tracked from the moment they start. A run restored from disk has no saved plan: it shows
    the steps that ran and forecasts nothing. A step still running when a run is cancelled shows as failed at the
    run's end.
  - Run picker: the last 20 runs, running ones first; the first entry is the default selection.
- **Part 2b (done):** the WPF Timeline tab (Execution Dashboard) shows that model; it replaces the old Gantt
  (`TimelineVM` / `GanttRow`, removed).
- **Part 3 (done):** the web Monitor > Timeline tab shows the same model (it replaces the old web Gantt).

## How to use
- WPF: Execution Dashboard > **Timeline** tab.
  - Run picker: the last 20 runs, running ones first. It opens on the newest running run, else the newest finished
    one; a run you pick stays selected when another run starts.
  - Header: elapsed, remaining, expected finish (`≥ time` + "N steps without estimate" when it is a lower bound,
    "estimate unavailable" on a host without history), steps done / total, failed, and the progress bar split into
    done / failed / running / waiting. A finished run shows its actual finish and no now line.
  - Toolbar: zoom Fit run / 15 min / 1 h / 4 h, also Ctrl+wheel over the chart in both views (wider runs scroll sideways), Follow now (keeps the now line at about
    70% of the view), Only agents in this run (off adds the other registered agents as idle rows), Refresh, legend.
  - Rows: Controller first, then the run's agents. The left column shows the agent and what it is doing, e.g.
    `Execute RDI · 8m of ~24m · ~16m left`, `Idle · next: Sending Email ~23:46`, `Install build failed (exit 1603)`.
  - Bars: done (green), failed (red), running (blue) + expected remaining (dashed), over expected (amber), reboot
    window (dashed strip), waiting forecast (dashed outline). At least 6 px wide; a finished step that overran shows
    `+8m`. Hover for the full details; click, or Tab + Enter, opens the Unified Log for that run and agent.
  - Running now: one line per running step with started, elapsed, expected (and its number of runs), remaining,
    finish and progress.
  - Updates: the now line, running bars and header move every second without a redraw; the model is re-read
    (at most every 250 ms) on step progress, run start and run end.
- Web: Monitor > **Timeline** (`#/monitor/timeline`). Same header, toolbar, rows, bars, legend and Running now as
  WPF, with the same texts (`src/lib/timelineLayout.ts` mirrors `TimelineLayout.cs`).
  - Clicking a bar opens Monitor > Unified Log filtered to that run and agent.
  - "Only agents in this run" off adds the agents the web client knows about as "Not in this run" rows.
  - Updates: the now line and running bars move every second; the model is re-read (at most every 250 ms) on the
    SignalR `ActionProgress` of the run on screen, and the run list on `ExecutionStarted` / `ExecutionCompleted` /
    `ExecutionCancelled`. While the run is running it is also re-read every 5 s, in case the controller's events
    are not relayed to this hub.
  - Store: `useRunTimelineStore` (`src/stores/runTimelineStore.ts`).
- REST (permission `Pipeline_View`; enums are sent as text):
  - `GET /api/execution/timeline/runs` - the run picker.
  - `GET /api/execution/sessions/{sessionId}/timeline` - one run's model. 400 for a malformed id, 404 for an
    unknown run (only active runs and the last 50 are known).
  - Served by the controller with history-based estimates. The IIS web tier forwards both to the controller (502
    when it is unreachable); a standalone web tier answers for its own runs with every estimate "unavailable".
- The history fills by itself: from each finished run, and once at startup from the existing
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
- Web tier: the patch ships the COMMITTED bundle in `TestController.WebApi/wwwroot` (publish skips the SPA build).
  After a web client change run `npm run build`, copy `dist\*` over `TestController.WebApi\wwwroot`, commit both,
  then `Invoke-Patch.ps1 -Component web -IncludeSpa`. The script refuses `-IncludeSpa` when the bundle is older than
  the web client source (that is how the old Gantt timeline stayed live on JVGR22 after Part 3 was committed).
- Only the WPF controller records history. The standalone WebApi has none, so it will show "estimate unavailable".

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~TestControllerGrpc.Tests.Timeline"
dotnet test TestController.WebApi.Tests -c Release --filter "FullyQualifiedName~TimelineEndpointTests"
Invoke-Pester -Path .\deploy\Invoke-Patch.Tests.ps1
cd TestController.WebClient; npx vitest run src/lib/timelineLayout.test.ts src/stores/runTimelineStore.test.ts src/components/execution/TimelineView.test.tsx
```

## Known gaps
- RunWhen is forecast from the run's patch count only; an unknown RunWhen value is forecast as skipped, the same as
  the executor.

## Links
- [Prompt and requirements](Prompt_Timeline_Redesign.md)
- [Mockup](Timeline_Mockup.html)
