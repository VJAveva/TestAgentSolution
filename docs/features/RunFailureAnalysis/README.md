---
feature: RunFailureAnalysis
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/Timeline/RunFailureAnalysis.cs, TestControllerGrpc.Core/Timeline/RunFailureMail.cs, TestControllerGrpc.Core/Services/RunStatus.cs, TestControllerGrpc.Core/Services/PipelineExecutorBase.cs, TestControllerGrpc.Core/Services/ExecutionSessionManager.cs, TestControllerGrpc.Core/Timeline/RunForecaster.cs, TestController.Api/Controllers/TimelineController.cs, TestController.WebApi/Endpoints/TimelineEndpoints.cs, TestControllerGrpc/ViewModels/Execution/FailurePanelVM.cs, TestControllerGrpc/ViewModels/Execution/ExecutionDashboardVM.cs, TestControllerGrpc/Views/ExecutionDashboardWindow.xaml, TestControllerGrpc/Services/ActionPipelineExecutor.cs, TestController.WebClient/src/components/execution/FailurePanel.tsx, TestController.WebClient/src/stores/failureAnalysisStore.ts]
tests: [TestControllerGrpc.Tests/Timeline/RunFailureAnalysisTests.cs, TestControllerGrpc.Tests/Timeline/FailurePanelTests.cs, TestControllerGrpc.Tests/Services/StopOnFailureThroughRefTests.cs, TestControllerGrpc.Tests/Services/RunStatusTests.cs, TestController.WebApi.Tests/Timeline/TimelineEndpointTests.cs, TestController.WebClient/src/components/execution/SessionCard.test.tsx]
last-verified: 2026-12-03
---

# Why did this run fail?

## What it does
- A failed run shows a panel at the top of its card (WPF Execution Dashboard and web Monitor): a one-line verdict,
  e.g. "Install build failed on jvgr1 and jvhist (exit 1603). 12 later steps failed as a result.", then each root
  cause with its agent, start, duration (and expected duration when history exists), exit code, the last error lines
  of its output (redacted) and a link to its log.
- Root cause = the earliest failure. A later failure, or a step that never ran, is its consequence when it ran on the
  same agent after it, or only runs if it succeeds (a later step of a stop-on-failure sequence). A failure with no such
  link to an earlier one is a separate root cause. Consequences are collapsed: "12 more failures caused by this".
- Time lost: how long the run went on after the first root cause ended.
- Step chips: root causes carry a ROOT marker; consequences are dimmed and their tooltip says
  "Consequence of: Install build on jvgr1".
- The verdict and root causes are at the top of the result mail, and the verdict is saved with the run (history).
- Run status everywhere: **Succeeded** (no step failed), **Completed with failures** (every failure was allowed to
  continue), **Failed** (a failure stopped the run, or nothing succeeded).

## How to use
- WPF: Execution Dashboard > Pipeline tab: the panel sits under the run header. "Open log" opens the Unified Log for
  that run and agent. History panel: hover a run for its verdict; the selected run's verdict is above its actions.
- Web: Monitor > Pipeline: same panel and chip markers; "Open log" opens Monitor > Unified Log filtered to the agent.
  The status badge's tooltip carries the saved verdict.
- REST (permission `Pipeline_View`): `GET /api/execution/sessions/{sessionId}/failure-analysis` returns
  `{ hasFailures, analysis }` (`analysis` null when nothing failed); 400 for a malformed id, 404 for an unknown run.
  The IIS web tier forwards it to the controller (502 when unreachable). Session DTOs carry `failureVerdict`.
- Mail: nothing to configure. A SendMail step adds the block on top of the body (HTML mail: right after `<body>`)
  when the run has a failed step at that point.

## Config / files
- `session-snapshots.json`: each run saves `FailureVerdict` (null when nothing failed); older files load unchanged.
- Error lines come from the run's in-memory log (live runs); after a controller restart the recorded error message is
  used instead.
- Fixes shipped with this feature:
  - A `<Ref>` now runs its template's steps under the parent group's stop-on-failure rule, as if written inline.
    Before, a Ref swallowed its template's failure, so "Run stages (stop on first failure)" went on after
    Install build failed inside the InstallSanity parallel group. The timeline forecast follows the same rule.
  - The WPF run header said "Completed" (and the event reported "Success") for runs with failed steps.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~RunFailureAnalysisTests|FullyQualifiedName~FailurePanelTests|FullyQualifiedName~StopOnFailureThroughRefTests|FullyQualifiedName~RunStatusTests"
dotnet test TestController.WebApi.Tests -c Release --filter "FullyQualifiedName~TimelineEndpointTests"
cd TestController.WebClient; npx vitest run src/components/execution/SessionCard.test.tsx
```

## Known gaps
- Chips are matched to steps by agent + step name: a step name used twice on one agent gets the role of the first.
- A run restored without its plan (older session files) links consequences by agent only.
- The mail block uses no duration history, so it shows durations without "expected".

## Links
- [Run timeline](../PipelineTimeLineView/README.md): the plan model this analysis is built on.
