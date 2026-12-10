---
feature: ExecutionDashboard
status: Implemented
owner: Vinodkumar Javvadi
code: [TestControllerGrpc/Views/ExecutionDashboardWindow.xaml, TestControllerGrpc/ViewModels/Execution/ExecutionDashboardVM.cs, TestControllerGrpc/ViewModels/MainViewModel.Log.cs, TestControllerGrpc/ViewModels/MainViewModel.Helpers.cs, TestControllerGrpc.Core/Services/PipelineExecutorBase.cs, TestController.WebClient/src/hooks/useExecutionDashboard.tsx, TestController.WebClient/src/components/execution, TestController.Dashboard]
tests: [TestControllerGrpc.Tests/ViewModels/ExecutionDashboardFilterTests.cs, TestControllerGrpc.Tests/ViewModels/ExecutionDashboardLifecycleTests.cs, TestControllerGrpc.Tests/ViewModels/ExecutionDashboardToolbarTests.cs, TestControllerGrpc.Tests/ViewModels/ExecutionLogPipelineFilterTests.cs, TestControllerGrpc.Tests/Services/ConcurrentSessionTests.cs, TestController.WebApi.Tests/ExecutionDashboardEndpointsTests.cs, TestController.WebClient/src/hooks/useExecutionDashboard.test.ts, TestControllerGrpc.Tests/Services/SendMailDiagnosticsTests.cs]
last-verified: 2026-12-11
---

# Execution dashboard and live log

## What it does
- Step status Warning (amber ⚠, WPF tree/pills/history and web): the step did its job with something missing; it
  counts as passed and is never retried. Today only SendMail uses it: a missing Attachment or Embed file no longer
  fails the step - the mail is sent (Body used when the Embed is missing) with "Missing files: ..." appended.
- Session cards (live and recovered) show the product build plus the patches the run installed
  ([PatchBuild](../PatchBuild/README.md)).
- Shows running and recent sessions, their agents and a live, filterable log, in WPF and the web client.
- Updates come from execution events pushed over gRPC and SignalR, not polling.
- `TestController.Dashboard` is a separate read-only WPF viewer.

## How to use
- WPF: the execution dashboard window; web: the Execution views.
- The main WPF execution log's pipeline filter includes attributed execution events, actions, and agent output for the selected pipeline.
- REST: `/api/execution/*`. On the IIS tier the web client tries `/api/execution/proxy/dashboard-sessions` and falls back to the local path.

## Config / files
- No files; live state only.

## How to test
```powershell
dotnet test TestControllerGrpc.Tests --filter "FullyQualifiedName~ExecutionDashboard"
dotnet test TestController.WebApi.Tests --filter "FullyQualifiedName~ExecutionDashboard"
dotnet test TestControllerGrpc.Tests -c Release --filter "FullyQualifiedName~ExecutionLogPipelineFilterTests|FullyQualifiedName~ConcurrentSessionTests"
```

## Known gaps
- The main WPF execution log retains up to 10,000 entries and can drop buffered entries under heavy output; filtering cannot recover discarded entries or identify output without an associated agent lock.
- Open UI issues: [ISSUE_Sessions_Health_Implementation_Gaps.md](../../issues/ISSUE_Sessions_Health_Implementation_Gaps.md), [WPF_Controller_Defects_Issues1-7.md](../../issues/WPF_Controller_Defects_Issues1-7.md) (issue 2 fixed, the rest open).

## Links
- [LiveExecutionLog_SessionsPanel_Spec.md](LiveExecutionLog_SessionsPanel_Spec.md)
- Mockups: [mockups/LiveExecutionLog_Mockup.html](mockups/LiveExecutionLog_Mockup.html), [mockups/UseCaseExecution_Fixed_Mockup.html](mockups/UseCaseExecution_Fixed_Mockup.html), [mockups/execution_dashboard_mockup_v2 (2).html](<mockups/execution_dashboard_mockup_v2 (2).html>)
