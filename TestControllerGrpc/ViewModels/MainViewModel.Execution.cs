using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using TestController.Api.Contracts;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Helpers;
using TestControllerGrpc.Identity;
using TestControllerGrpc.Models;
using TestControllerGrpc.Core.Maintenance;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels.Execution;
using TestControllerGrpc.Views.Dialogs;

namespace TestControllerGrpc.ViewModels;

// ?? Execution: Trigger, Execute, Cancel, Reset, Retry ???????????????
public sealed partial class MainViewModel
{
    /// <summary>
    /// Resolves the current IUserContext for authorization checks.
    /// In Default mode, returns the synthetic Default WPF user.
    /// In Secured mode, builds context from AuthClient.CurrentUser.
    /// </summary>
    private IUserContext GetCurrentUserContext()
    {
        var authUser = _authClient.CurrentUser;
        if (authUser is null)
            return DefaultUser.ForClient(ClientKind.Wpf);

        return new SyntheticUserContext(
            userId: authUser.UserId,
            displayName: authUser.DisplayName,
            clientKind: ClientKind.Wpf,
            roles: [authUser.Role]);
    }

    /// <summary>
    /// Stamps the triggering user's attribution onto the execution context so the run's
    /// session (and every surface bound to it) shows "by &lt;user&gt;". Attribution only —
    /// the OS execution identity remains the Controller.
    /// </summary>
    private void StampOwner(PipelineExecutionContext ctx)
    {
        var user = GetCurrentUserContext();
        ctx.UserId = user.UserId;
        ctx.UserDisplayName = user.DisplayName;
        ctx.UserRole = user.Roles.FirstOrDefault() ?? "Default";
    }

    /// <summary>
    /// Acquires the single-run pipeline lock for a WPF-initiated trigger.
    /// Single-run: ANY active lock (any user, any role, the owner and Administrator
    /// included) blocks the trigger — the only path forward is Cancel. Returns the
    /// per-acquisition token to thread into the execution context, or <c>null</c> when
    /// the pipeline already has an active run (the conflict dialog is shown).
    /// </summary>
    private string? AcquirePipelineLock(string tag, string? borrowedByTemplate = null)
    {
        var user = GetCurrentUserContext();
        var owner = new TestControllerGrpc.Locking.OwnerIdentity(user.UserId, user.DisplayName, ClientKind.Wpf);
        var result = _lockRegistry.TryAcquire(tag, owner, TestControllerGrpc.Locking.LockKind.Trigger);
        if (result is TestControllerGrpc.Locking.AcquireResult.Conflict conflict)
        {
            var dto = LockMapper.ToDto(conflict.ExistingLock);
            AddLog(
                $"Cannot run {DescribeRunTarget(tag, borrowedByTemplate)} - it is locked by "
                + $"{dto.OwnerDisplayName} ({dto.OwnerClientKind}). Cancel that run or wait for it to finish.",
                LogSeverity.Warning);
            ShowLockConflictDialog(dto);
            return null;
        }
        return (result as TestControllerGrpc.Locking.AcquireResult.Success)?.Lock.Token ?? string.Empty;
    }

    /// <summary>
    /// Names the pipeline a refusal is about, and the template that borrowed it. "locked by Ravi"
    /// alone is unintelligible to someone who clicked Run on a template, not on that pipeline.
    /// </summary>
    private static string DescribeRunTarget(string pipelineTag, string? borrowedByTemplate) =>
        string.IsNullOrEmpty(borrowedByTemplate)
            ? $"pipeline '{pipelineTag}'"
            : $"pipeline '{pipelineTag}' (borrowed by template '{borrowedByTemplate}')";

    /// <summary>Maintenance dispatch gate for WPF triggers: true = blocked (already logged and cleaned up).</summary>
    private bool IsBlockedByMaintenance(string tag, IReadOnlyList<string> requiredAgents, string? pipelineToken, PipelineSession session)
    {
        var unavailable = _maintenanceState is null
            ? null
            : DispatchGate.GetMaintenanceBlockers(_maintenanceState, requiredAgents);
        if (unavailable is null) return false;

        var detail = string.Join("\n", unavailable.BlockedNodes.Select(b => $"  {b.NodeId} \u2014 {b.Reason}"));
        AddLog($"Cannot start '{tag}' \u2014 agent(s) in maintenance:\n{detail}", LogSeverity.Warning);
        if (pipelineToken is not null)
            _lockRegistry.TryRelease(tag, pipelineToken);
        Application.Current?.Dispatcher.InvokeAsync(() => ActiveSessions.Remove(session));
        return true;
    }

    // ── Maintenance activity → execution log ─────────────────────────
    // Every revert/reboot phase tick and terminal outcome is mirrored into the main execution log so fleet
    // maintenance appears alongside pipeline runs. Fires on the engine's background thread; AddLog is thread-safe.
    private void OnMaintenanceProgressLog(object? sender, MaintenanceProgress p)
        => AddLog($"[Maintenance] {p.NodeId}: {p.Message} (step {p.StepNumber}/{p.StepCount}, {p.Phase})",
            LogSeverity.Info, agentName: p.NodeId);

    private void OnMaintenanceCompletedLog(object? sender, MaintenanceOperation op)
    {
        var severity = op.State switch
        {
            MaintenanceOperationState.Succeeded => LogSeverity.Success,
            MaintenanceOperationState.Cancelled => LogSeverity.Warning,
            MaintenanceOperationState.Failed => LogSeverity.Error,
            _ => LogSeverity.Info,
        };
        var elapsed = (op.CompletedUtc ?? DateTimeOffset.UtcNow) - op.StartedUtc;
        string detail;
        if (op.State == MaintenanceOperationState.Succeeded)
        {
            detail = $"in {(int)elapsed.TotalMinutes}m {elapsed.Seconds:D2}s";
        }
        else
        {
            detail = $"at {op.FailurePhase?.ToString() ?? op.Phase.ToString()}";
            if (op.ExitCode is int code && code != 0)
                detail += $" (exit {code})";
        }
        AddLog($"[Maintenance] {op.NodeId}: {op.Kind} {op.State} {detail}.", severity, agentName: op.NodeId);
    }

    private bool CanTriggerEvent
    {
        get
        {
            if (SelectedNode?.NodeKind != NodeKinds.Event) return false;
            var tag = (SelectedNode.Parent?.ModelObject as WatchItemConfig)?.Tag;
            if (tag is not null && _lockStateService.HasActiveLock(tag)) return false;
            return _capabilityChecker.Can(Permission.Pipeline_Trigger, tag);
        }
    }

    /// <summary>Trigger a single Event node's pipeline.</summary>
    [RelayCommand(CanExecute = nameof(CanTriggerEvent), AllowConcurrentExecutions = true)] 
    private async Task TriggerEvent()
    {
        var partial = TakePendingPartialRun();
        if (SelectedNode?.ModelObject is not EventConfig ev) return;

        var wiNode = SelectedNode.Parent;
        var wiConfig = wiNode?.ModelObject as WatchItemConfig;
        var tag = wiConfig?.Tag ?? "Event";

        if (IsWatchItemRunning(tag))
        {
            AddLog($"WatchItem '{tag}' is already running");
            return;
        }

        // Phase 2a: Authorization guard — runs before lock acquisition
        try
        {
            await _pipelineGuard.AuthorizeAsync(GetCurrentUserContext(), Permission.Pipeline_Trigger, tag);
        }
        catch (PipelineAuthorizationDeniedException ex)
        {
            AddLog($"Trigger denied for '{tag}': {ex.Message}", LogSeverity.Warning);
            ShowAuthorizationDeniedDialog(ex.Message);
            return;
        }

        WriteBackAll();

        // After write-back so the checks see what will actually run, before the lock so a blocked
        // run never occupies the pipeline.
        if (!PassesPreflight(SelectedNode, tag, PreflightScope.Pipeline)) return;

        // Single-run pipeline lock — ANY active run blocks (owner included). Path is Cancel.
        var pipelineToken = AcquirePipelineLock(tag);
        if (pipelineToken is null) return;

        // Keep this run's lock alive so the expiry sweeper never reaps it mid-run.
        using var pipelineLockRenewal = new TestControllerGrpc.Locking.LockRenewalTimer(
            _lockRegistry, tag, pipelineToken, _lockRegistry.RenewalInterval);

        var session = CreateSession(tag);
        var eventNode = SelectedNode;

        var ctx = new PipelineExecutionContext
        {
            WatchItemPath = wiConfig?.Path ?? "",
            TriggerFileName = partial is { } p ? $"[ManualTrigger:{ev.Type}] partial run: {p.Path}" : $"[ManualTrigger:{ev.Type}]",
            Parameters = CollectInitializeParameters(SelectedNode),
            SessionId = session.SessionId,
            RunSkips = partial?.Skips ?? new HashSet<IActionNode>(),
        };
        if (partial is { } run) AddLog($"[{session.SessionId}] partial run: {run.Path} ({run.Skips.Count} earlier step(s) skipped)",
            sessionId: session.SessionId, watchItemTag: tag);
        StampOwner(ctx);

        // Acquire agent locks
        var requiredAgents = wiConfig != null
            ? AgentResolver.ExtractAgentNames(ev, ctx.Parameters, _config.Templates)
            : [];
        if (IsBlockedByMaintenance(tag, requiredAgents, pipelineToken, session)) return;
        if (requiredAgents.Count > 0)
        {
            var wpfUser = $"WPF/{Environment.UserName}@{Environment.MachineName}";
            var (locked, conflicts) = _lockManager.TryLockAgents(
                requiredAgents, session.SessionId, tag, wpfUser, "WPF");
            if (!locked)
            {
                var conflictMsg = string.Join("\n",
                    conflicts.Select(c => $"  {c.AgentName} - locked by {c.UserId} ({c.WatchItemTag})"));
                AddLog($"Cannot start '{tag}' - agents are busy:\n{conflictMsg}", LogSeverity.Warning);
                _lockRegistry.TryRelease(tag, pipelineToken);
                Application.Current?.Dispatcher.InvokeAsync(() => ActiveSessions.Remove(session));
                return;
            }            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"Event execution: {tag}",
            });        }

        eventNode.SetStatusRecursive("Running");
        eventNode.PropagateStatusUp();
        AddLog($"[{session.SessionId}] Triggered Event: {ev.Type} on {tag}", sessionId: session.SessionId, watchItemTag: tag);

        _events.Publish(new ExecutionStartedEvent(session.SessionId, tag, ev.Type, "WPF"));

        try
        {
            await _executor.ExecuteEventTrackedAsync(tag, ev, ctx, session.Cts.Token);
            eventNode.ExecutionStatus = "Success";
            eventNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Event completed: {ev.Type}", LogSeverity.Success);
            var execSession = _sessionManager.GetSession(session.SessionId)
                ?? _sessionManager.GetLastSession(tag);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Success",
                execSession?.SucceededCount ?? 0, execSession?.FailedCount ?? 0, execSession?.TotalActions ?? 0));
        }
        catch (OperationCanceledException)
        {
            eventNode.CancelWithDescendants();
            eventNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Event cancelled: {ev.Type}", LogSeverity.Warning);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Cancelled", 0, 0, 0));
        }
        catch (RpcException rpcEx) when (rpcEx.StatusCode == StatusCode.Aborted)
        {
            // Pipeline lock conflict — extract PipelineLockDto from trailers
            var lockDto = ExtractLockDtoFromTrailers(rpcEx);
            if (lockDto is not null)
            {
                AddLog($"Pipeline '{tag}' is locked by {lockDto.OwnerDisplayName} ({lockDto.OwnerClientKind})", LogSeverity.Warning);
                ShowLockConflictDialog(lockDto);
            }
            else
            {
                AddLog($"[{session.SessionId}] Trigger aborted: {rpcEx.Status.Detail}", LogSeverity.Warning);
            }
            eventNode.SetStatusRecursive("Idle");
            eventNode.PropagateStatusUp();
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Blocked", 0, 0, 0));
        }
        catch (Exception ex)
        {
            // Check for HTTP 409 conflict (REST path)
            if (ex is HttpRequestException httpEx && httpEx.StatusCode == HttpStatusCode.Conflict)
            {
                var lockDto = await ExtractLockDtoFromHttpExceptionAsync(ex);
                if (lockDto is not null)
                {
                    AddLog($"Pipeline '{tag}' is locked by {lockDto.OwnerDisplayName} ({lockDto.OwnerClientKind})", LogSeverity.Warning);
                    ShowLockConflictDialog(lockDto);
                    eventNode.SetStatusRecursive("Idle");
                    eventNode.PropagateStatusUp();
                    _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Blocked", 0, 0, 0));
                    return;
                }
            }

            _logger.LogError(ex, "Event execution failed: {EventType}", ev.Type);
            eventNode.SetFailed(ex.Message);
            eventNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Event failed: {ev.Type} \u2014 {ex.Message}", LogSeverity.Error);
            ScrollLogToLastError();
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Failed", 0, 0, 0));
        }
        finally
        {
            _lockRegistry.TryRelease(tag, pipelineToken);
            _lockManager.ReleaseSession(session.SessionId);
            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"Event completed: {tag}",
            });
            CompleteSession(session);
        }
    }

    private bool CanTriggerWatchItem
    {
        get
        {
            if (SelectedNode?.NodeKind != NodeKinds.WatchItem) return false;
            var tag = (SelectedNode.ModelObject as WatchItemConfig)?.Tag;
            if (tag is not null && _lockStateService.HasActiveLock(tag)) return false;
            return _capabilityChecker.Can(Permission.Pipeline_Trigger, tag);
        }
    }

    /// <summary>Trigger ALL events on the selected WatchItem.</summary>
    [RelayCommand(CanExecute = nameof(CanTriggerWatchItem), AllowConcurrentExecutions = true)]
    private async Task TriggerWatchItem()
    {
        if (SelectedNode?.ModelObject is not WatchItemConfig wi) return;

        if (IsWatchItemRunning(wi.Tag))
        {
            AddLog($"WatchItem '{wi.Tag}' is already running");
            return;
        }

        // Phase 2a: Authorization guard — runs before lock acquisition
        try
        {
            await _pipelineGuard.AuthorizeAsync(GetCurrentUserContext(), Permission.Pipeline_Trigger, wi.Tag);
        }
        catch (PipelineAuthorizationDeniedException ex)
        {
            AddLog($"Trigger denied for '{wi.Tag}': {ex.Message}", LogSeverity.Warning);
            ShowAuthorizationDeniedDialog(ex.Message);
            return;
        }

        WriteBackAll();

        if (!PassesPreflight(SelectedNode, wi.Tag, PreflightScope.Pipeline)) return;

        // Single-run pipeline lock — ANY active run blocks (owner included). Path is Cancel.
        var pipelineToken = AcquirePipelineLock(wi.Tag);
        if (pipelineToken is null) return;

        // Keep this run's lock alive so the expiry sweeper never reaps it mid-run.
        using var pipelineLockRenewal = new TestControllerGrpc.Locking.LockRenewalTimer(
            _lockRegistry, wi.Tag, pipelineToken, _lockRegistry.RenewalInterval);

        var session = CreateSession(wi.Tag);
        var wiNode = SelectedNode;

        // Acquire agent locks for all agents across all events
        var parameters = CollectInitializeParameters(SelectedNode);
        var requiredAgents = AgentResolver.ExtractAgentNames(wi, parameters, _config.Templates);
        if (IsBlockedByMaintenance(wi.Tag, requiredAgents, pipelineToken, session)) return;
        if (requiredAgents.Count > 0)
        {
            var wpfUser = $"WPF/{Environment.UserName}@{Environment.MachineName}";
            var (locked, conflicts) = _lockManager.TryLockAgents(
                requiredAgents, session.SessionId, wi.Tag, wpfUser, "WPF");
            if (!locked)
            {
                var conflictMsg = string.Join("\n",
                    conflicts.Select(c => $"  {c.AgentName} - locked by {c.UserId} ({c.WatchItemTag})"));
                AddLog($"Cannot start '{wi.Tag}' - agents are busy:\n{conflictMsg}", LogSeverity.Warning);
                _lockRegistry.TryRelease(wi.Tag, pipelineToken);
                Application.Current?.Dispatcher.InvokeAsync(() => ActiveSessions.Remove(session));
                return;
            }            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"WatchItem execution: {wi.Tag}",
            });        }

        wiNode.SetStatusRecursive("Running");
        wiNode.PropagateStatusUp();
        AddLog($"[{session.SessionId}] Triggered WatchItem: {wi.Tag} ({wi.Events.Count} events)",
            sessionId: session.SessionId, watchItemTag: wi.Tag);

        _events.Publish(new ExecutionStartedEvent(session.SessionId, wi.Tag, "All", "WPF"));

        var allSuccess = true;
        try
        {
            foreach (var ev in wi.Events)
            {
                if (session.Cts.IsCancellationRequested) break;

                var ctx = new PipelineExecutionContext
                {
                    WatchItemPath = wi.Path,
                    TriggerFileName = $"[ManualTrigger:{ev.Type}]",
                    SessionId = session.SessionId,
                    Parameters = parameters,
                };
                StampOwner(ctx);
                var evNode = wiNode.Children.FirstOrDefault(c =>
                    ReferenceEquals(c.ModelObject, ev));
                if (evNode is not null) evNode.SetStatusRecursive("Running");

                try
                {
                    await _executor.ExecuteEventTrackedAsync(wi.Tag, ev, ctx, session.Cts.Token);
                    if (evNode is not null)
                    {
                        evNode.ExecutionStatus = "Success";
                        evNode.PropagateStatusUp();
                    }
                }
                // Must precede catch(Exception): it would swallow the cancellation, the outer
                // handler would never run, and every node painted Running optimistically before
                // dispatch would stay on a spinner forever.
                catch (OperationCanceledException)
                {
                    allSuccess = false;
                    evNode?.CancelWithDescendants();
                    evNode?.PropagateStatusUp();
                    AddLog($"[{session.SessionId}] Event cancelled: {ev.Type}", LogSeverity.Warning);
                    throw;
                }
                catch (Exception ex)
                {
                    allSuccess = false;
                    if (evNode is not null)
                    {
                        evNode.SetFailed(ex.Message);
                        evNode.PropagateStatusUp();
                    }
                    AddLog($"[{session.SessionId}] Event failed: {ev.Type} - {ex.Message}", LogSeverity.Error);
                }
            }
            wiNode.ExecutionStatus = allSuccess ? "Success" : "Failed";
            wiNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] WatchItem {(allSuccess ? "completed" : "completed with errors")}: {wi.Tag}",
                allSuccess ? LogSeverity.Success : LogSeverity.Error);
            if (!allSuccess) ScrollLogToLastError();
            var execSession = _sessionManager.GetSession(session.SessionId)
                ?? _sessionManager.GetLastSession(wi.Tag);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, wi.Tag, allSuccess ? "Success" : "Failed",
                execSession?.SucceededCount ?? 0, execSession?.FailedCount ?? 0, execSession?.TotalActions ?? 0));
        }
        catch (OperationCanceledException)
        {
            wiNode.CancelWithDescendants();
            wiNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] WatchItem cancelled: {wi.Tag}", LogSeverity.Warning);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, wi.Tag, "Cancelled", 0, 0, 0));
        }
        finally
        {
            _lockRegistry.TryRelease(wi.Tag, pipelineToken);
            _lockManager.ReleaseSession(session.SessionId);
            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"WatchItem completed: {wi.Tag}",
            });
            CompleteSession(session);
        }
    }

    private bool CanCancelExecution =>
        ActiveSessions.Any(s => s.Status == "Running")
        && _capabilityChecker.Can(Permission.Pipeline_Cancel);

    /// <summary>Cancel all running executions.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelExecution))]
    private async Task CancelExecution()
    {
        var userContext = GetCurrentUserContext();
        foreach (var session in ActiveSessions.Where(s => s.Status == "Running").ToList())
        {
            // Phase 2a: Authorize cancel per pipeline
            try
            {
                await _pipelineGuard.AuthorizeAsync(userContext, Permission.Pipeline_Cancel, session.WatchItemTag);
            }
            catch (PipelineAuthorizationDeniedException ex)
            {
                AddLog($"Cancel denied for '{session.WatchItemTag}': {ex.Message}", LogSeverity.Warning);
                ShowAuthorizationDeniedDialog(ex.Message);
                continue;
            }

            session.Cancel();
            AddLog($"[{session.SessionId}] Cancellation requested for {session.WatchItemTag}");
        }
        _executionCts?.Cancel();
    }

    /// <summary>
    /// Cancel a specific pipeline session.
    /// Phase 1.12: funnels through <c>CancelSessionRequestEvent</c> so every
    /// cancel request - from the tree context menu, the multi-session
    /// dashboard, or any future caller - flows through the single handler
    /// in <c>MainViewModel.cs</c> that owns the <c>PipelineSession</c> CTS.
    /// </summary>
    [RelayCommand]
    private void CancelSession(PipelineSession? session)
    {
        if (session is null) return;
        _events.Publish(new CancelSessionRequestEvent { SessionId = session.SessionId });
    }

    /// <summary>Reset all execution status indicators to Idle.</summary>
    [RelayCommand]
    private void ResetStatus()
    {
        WatchListRoot?.ResetStatus();
        AddLog("Execution status reset");
    }

    private bool CanTriggerAllWatchItems =>
        SelectedNode?.NodeKind == NodeKinds.WatchList
        && _capabilityChecker.Can(Permission.Pipeline_Trigger);

    /// <summary>
    /// Trigger ALL WatchItems in parallel.
    /// Each WatchItem gets its own PipelineSession and runs concurrently.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanTriggerAllWatchItems), AllowConcurrentExecutions = true)]
    private async Task TriggerAllWatchItems()
    {
        if (_config.WatchItems.Count == 0) { AddLog("No WatchItems to execute"); return; }

        WriteBackAll();

        var enabledItems = _config.WatchItems.Where(wi => wi.IsEnabled).ToList();

        // Only mark enabled WatchItem nodes as Running; disabled items stay Idle
        if (WatchListRoot is not null)
        {
            WatchListRoot.ExecutionStatus = "Running";
            foreach (var wi in enabledItems)
            {
                var node = WatchListRoot.Children.FirstOrDefault(c => ReferenceEquals(c.ModelObject, wi));
                node?.SetStatusRecursive("Running");
            }
        }
        AddLog($"Triggered ALL WatchItems ({enabledItems.Count} enabled items) - parallel");

        var tasks = enabledItems.Select(async wi =>
        {
            if (IsWatchItemRunning(wi.Tag))
            {
                AddLog($"WatchItem '{wi.Tag}' is already running — skipping");
                return true;
            }

            // Single-run pipeline lock — ANY active run blocks (owner included); skip if held.
            var pipelineToken = AcquirePipelineLock(wi.Tag);
            if (pipelineToken is null) return true; // skip locked pipeline, not a batch failure

            // Keep this run's lock alive so the expiry sweeper never reaps it mid-run.
            using var pipelineLockRenewal = new TestControllerGrpc.Locking.LockRenewalTimer(
                _lockRegistry, wi.Tag, pipelineToken, _lockRegistry.RenewalInterval);

            var session = CreateSession(wi.Tag);
            var wiNode = WatchListRoot?.Children.FirstOrDefault(c =>
                ReferenceEquals(c.ModelObject, wi));

            // Acquire agent locks so Fleet cards turn blue during execution
            var parameters = wiNode != null
                ? CollectInitializeParameters(wiNode)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var requiredAgents = AgentResolver.ExtractAgentNames(wi, parameters, _config.Templates);
            if (IsBlockedByMaintenance(wi.Tag, requiredAgents, pipelineToken, session)) return true;
            if (requiredAgents.Count > 0)
            {
                var wpfUser = $"WPF/{Environment.UserName}@{Environment.MachineName}";
                var (locked, conflicts) = _lockManager.TryLockAgents(
                    requiredAgents, session.SessionId, wi.Tag, wpfUser, "WPF");
                if (!locked)
                {
                    var conflictMsg = string.Join(", ",
                        conflicts.Select(c => $"{c.AgentName}←{c.UserId}"));
                    AddLog($"Cannot start '{wi.Tag}' — agents busy: {conflictMsg}", LogSeverity.Warning);
                    _lockRegistry.TryRelease(wi.Tag, pipelineToken);
                    await Application.Current!.Dispatcher.InvokeAsync(() => ActiveSessions.Remove(session));
                    return true; // skip this WatchItem, not a failure of the batch
                }
                _events.Publish(new AgentLocksChangedEvent
                {
                    Locks = _lockManager.GetAllLocks()
                        .Select(l => new AgentLockInfo
                        {
                            AgentName = l.AgentName, SessionId = l.SessionId,
                            WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                            Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                        }).ToList(),
                    Reason = $"TriggerAll execution: {wi.Tag}",
                });
            }

            await Application.Current!.Dispatcher.InvokeAsync(() =>
            {
                if (wiNode is not null) wiNode.SetStatusRecursive("Running");
            });

            _events.Publish(new ExecutionStartedEvent(session.SessionId, wi.Tag, "All", "WPF"));

            var wiSuccess = true;
            try
            {
                foreach (var ev in wi.Events)
                {
                    if (session.Cts.IsCancellationRequested) break;

                    var ctx = new PipelineExecutionContext
                    {
                        WatchItemPath = wi.Path,
                        TriggerFileName = $"[ManualTriggerAll:{ev.Type}]",
                        SessionId = session.SessionId,
                        Parameters = parameters,
                    };
                    StampOwner(ctx);
                    try
                    {
                        await _executor.ExecuteEventTrackedAsync(wi.Tag, ev, ctx, session.Cts.Token);
                    }
                    catch (Exception ex)
                    {
                        wiSuccess = false;
                        AddLog($"[{session.SessionId}] Event failed: {wi.Tag}/{ev.Type} — {ex.Message}", LogSeverity.Error);
                    }
                }

                await Application.Current!.Dispatcher.InvokeAsync(() =>
                {
                    if (wiNode is not null)
                    {
                        wiNode.ExecutionStatus = wiSuccess ? "Success" : "Failed";
                        if (!wiSuccess) wiNode.FailureMessage = "One or more events failed";
                        wiNode.PropagateStatusUp();
                    }
                });

                _events.Publish(new ExecutionCompletedEvent(
                    session.SessionId, wi.Tag, wiSuccess ? "Success" : "Failed", 0, 0, 0));
            }
            catch (OperationCanceledException)
            {
                await Application.Current!.Dispatcher.InvokeAsync(() =>
                {
                    if (wiNode is not null) wiNode.SetFailed("Cancelled");
                });
                _events.Publish(new ExecutionCompletedEvent(
                    session.SessionId, wi.Tag, "Cancelled", 0, 0, 0));
            }
            finally
            {
                _lockRegistry.TryRelease(wi.Tag, pipelineToken);
                _lockManager.ReleaseSession(session.SessionId);
                _events.Publish(new AgentLocksChangedEvent
                {
                    Locks = _lockManager.GetAllLocks()
                        .Select(l => new AgentLockInfo
                        {
                            AgentName = l.AgentName, SessionId = l.SessionId,
                            WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                            Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                        }).ToList(),
                    Reason = $"TriggerAll completed: {wi.Tag}",
                });
                await Application.Current!.Dispatcher.InvokeAsync(() => CompleteSession(session));
            }

            return wiSuccess;
        });

        var results = await Task.WhenAll(tasks);
        var allSuccess = results.All(r => r);

        if (WatchListRoot is not null)
            WatchListRoot.ExecutionStatus = allSuccess ? "Success" : "Failed";
        AddLog($"All WatchItems {(allSuccess ? "completed" : "completed with errors")}",
            allSuccess ? LogSeverity.Success : LogSeverity.Error);
        if (!allSuccess) ScrollLogToLastError();
    }

    /// <summary>
    /// The tree node the execute commands act on. Comes from the selection coordinator, which is
    /// also what activates the properties pane - so the context menu and the run can never target
    /// different nodes.
    /// </summary>
    private TreeNodeViewModel? ActiveExecNode => _selection.ExecTarget;

    private bool CanExecuteGroup
    {
        get
        {
            var node = ActiveExecNode;
            if (node?.NodeKind != NodeKinds.ActionGroup) return false;
            if (node.ModelObject is not ActionGroupConfig ag) return false;
            if (!IsRunnableNode(node)) return false;
            if (_lockStateService.HasActiveLock(ScopedRunTag(node, ag.Tag))) return false;
            // A node in the Templates tree has no owning pipeline and therefore no assignment to check.
            // AuthorizationService has no unscoped Pipeline_Trigger rule for Engineers, so gating it here
            // would disable the button for exactly the people who use templates.
            var pipelineTag = FindWatchItemTag(node);
            return pipelineTag is null || _capabilityChecker.Can(Permission.Pipeline_Trigger, pipelineTag);
        }
    }

    /// <summary>Execute a single ActionGroup and its children (from the WatchList or the Templates tree).</summary>
    [RelayCommand(CanExecute = nameof(CanExecuteGroup), AllowConcurrentExecutions = true)]
    private async Task ExecuteGroup()
    {
        var node = ActiveExecNode;
        if (node?.ModelObject is not ActionGroupConfig ag) return;

        // A Templates-library node has no parameters of its own; ask which pipeline to borrow from.
        string? borrowed = null;
        if (OwningTemplateId(node) is not null)
        {
            if (!TryPickTemplatePipeline(node, out var picked)) return;
            borrowed = picked;
        }

        var tag = borrowed ?? ScopedRunTag(node, ag.Tag);
        var borrowedTemplate = borrowed is null ? null : OwningTemplateId(node);
        if (IsWatchItemRunning(tag))
        {
            AddLog($"Cannot run {DescribeRunTarget(tag, borrowedTemplate)} - a run is already in progress.",
                LogSeverity.Warning);
            return;
        }

        // Authorization before any lock is taken, exactly as the root trigger does. A scoped run
        // dispatches real work to real agents, so it cannot be less gated than the pipeline it belongs to.
        var pipelineTag = FindWatchItemTag(node) ?? borrowed;
        if (pipelineTag is not null)
        {
            try
            {
                await _pipelineGuard.AuthorizeAsync(
                    GetCurrentUserContext(), Permission.Pipeline_Trigger, pipelineTag);
            }
            catch (PipelineAuthorizationDeniedException ex)
            {
                AddLog($"Run denied for group '{ag.Tag}' on {DescribeRunTarget(pipelineTag, borrowedTemplate)}: {ex.Message}",
                    LogSeverity.Warning);
                ShowAuthorizationDeniedDialog(ex.Message);
                return;
            }
        }

        WriteBackAll();

        // Single-run pipeline lock, same as a root trigger: a scoped run still occupies the pipeline,
        // and the WebClient's node-run takes this lock, so skipping it here would let the two hosts
        // run the same pipeline at once.
        if (!PassesPreflight(node, tag, PreflightScope.Node, borrowedTemplate)) return;

        var pipelineToken = AcquirePipelineLock(tag, borrowedTemplate);
        if (pipelineToken is null) return;

        using var pipelineLockRenewal = new TestControllerGrpc.Locking.LockRenewalTimer(
            _lockRegistry, tag, pipelineToken, _lockRegistry.RenewalInterval);

        var session = CreateSession(tag);
        var wiConfig = FindAncestorModel<WatchItemConfig>(node);
        var ctx = new PipelineExecutionContext
        {
            WatchItemPath = wiConfig?.Path ?? "",
            WatchItemTag = pipelineTag ?? "",
            TriggerFileName = $"[ManualTrigger:Group:{ag.Tag}]",
            Parameters = ParametersForRun(node, borrowed),
            SessionId = session.SessionId,
        };
        StampOwner(ctx);

        // Acquire agent locks so Registry/Monitor reflect live status
        var requiredAgents = AgentResolver.ExtractAgentNames(ag, ctx.Parameters, _config.Templates);
        if (IsBlockedByMaintenance(tag, requiredAgents, pipelineToken, session)) return;
        if (requiredAgents.Count > 0)
        {
            var wpfUser = $"WPF/{Environment.UserName}@{Environment.MachineName}";
            var (locked, conflicts) = _lockManager.TryLockAgents(
                requiredAgents, session.SessionId, tag, wpfUser, "WPF");
            if (!locked)
            {
                var conflictMsg = string.Join("\n",
                    conflicts.Select(c => $"  {c.AgentName} \u2190 locked by {c.UserId} ({c.WatchItemTag})"));
                AddLog($"Cannot start group '{ag.Tag}' \u2014 agents are busy:\n{conflictMsg}", LogSeverity.Warning);
                _lockRegistry.TryRelease(tag, pipelineToken);
                Application.Current?.Dispatcher.InvokeAsync(() => ActiveSessions.Remove(session));
                return;
            }
            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"Group execution: {ag.Tag}",
            });
        }

        var groupNode = node;
        if (borrowed is not null) BeginProgressScope(tag, groupNode);
        groupNode.SetStatusRecursive("Running");
        groupNode.PropagateStatusUp();
        AddLog($"[{session.SessionId}] Triggered ActionGroup: {ag.Tag}", sessionId: session.SessionId, watchItemTag: tag);

        _events.Publish(new ExecutionStartedEvent(session.SessionId, tag, $"Group:{ag.Tag}", "WPF"));

        try
        {
            await _executor.ExecuteGroupTrackedAsync(tag, ag, ctx, session.Cts.Token);
            groupNode.CompleteRun();
            groupNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] ActionGroup completed: {ag.Tag}", LogSeverity.Success);
            var execSession = _sessionManager.GetSession(session.SessionId)
                ?? _sessionManager.GetLastSession(tag);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Success",
                execSession?.SucceededCount ?? 0, execSession?.FailedCount ?? 0, execSession?.TotalActions ?? 0));
        }
        catch (OperationCanceledException)
        {
            groupNode.CancelWithDescendants();
            groupNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] ActionGroup cancelled: {ag.Tag}", LogSeverity.Warning);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Cancelled", 0, 0, 0));
        }
        catch (Exception ex)
        {
            groupNode.SetFailed(ex.Message);
            groupNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] ActionGroup failed: {ag.Tag} - {ex.Message}", LogSeverity.Error);
            ScrollLogToLastError();
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Failed", 0, 0, 0));
        }
        finally
        {
            EndProgressScope(tag);
            _lockRegistry.TryRelease(tag, pipelineToken);
            _lockManager.ReleaseSession(session.SessionId);
            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"Group completed: {ag.Tag}",
            });
            CompleteSession(session);
        }
    }

    /// <summary>
    /// The template a run targets: a Library Template node, or a Ref node (run inside the pipeline that owns it).
    /// </summary>
    private bool TryResolveTemplateRun(TreeNodeViewModel? node, out TemplateConfig tpl, out string? ownerPipeline)
    {
        tpl = null!;
        ownerPipeline = null;
        if (node?.NodeKind == NodeKinds.Template && node.ModelObject is TemplateConfig library)
        {
            tpl = library;
            return true;
        }
        if (node?.NodeKind != NodeKinds.Ref || string.IsNullOrWhiteSpace(node.TemplateID)) return false;
        if (_config.Templates.FirstOrDefault(t =>
                string.Equals(t.ID, node.TemplateID, StringComparison.OrdinalIgnoreCase)) is not { } called) return false;
        ownerPipeline = FindWatchItemTag(node);
        // A Ref inside a Library template still needs a pipeline that Refs that template.
        if (ownerPipeline is null && !IsRunnableNode(node)) return false;
        tpl = called;
        return true;
    }

    private bool CanExecuteTemplate
    {
        get
        {
            var node = ActiveExecNode;
            if (!TryResolveTemplateRun(node, out var tpl, out var pipelineTag)) return false;
            if (pipelineTag is not null)
                return !_lockStateService.HasActiveLock(pipelineTag)
                    && _capabilityChecker.Can(Permission.Pipeline_Trigger, pipelineTag);

            // A template has no settings of its own, so it is runnable only through a pipeline that
            // Refs it. With none, every action would fail on unresolved tokens.
            var candidates = TemplateUsage.PipelinesReferencing(_config, OwningTemplateId(node) ?? tpl.ID);
            return candidates.Any(p => !_lockStateService.HasActiveLock(p));
        }
    }

    /// <summary>Execute a Template (Library) or a Ref (Test Plans), using its pipeline's parameters.</summary>
    [RelayCommand(CanExecute = nameof(CanExecuteTemplate), AllowConcurrentExecutions = true)]
    private async Task ExecuteTemplate()
    {
        if (ActiveExecNode is not { } templateNode
            || !TryResolveTemplateRun(templateNode, out var tpl, out var ownerPipeline)) return;

        var borrowed = ownerPipeline ?? "";
        if (ownerPipeline is null && !TryPickTemplatePipeline(templateNode, out borrowed)) return;

        var tag = borrowed;
        if (IsWatchItemRunning(tag))
        {
            AddLog($"Cannot run {DescribeRunTarget(tag, tpl.ID)} - a run is already in progress.",
                LogSeverity.Warning);
            return;
        }

        try
        {
            await _pipelineGuard.AuthorizeAsync(
                GetCurrentUserContext(), Permission.Pipeline_Trigger, borrowed);
        }
        catch (PipelineAuthorizationDeniedException ex)
        {
            AddLog($"Run denied for template '{tpl.ID}' on {DescribeRunTarget(borrowed, tpl.ID)}: {ex.Message}",
                LogSeverity.Warning);
            ShowAuthorizationDeniedDialog(ex.Message);
            return;
        }

        WriteBackAll();

        if (!PassesPreflight(templateNode, tag, PreflightScope.Template, tpl.ID)) return;

        // Keyed on the borrowed pipeline, so a template run and that pipeline's own run cannot overlap.
        var pipelineToken = AcquirePipelineLock(tag, tpl.ID);
        if (pipelineToken is null) return;

        using var pipelineLockRenewal = new TestControllerGrpc.Locking.LockRenewalTimer(
            _lockRegistry, tag, pipelineToken, _lockRegistry.RenewalInterval);

        var session = CreateSession(tag);

        var ctx = new PipelineExecutionContext
        {
            WatchItemPath = _config.WatchItems.FirstOrDefault(w =>
                string.Equals(w.Tag, borrowed, StringComparison.OrdinalIgnoreCase))?.Path ?? "",
            WatchItemTag = borrowed,
            TriggerFileName = $"[ManualTrigger:Template:{tpl.ID}]",
            Parameters = ParametersForRun(templateNode, ownerPipeline is null ? borrowed : null),
            SessionId = session.SessionId,
        };
        StampOwner(ctx);

        var requiredAgents = AgentResolver.ExtractAgentNames(tpl, ctx.Parameters, _config.Templates);
        if (IsBlockedByMaintenance(tag, requiredAgents, pipelineToken, session)) return;
        if (requiredAgents.Count > 0)
        {
            var wpfUser = $"WPF/{Environment.UserName}@{Environment.MachineName}";
            var (locked, conflicts) = _lockManager.TryLockAgents(
                requiredAgents, session.SessionId, tag, wpfUser, "WPF");
            if (!locked)
            {
                var conflictMsg = string.Join("\n",
                    conflicts.Select(c => $"  {c.AgentName} \u2190 locked by {c.UserId} ({c.WatchItemTag})"));
                AddLog($"Cannot start template '{tpl.ID}' \u2014 agents are busy:\n{conflictMsg}", LogSeverity.Warning);
                _lockRegistry.TryRelease(tag, pipelineToken);
                Application.Current?.Dispatcher.InvokeAsync(() => ActiveSessions.Remove(session));
                return;
            }
            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"Template execution: {tpl.ID}",
            });
        }

        if (ownerPipeline is null) BeginProgressScope(tag, templateNode);
        templateNode.SetStatusRecursive("Running");
        templateNode.PropagateStatusUp();
        AddLog($"[{session.SessionId}] Triggered Template: {tpl.ID}", sessionId: session.SessionId, watchItemTag: tag);

        _events.Publish(new ExecutionStartedEvent(session.SessionId, tag, $"Template:{tpl.ID}", "WPF"));

        try
        {
            await _executor.ExecuteTemplateTrackedAsync(tag, tpl, ctx, session.Cts.Token);
            templateNode.CompleteRun();
            templateNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Template completed: {tpl.ID}", LogSeverity.Success);
            var execSession = _sessionManager.GetSession(session.SessionId)
                ?? _sessionManager.GetLastSession(tag);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Success",
                execSession?.SucceededCount ?? 0, execSession?.FailedCount ?? 0, execSession?.TotalActions ?? 0));
        }
        catch (OperationCanceledException)
        {
            templateNode.CancelWithDescendants();
            templateNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Template cancelled: {tpl.ID}", LogSeverity.Warning);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Cancelled", 0, 0, 0));
        }
        catch (Exception ex)
        {
            templateNode.SetFailed(ex.Message);
            templateNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Template failed: {tpl.ID} \u2014 {ex.Message}", LogSeverity.Error);
            ScrollLogToLastError();
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Failed", 0, 0, 0));
        }
        finally
        {
            EndProgressScope(tag);
            _lockRegistry.TryRelease(tag, pipelineToken);
            _lockManager.ReleaseSession(session.SessionId);
            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"Template completed: {tpl.ID}",
            });
            CompleteSession(session);
        }
    }

    private bool CanExecuteSingleAction
    {
        get
        {
            var node = ActiveExecNode;
            if (node?.NodeKind != NodeKinds.Action) return false;
            if (node.ModelObject is not ActionConfig action) return false;
            if (!IsRunnableNode(node)) return false;
            if (_lockStateService.HasActiveLock(ScopedRunTag(node, action.Command))) return false;
            var pipelineTag = FindWatchItemTag(node);
            return pipelineTag is null || _capabilityChecker.Can(Permission.Pipeline_Trigger, pipelineTag);
        }
    }

    /// <summary>Execute a single Action node (from the WatchList or the Templates tree).</summary>
    [RelayCommand(CanExecute = nameof(CanExecuteSingleAction), AllowConcurrentExecutions = true)]
    private async Task ExecuteSingleAction()
    {
        var node = ActiveExecNode;
        if (node?.ModelObject is not ActionConfig action) return;

        // A Templates-library node has no parameters of its own; ask which pipeline to borrow from.
        string? borrowed = null;
        if (OwningTemplateId(node) is not null)
        {
            if (!TryPickTemplatePipeline(node, out var picked)) return;
            borrowed = picked;
        }

        var tag = borrowed ?? ScopedRunTag(node, action.Command);
        var borrowedTemplate = borrowed is null ? null : OwningTemplateId(node);
        if (IsWatchItemRunning(tag))
        {
            AddLog($"Cannot run {DescribeRunTarget(tag, borrowedTemplate)} - a run is already in progress.",
                LogSeverity.Warning);
            return;
        }

        var pipelineTag = FindWatchItemTag(node) ?? borrowed;
        if (pipelineTag is not null)
        {
            try
            {
                await _pipelineGuard.AuthorizeAsync(
                    GetCurrentUserContext(), Permission.Pipeline_Trigger, pipelineTag);
            }
            catch (PipelineAuthorizationDeniedException ex)
            {
                AddLog($"Run denied for action '{action.ResolvedTag}' on {DescribeRunTarget(pipelineTag, borrowedTemplate)}: {ex.Message}",
                    LogSeverity.Warning);
                ShowAuthorizationDeniedDialog(ex.Message);
                return;
            }
        }

        WriteBackAll();

        if (!PassesPreflight(node, tag, PreflightScope.Node, borrowedTemplate)) return;

        var pipelineToken = AcquirePipelineLock(tag, borrowedTemplate);
        if (pipelineToken is null) return;

        using var pipelineLockRenewal = new TestControllerGrpc.Locking.LockRenewalTimer(
            _lockRegistry, tag, pipelineToken, _lockRegistry.RenewalInterval);

        var session = CreateSession(tag);
        var wiConfig = FindAncestorModel<WatchItemConfig>(node);
        var ctx = new PipelineExecutionContext
        {
            WatchItemPath = wiConfig?.Path ?? "",
            WatchItemTag = pipelineTag ?? "",
            TriggerFileName = $"[ManualTrigger:Action:{action.Command}]",
            Parameters = ParametersForRun(node, borrowed),
            SessionId = session.SessionId,
        };
        StampOwner(ctx);

        // Acquire agent lock so Registry/Monitor reflect live status
        var requiredAgents = AgentResolver.ExtractAgentNames(action, ctx.Parameters);
        if (IsBlockedByMaintenance(tag, requiredAgents, pipelineToken, session)) return;
        if (requiredAgents.Count > 0)
        {
            var wpfUser = $"WPF/{Environment.UserName}@{Environment.MachineName}";
            var (locked, conflicts) = _lockManager.TryLockAgents(
                requiredAgents, session.SessionId, tag, wpfUser, "WPF");
            if (!locked)
            {
                var conflictMsg = string.Join("\n",
                    conflicts.Select(c => $"  {c.AgentName} \u2190 locked by {c.UserId} ({c.WatchItemTag})"));
                AddLog($"Cannot start action '{action.ResolvedTag}' \u2014 agent is busy:\n{conflictMsg}", LogSeverity.Warning);
                _lockRegistry.TryRelease(tag, pipelineToken);
                Application.Current?.Dispatcher.InvokeAsync(() => ActiveSessions.Remove(session));
                return;
            }
            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"Action execution: {action.ResolvedTag}",
            });
        }

        var actionNode = node;
        if (borrowed is not null) BeginProgressScope(tag, actionNode);
        actionNode.ExecutionStatus = "Running";
        actionNode.PropagateStatusUp();
        AddLog($"[{session.SessionId}] Triggered Action: {action.Type} - {action.Command}", sessionId: session.SessionId, watchItemTag: tag);

        _events.Publish(new ExecutionStartedEvent(session.SessionId, tag, $"Action:{action.ResolvedTag}", "WPF"));

        try
        {
            var succeeded = await _executor.ExecuteSingleActionTrackedAsync(tag, action, ctx, session.Cts.Token);
            if (actionNode.ExecutionStatus is "Running" or "Idle")
                actionNode.ExecutionStatus = succeeded ? "Success" : "Failed";
            actionNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Action completed: {action.Command}", LogSeverity.Success);
            var execSession = _sessionManager.GetSession(session.SessionId)
                ?? _sessionManager.GetLastSession(tag);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Success",
                execSession?.SucceededCount ?? 0, execSession?.FailedCount ?? 0, execSession?.TotalActions ?? 0));
        }
        catch (OperationCanceledException)
        {
            actionNode.CancelWithDescendants();
            actionNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Action cancelled: {action.Command}", LogSeverity.Warning);
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Cancelled", 0, 0, 0));
        }
        catch (Exception ex)
        {
            actionNode.SetFailed(ex.Message);
            actionNode.PropagateStatusUp();
            AddLog($"[{session.SessionId}] Action failed: {action.Command} - {ex.Message}", LogSeverity.Error);
            ScrollLogToLastError();
            _events.Publish(new ExecutionCompletedEvent(session.SessionId, tag, "Failed", 0, 0, 0));
        }
        finally
        {
            EndProgressScope(tag);
            _lockRegistry.TryRelease(tag, pipelineToken);
            _lockManager.ReleaseSession(session.SessionId);
            _events.Publish(new AgentLocksChangedEvent
            {
                Locks = _lockManager.GetAllLocks()
                    .Select(l => new AgentLockInfo
                    {
                        AgentName = l.AgentName, SessionId = l.SessionId,
                        WatchItemTag = l.WatchItemTag, UserId = l.UserId,
                        Source = l.Source, LockedAtUtc = l.LockedAtUtc,
                    }).ToList(),
                Reason = $"Action completed: {action.ResolvedTag}",
            });
            CompleteSession(session);
        }
    }

    private bool CanRetryFailed
    {
        get
        {
            var tag = SelectedNode?.NodeKind switch
            {
                NodeKinds.WatchItem => SelectedNode?.Tag,
                NodeKinds.Event => SelectedNode?.Parent?.Tag,
                _ => null
            };
            if (string.IsNullOrEmpty(tag)) return false;
            if (_lockStateService.HasActiveLock(tag)) return false;
            return _capabilityChecker.Can(Permission.Pipeline_Retry, tag);
        }
    }

    /// <summary>
    /// Re-executes only the actions that failed in the last execution session
    /// for the selected WatchItem, using the same resolved parameters.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRetryFailed))]
    private async Task RetryFailed()
    {
        var watchItemTag = SelectedNode?.NodeKind switch
        {
            NodeKinds.WatchItem => SelectedNode?.Tag,
            NodeKinds.Event => SelectedNode?.Parent?.Tag,
            _ => null
        };

        if (string.IsNullOrEmpty(watchItemTag))
        {
            AddLog("Select a WatchItem or Event to retry failed actions.");
            return;
        }

        if (IsWatchItemRunning(watchItemTag))
        {
            AddLog($"WatchItem '{watchItemTag}' is already running");
            return;
        }

        var lastSession = _sessionManager.GetLastSession(watchItemTag);
        if (lastSession is null)
        {
            AddLog($"No previous execution found for '{watchItemTag}'.");
            return;
        }

        if (lastSession.FailedCount == 0)
        {
            AddLog($"No failed actions to retry in '{watchItemTag}'.");
            return;
        }

        // Phase 4: Authorization guard
        try
        {
            await _pipelineGuard.AuthorizeAsync(GetCurrentUserContext(), Permission.Pipeline_Retry, watchItemTag);
        }
        catch (PipelineAuthorizationDeniedException ex)
        {
            AddLog($"Retry denied for '{watchItemTag}': {ex.Message}", LogSeverity.Warning);
            ShowAuthorizationDeniedDialog(ex.Message);
            return;
        }

        var session = CreateSession(watchItemTag);
        AddLog($"[{session.SessionId}] {LogIcons.Info} Retrying {lastSession.FailedCount} failed action(s) for '{watchItemTag}'...",
            sessionId: session.SessionId, watchItemTag: watchItemTag);

        try
        {
            await _executor.RetryFailedAsync(lastSession, session.Cts.Token);

            var retrySession = _sessionManager.GetLastSession(watchItemTag);
            if (retrySession?.FailedCount == 0)
                AddLog($"[{session.SessionId}] {LogIcons.Success} Retry complete: all actions succeeded.", LogSeverity.Success,
                    sessionId: session.SessionId, watchItemTag: watchItemTag);
            else
                AddLog($"[{session.SessionId}] {LogIcons.Warning} Retry complete: {retrySession?.FailedCount} action(s) still failing.", LogSeverity.Warning,
                    sessionId: session.SessionId, watchItemTag: watchItemTag);
        }
        catch (OperationCanceledException)
        {
            AddLog($"[{session.SessionId}] Retry cancelled by user.", LogSeverity.Warning, sessionId: session.SessionId, watchItemTag: watchItemTag);
        }
        catch (Exception ex)
        {
            AddLog($"[{session.SessionId}] {LogIcons.Error} Retry failed: {ex.Message}", LogSeverity.Error, sessionId: session.SessionId, watchItemTag: watchItemTag);
        }
        finally
        {
            CompleteSession(session);
        }
    }

    /// <summary>Walks up the tree to find the nearest ancestor with the given model type.</summary>
    private static T? FindAncestorModel<T>(TreeNodeViewModel node) where T : class
    {
        var current = node.Parent;
        while (current is not null)
        {
            if (current.ModelObject is T model) return model;
            current = current.Parent;
        }
        return null;
    }

    /// <summary>
    /// Parameters for a scoped run. A WatchList node uses its own pipeline's Initialize values; a
    /// Templates-library node borrows them from the pipeline the user picked, which is the only way
    /// its tokens can resolve at all.
    /// </summary>
    private Dictionary<string, string> ParametersForRun(TreeNodeViewModel node, string? borrowedPipelineTag)
    {
        if (borrowedPipelineTag is null) return CollectInitializeParameters(node);

        var wi = _config.WatchItems.FirstOrDefault(w =>
            string.Equals(w.Tag, borrowedPipelineTag, StringComparison.OrdinalIgnoreCase));
        if (wi is null) return CollectInitializeParameters(node);

        var ctx = new PipelineExecutionContext { WatchItemTag = wi.Tag };
        ParameterResolver.LoadForWatchItem(ctx, wi);
        AddLog($"Borrowing parameters from pipeline '{wi.Tag}' ({ctx.Parameters.Count} tokens)");
        return ctx.Parameters;
    }

    /// <summary>
    /// Walks up to the WatchItem or Template root, then collects parameters from all Initialize
    /// nodes in that subtree. This ensures tokens are resolved even when executing mid-tree.
    /// </summary>
    private Dictionary<string, string> CollectInitializeParameters(TreeNodeViewModel node)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Walk up to the WatchItem or Template root, then gather Initialize params from there down.
        var current = node;
        TreeNodeViewModel? root = null;
        while (current != null)
        {
            if (current.NodeKind is NodeKinds.WatchItem or NodeKinds.Template)
            {
                root = current;
                break;
            }
            current = current.Parent;
        }

        if (root == null) return parameters;

        // The tag selects the pipelines[tag] layer of a layered JSON config; without it a pinned
        // build silently never matches and the pin looks like dead config.
        var tempCtx = new PipelineExecutionContext
        {
            WatchItemTag = (root.ModelObject as WatchItemConfig)?.Tag ?? "",
        };
        GatherInitializeParams(root, tempCtx);

        if (tempCtx.Parameters.Count > 0)
        {
            AddLog($"Pre-loaded {tempCtx.Parameters.Count} parameters from Initialize nodes", LogSeverity.Info);
        }

        return tempCtx.Parameters;
    }

    /// <summary>
    /// Recursively walks the tree to find Initialize nodes and loads their
    /// parameter files into the execution context.
    /// </summary>
    private void GatherInitializeParams(TreeNodeViewModel node, PipelineExecutionContext ctx)
    {
        if (node.NodeKind == NodeKinds.Initialize
            && node.ModelObject is InitializeConfig init
            && !string.IsNullOrEmpty(init.ParameterFile))
        {
            var path = ParameterResolver.Resolve(init.ParameterFile, ctx);
            try
            {
                // Layered loader for .json, CSV parser only for .txt. Pointing the CSV parser at a
                // JSON config makes whole lines into key names, so every [Token] comes back unresolved.
                if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ParameterResolver.TryLoadJsonConfig(ctx, path, init.Profile, ctx.WatchItemTag))
                        AddLog($"Failed to pre-load parameters from {path}: file missing or not valid JSON", LogSeverity.Warning);
                }
                else
                {
                    ParameterResolver.LoadParameterFile(ctx, path);
                }
            }
            catch (Exception ex)
            {
                AddLog($"Failed to pre-load parameters from {path}: {ex.Message}", LogSeverity.Warning);
            }
        }

        foreach (var child in node.Children)
        {
            GatherInitializeParams(child, ctx);
        }
    }

    /// <summary>Changes the ExecutionType of the selected Event or ActionGroup node.</summary>
    public void ChangeExecutionType(TreeNodeViewModel node, ExecutionMode newMode)
    {
        if (!EnsureCanEdit(node)) return;
        using var edit = BeginEdit($"Execution type {newMode}");
        node.ExecutionTypeText = newMode.ToString();
        node.ApplyToModel();
        node.RefreshDisplayText();
        AddLog($"Changed ExecutionType of '{node.DisplayText}' to {newMode}");
    }

    // ── Phase 2b: Authorization denied dialog ───────────────────────

    /// <summary>
    /// Shows the AuthorizationDeniedDialog on the UI thread.
    /// Triggers a background /api/auth/me refresh to update assignments.
    /// </summary>
    private void ShowAuthorizationDeniedDialog(string message)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            var dialog = new Views.Dialogs.AuthorizationDeniedDialog(message, _authClient)
            {
                Owner = Application.Current.MainWindow
            };
            dialog.ShowDialog();
        });
    }

    // ── Phase 3b: Lock conflict helpers ──────────────────────────────

    /// <summary>
    /// Extracts PipelineLockDto from gRPC trailing metadata (key: lock-conflict-bin).
    /// </summary>
    private static PipelineLockDto? ExtractLockDtoFromTrailers(RpcException rpcEx)
    {
        var entry = rpcEx.Trailers?.Get("lock-conflict-bin");
        if (entry is null) return null;
        try
        {
            var json = System.Text.Encoding.UTF8.GetString(entry.ValueBytes);
            return System.Text.Json.JsonSerializer.Deserialize<PipelineLockDto>(json,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts PipelineLockDto from an HTTP 409 response body (REST path).
    /// </summary>
    private static async Task<PipelineLockDto?> ExtractLockDtoFromHttpExceptionAsync(Exception ex)
    {
        // The REST proxy returns JSON { "error": "pipeline-locked", "lock": { ... } }
        // In practice the DTO is attached via the execution pipeline response;
        // this method handles the edge case where a raw HttpResponseMessage is available.
        _ = ex; // placeholder — actual extraction depends on how the HTTP error propagates
        await Task.CompletedTask;
        return null;
    }

    /// <summary>
    /// Shows the Lock Conflict dialog populated from the DTO.
    /// If the user chooses force-release, opens the reason dialog.
    /// Badge updates come from the PipelineLockStolen broadcast — no optimistic update.
    /// </summary>
    private void ShowLockConflictDialog(PipelineLockDto dto)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            var conflictDialog = new LockConflictDialog
            {
                Owner = Application.Current.MainWindow
            };
            conflictDialog.Initialize(dto);
            conflictDialog.ShowDialog();

            if (conflictDialog.ForceReleaseChosen)
            {
                var reasonDialog = new ForceReleaseReasonDialog
                {
                    Owner = Application.Current.MainWindow
                };
                reasonDialog.Initialize(dto.PipelineId, dto.OwnerDisplayName);
                reasonDialog.ShowDialog();
                // On success, badge updates via PipelineLockStolen broadcast — no local update needed
            }
        });
    }
}
