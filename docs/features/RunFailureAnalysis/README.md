---
feature: RunFailureAnalysis
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc.Core/Timeline/StepFailureReasons.cs, TestControllerGrpc.Core/Timeline/InstallResultLine.cs, TestControllerGrpc.Core/Timeline/RunFailureAnalysis.cs, TestControllerGrpc.Core/Timeline/RunFailureMail.cs, TestControllerGrpc.Core/Services/RunStatus.cs, TestControllerGrpc.Core/Services/PipelineExecutorBase.cs, TestControllerGrpc.Core/Services/ExecutionSessionManager.cs, TestControllerGrpc.Core/Timeline/RunForecaster.cs, TestController.Api/Controllers/TimelineController.cs, TestController.WebApi/Endpoints/TimelineEndpoints.cs, TestControllerGrpc/ViewModels/Execution/FailurePanelVM.cs, TestControllerGrpc/ViewModels/Execution/ExecutionDashboardVM.cs, TestControllerGrpc/Views/ExecutionDashboardWindow.xaml, TestControllerGrpc/Services/ActionPipelineExecutor.cs, TestController.WebClient/src/components/execution/FailurePanel.tsx, TestController.WebClient/src/stores/failureAnalysisStore.ts]
tests: [TestControllerGrpc.Tests/Timeline/PlainReasonTests.cs, TestControllerGrpc.Tests/Timeline/RunFailureAnalysisTests.cs, TestControllerGrpc.Tests/Timeline/FailurePanelTests.cs, TestControllerGrpc.Tests/Services/StopOnFailureThroughRefTests.cs, TestControllerGrpc.Tests/Services/RunStatusTests.cs, TestController.WebApi.Tests/Timeline/TimelineEndpointTests.cs, TestController.WebClient/src/components/execution/SessionCard.test.tsx]
last-verified: 2026-12-05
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
- Each root cause has a plain reason and a next action, in this order of evidence: the install script's `RESULT` line
  (with a link to `\\<controller>\c$\TestResults\<build>\Install\<machine>\InstallSummary_<machine>_<build>.html`),
  a step timeout ("'Prepare agent' took longer than its 15-min Timeout on jvhist (usually 3 min)."), agent
  unreachable, an old script that logged "Setup.exe final return code: 0/3010" (installed, shown as a warning), a VM
  revert, the exit code's meaning, the last `[FAIL]` line. Same step + same reason on several nodes is one verdict:
  "Install build reported a failure on jvgr1 and jvhist; both had actually installed".
- Mail: subject starts with `FAILED - `, `PASSED WITH WARNINGS - ` or `PASSED - `; the block has a node table (node,
  stage reached = top-level group, result, reason, next action, summary link) and one "N steps did not run: ..."
  line. The original body follows under "PIPELINE NOTES (written before the run; ...)".
- Run summary for a failed run: "2 of 30 actions failed; the run stopped" (or "All N actions failed" / "The run
  failed before any action ran").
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
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~PlainReasonTests|FullyQualifiedName~RunFailureAnalysisTests|FullyQualifiedName~FailurePanelTests|FullyQualifiedName~StopOnFailureThroughRefTests|FullyQualifiedName~RunStatusTests"
dotnet test TestController.WebApi.Tests -c Release --filter "FullyQualifiedName~TimelineEndpointTests"
cd TestController.WebClient; npx vitest run src/components/execution/SessionCard.test.tsx
```

## Known gaps
- Chips are matched to steps by agent + step name: a step name used twice on one agent gets the role of the first.
- A run restored without its plan (older session files) links consequences by agent only.
- The mail block uses no duration history, so it shows durations without "expected".
- Text in the static mail body (e.g. "Smoke sets Set1-Set3 run") is not hidden when it did not happen; it is only
  moved under "Pipeline notes".
- The summary link is built from the build and machine names; it is not checked to exist.

## Links
- [Run timeline](../PipelineTimeLineView/README.md): the plan model this analysis is built on.
