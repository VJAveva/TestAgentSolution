using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.Maintenance;
using TestControllerGrpc.Services;
using TestControllerGrpc.Views.Dialogs;

namespace TestControllerGrpc.ViewModels.AgentWorkspace;

/// <summary>
/// Windows Update awareness for the Agents panel (spec R15–R20, R23): the severity banner stack, the notification
/// feed, the Maintenance-tab rollup and per-node rows. Reads <see cref="INodeUpdateStatusStore"/> and
/// <see cref="IFleetNotificationService"/>; both are optional so a host without the update stack degrades to empty.
/// </summary>
public partial class FleetUpdatesVM : ObservableObject, IDisposable
{
    private readonly INodeUpdateStatusStore? _store;
    private readonly IFleetNotificationService? _notifications;
    private readonly IFleetMaintenanceService? _maintenance;
    private readonly INodeUpdateInstaller? _installer;
    private readonly CapabilityChecker? _capabilities;
    private readonly MaintenanceOptions _maintenanceOptions;
    private readonly Func<string, string?> _pipelineOf;

    /// <summary>
    /// Keyed by agent, and deliberately NOT on the row: RebuildRows throws every row away on each status
    /// report, which would wipe an in-flight "Installing" the moment any node reported anything.
    /// </summary>
    private readonly Dictionary<string, NodeUpdateActionVM> _updateActions = new(StringComparer.OrdinalIgnoreCase);
    private readonly IAgentGrpcDispatcher _dispatcher;
    private readonly UpdatePolicyStore? _policy;
    private readonly Dispatcher _uiDispatcher;
    private bool _disposed;

    // Posture events arrive per node. At 50 agents on a 5-minute registry poll that is ~600 rebuilds/hour,
    // and each one re-scans every agent, so bursts are coalesced the same way FleetVM does. Notifications are
    // deliberately NOT debounced: that path is O(notifications), so delaying it would add latency for no gain.
    private readonly DispatcherTimer _rowsDebounce;

    /// <summary>Backstop: re-renders relative "Last report" ages and staleness even when no report arrives.</summary>
    private readonly DispatcherTimer? _ageTimer;
    internal static readonly TimeSpan AgeRefreshInterval = TimeSpan.FromSeconds(60);

    /// <summary>One banner per severity, never per node (R15).</summary>
    public ObservableCollection<UpdateBannerVM> Banners { get; } = new();

    // Kind -> the agent-set signature that was dismissed for it.
    private readonly Dictionary<UpdateBannerKind, string> _dismissedBanners = new();

    public ObservableCollection<FleetNotificationVM> Notifications { get; } = new();

    /// <summary>One row per registered agent, including nodes with nothing to report (R19).</summary>
    public ObservableCollection<NodeUpdateRowVM> Rows { get; } = new();

    /// <summary>What the Maintenance grid binds to: <see cref="Rows"/> narrowed by <see cref="RowFilter"/>.</summary>
    public ObservableCollection<NodeUpdateRowVM> FilteredRows { get; } = new();

    public IReadOnlyList<UpdateFilterOption> RowFilters { get; } = UpdateFilterOption.All;

    [ObservableProperty] private UpdateRowFilter _rowFilter = UpdateRowFilter.All;

    partial void OnRowFilterChanged(UpdateRowFilter value) => ApplyRowFilter();

    /// <summary>One tile per state; they add up to the agent count. Clicking a tile filters the table.</summary>
    public ObservableCollection<UpdateTileVM> Tiles { get; } = new();

    [ObservableProperty] private AgentUpdateKind? _kindFilter;

    partial void OnKindFilterChanged(AgentUpdateKind? value)
    {
        RebuildTiles();
        ApplyRowFilter();
    }

    [RelayCommand]
    private void SelectTile(AgentUpdateKind kind) => KindFilter = KindFilter == kind ? null : kind;

    /// <summary>Asks the operator to confirm; replaced in tests.</summary>
    internal Func<string, bool> Confirm { get; set; } = message =>
        ThemedMessageBox.Show(message, "Reboot agents", System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning) == System.Windows.MessageBoxResult.Yes;

    public string FilterSummary => FilteredRows.Count == Rows.Count
        ? $"{Rows.Count} agent(s)"
        : $"{FilteredRows.Count} of {Rows.Count} agent(s)";

    [ObservableProperty] private int _reportingCount;
    [ObservableProperty] private int _rebootRequiredCount;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private int _failedCount;

    /// <summary>Nodes whose posture is not proven. Without this tile a fleet of broken scans reads "0 updates pending".</summary>
    [ObservableProperty] private int _scanUnknownCount;

    [ObservableProperty] private int _unreadCount;

    public bool HasBanners => Banners.Count > 0;
    public bool HasNotifications => Notifications.Count > 0;
    public bool HasUnread => UnreadCount > 0;
    public bool CanRebootAllReady => _maintenance is not null && Rows.Any(r => r.CanReboot);

    partial void OnUnreadCountChanged(int value) => OnPropertyChanged(nameof(HasUnread));
    partial void OnRebootRequiredCountChanged(int value) => OnPropertyChanged(nameof(CanRebootAllReady));
    /// <summary>Raised when a banner's Review action is used, so the shell can switch to the Maintenance tab.</summary>
    public event Action? ReviewRequested;

    /// <summary>Raised after <see cref="Rows"/> is rebuilt, so the fleet cards can re-apply their shield badges.</summary>
    public event Action? RowsChanged;

    public FleetUpdatesVM(
        IAgentGrpcDispatcher dispatcher,
        Dispatcher uiDispatcher,
        INodeUpdateStatusStore? store = null,
        IFleetNotificationService? notifications = null,
        IFleetMaintenanceService? maintenance = null,
        UpdatePolicyStore? policy = null,
        INodeUpdateInstaller? installer = null,
        CapabilityChecker? capabilities = null,
        MaintenanceOptions? maintenanceOptions = null,
        bool startAgeTimer = true,
        Func<string, string?>? pipelineOf = null)
    {
        _pipelineOf = pipelineOf ?? (_ => null);
        _dispatcher = dispatcher;
        _uiDispatcher = uiDispatcher;
        _store = store;
        _notifications = notifications;
        _maintenance = maintenance;
        _policy = policy;
        _installer = installer;
        _capabilities = capabilities;
        _maintenanceOptions = maintenanceOptions ?? new MaintenanceOptions();

        if (_store is not null)
        {
            _store.Changed += OnStatusChanged;
            _store.Reported += OnReported;
        }
        if (_notifications is not null) _notifications.NotificationsChanged += OnNotificationsChanged;
        if (_maintenance is not null) _maintenance.OperationCompleted += OnMaintenanceCompleted;

        _rowsDebounce = new DispatcherTimer(DispatcherPriority.Background, uiDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _rowsDebounce.Tick += (_, _) =>
        {
            _rowsDebounce.Stop();
            if (_disposed) return;
            RebuildRows();
            RebuildBanners();
        };

        if (startAgeTimer)
        {
            _ageTimer = new DispatcherTimer(AgeRefreshInterval, DispatcherPriority.Background, (_, _) =>
            {
                if (!_disposed) RebuildRows();
            }, uiDispatcher);
            _ageTimer.Start();
        }

        Refresh();
    }

    // A report that keeps the same state raises no Changed, yet "Last report" and staleness still moved.
    private void OnReported(object? sender, string nodeId) => ScheduleRebuild();

    /// <summary>Coalesces a burst into one rebuild. Restarting the timer means only the last event does work.</summary>
    private void OnStatusChanged(object? sender, NodeUpdateStatusChanged e) => ScheduleRebuild();

    private void ScheduleRebuild() =>
        _uiDispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            _rowsDebounce.Stop();
            _rowsDebounce.Start();
        });

    private void OnNotificationsChanged(object? sender, EventArgs e) => _uiDispatcher.InvokeAsync(RefreshNotifications);

    [RelayCommand]
    private void Refresh()
    {
        RebuildRows();
        RebuildBanners();
        RefreshNotifications();
    }

    private void RebuildRows()
    {
        Rows.Clear();
        if (_store is null) return;

        var statuses = _store.GetAll().ToDictionary(s => s.NodeId, StringComparer.OrdinalIgnoreCase);
        var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var built = new List<NodeUpdateRowVM>();

        foreach (var node in _dispatcher.RegisteredAgents)
        {
            statuses.TryGetValue(node, out var status);
            registered.Add(node);
            var online = _dispatcher.GetAgentHealth(node)?.IsHealthy ?? true;
            built.Add(new NodeUpdateRowVM(node, status, online, ActionFor(node), _pipelineOf(node)));
        }

        // A node that reported but is no longer registered still matters to the operator. Membership is a set
        // lookup, not a scan of Rows per orphan.
        foreach (var orphan in statuses.Values.Where(s => !registered.Contains(s.NodeId)))
            built.Add(new NodeUpdateRowVM(orphan.NodeId, orphan, online: false, ActionFor(orphan.NodeId)));

        // Actionable first: at 50 rows the operator should not have to hunt for the node needing a reboot.
        foreach (var row in built
            .OrderBy(Severity)
            .ThenBy(r => r.AgentName, StringComparer.OrdinalIgnoreCase))
        {
            Rows.Add(row);
        }

        ReportingCount = Rows.Count(r => r.HasReported);
        RebootRequiredCount = Rows.Count(r => r.State == WindowsUpdateState.RebootRequired);
        PendingCount = Rows.Count(r => r.State == WindowsUpdateState.UpdatePending);
        FailedCount = _notifications?.Notifications.Count(n => n.Kind == MaintenanceEventKind.UpdateFailed) ?? 0;
        ScanUnknownCount = Rows.Count(r => r.ScanStatus is UpdateScanStatus.Failed or UpdateScanStatus.Unknown);

        RebuildTiles();
        OnPropertyChanged(nameof(CanRebootAllReady));
        ApplyRowFilter();
        RowsChanged?.Invoke();
    }

    private static readonly AgentUpdateKind[] TileOrder =
    [
        AgentUpdateKind.UpToDate, AgentUpdateKind.UpdatesPending, AgentUpdateKind.RebootRequired,
        AgentUpdateKind.ScanFailed, AgentUpdateKind.NotReported, AgentUpdateKind.Offline,
    ];

    private void RebuildTiles()
    {
        Tiles.Clear();
        foreach (var kind in TileOrder)
            Tiles.Add(new UpdateTileVM(kind, UpdateDisplay.KindText(kind), Rows.Count(r => r.UpdateKind == kind), KindFilter == kind));
    }

    private void ApplyRowFilter()
    {
        FilteredRows.Clear();
        foreach (var row in Rows.Where(Matches))
            FilteredRows.Add(row);
        OnPropertyChanged(nameof(FilterSummary));
    }

    private bool Matches(NodeUpdateRowVM row) => (KindFilter is null || row.UpdateKind == KindFilter) && RowFilter switch
    {
        UpdateRowFilter.NeedsAttention => row.HasBadge || row.IsStale,
        UpdateRowFilter.RebootRequired => row.State == WindowsUpdateState.RebootRequired,
        UpdateRowFilter.UpdatesPending => row.State == WindowsUpdateState.UpdatePending,
        UpdateRowFilter.Stale => row.IsStale,
        _ => true,
    };

    // Reboot-required is the only state with an action attached, so it leads; never-reported nodes rank above
    // healthy ones because silence is a problem, not an all-clear.
    private static int Severity(NodeUpdateRowVM row) => row.State switch
    {
        WindowsUpdateState.RebootRequired => 0,
        WindowsUpdateState.UpdateInstalling => 1,
        WindowsUpdateState.UpdatePending => 2,
        WindowsUpdateState.Unknown => 3,
        WindowsUpdateState.Suppressed => 4,
        _ => 5,
    };

    private void RebuildBanners()
    {
        Banners.Clear();

        var rebooting = Rows.Where(r => r.State == WindowsUpdateState.RebootRequired).Select(r => r.AgentName).ToList();
        AddBanner(UpdateBannerKind.RebootRequired, rebooting, isWarning: true,
            title: rebooting.Count == 1 ? "1 agent needs a reboot" : $"{rebooting.Count} agents need a reboot",
            detail: $"{NameList(rebooting)} \u2014 no new work will be sent to them once their current run finishes.");

        var pending = Rows.Where(r => r.State == WindowsUpdateState.UpdatePending).Select(r => r.AgentName).ToList();
        AddBanner(UpdateBannerKind.UpdatesPending, pending, isWarning: false,
            title: pending.Count == 1 ? "1 agent has pending updates" : $"{pending.Count} agents have pending updates",
            detail: $"{NameList(pending)} \u2014 they still accept work.");

        OnPropertyChanged(nameof(HasBanners));
    }

    // Dismissal is remembered against the affected-agent SET, not just the banner kind: clearing
    // "4 agents need a reboot" must not also hide a later "5 agents need a reboot" - that is new information.
    private void AddBanner(UpdateBannerKind kind, IReadOnlyList<string> nodes, bool isWarning, string title, string detail)
    {
        if (nodes.Count == 0)
        {
            _dismissedBanners.Remove(kind);   // condition cleared; if it recurs it is news again
            return;
        }

        var signature = string.Join(",", nodes.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        if (_dismissedBanners.TryGetValue(kind, out var dismissed) && dismissed == signature)
            return;

        Banners.Add(new UpdateBannerVM(isWarning, title, detail, kind, signature));
    }

    /// <summary>Clears one banner until the set of affected agents changes.</summary>
    [RelayCommand]
    private void DismissBanner(UpdateBannerVM? banner)
    {
        if (banner is null)
            return;

        _dismissedBanners[banner.Kind] = banner.Signature;
        Banners.Remove(banner);
        OnPropertyChanged(nameof(HasBanners));
    }

    // A banner names the affected agents, but at fleet scale the full list is an unreadable wall; the count is
    // already in the title, so the detail only needs enough names to recognise the group.
    private const int MaxNamesInBanner = 6;

    private static string NameList(IReadOnlyList<string> names) =>
        names.Count <= MaxNamesInBanner
            ? string.Join(", ", names)
            : $"{string.Join(", ", names.Take(MaxNamesInBanner))} and {names.Count - MaxNamesInBanner} more";

    private void RefreshNotifications()
    {
        Notifications.Clear();
        if (_notifications is null)
        {
            UnreadCount = 0;
            OnPropertyChanged(nameof(HasNotifications));
            return;
        }

        foreach (var n in _notifications.Notifications)
            Notifications.Add(new FleetNotificationVM(n));

        UnreadCount = Notifications.Count(n => !n.IsMuted);
        FailedCount = _notifications.Notifications.Count(n => n.Kind == MaintenanceEventKind.UpdateFailed);
        OnPropertyChanged(nameof(HasNotifications));
    }

    [RelayCommand]
    private void Review() => ReviewRequested?.Invoke();

    [RelayCommand]
    private void MarkAllRead() => _notifications?.MarkAllRead();

    [RelayCommand]
    private void Acknowledge(Guid id) => _notifications?.Acknowledge(id);

    [RelayCommand]
    private void Snooze(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || Rows.FirstOrDefault(r => Same(r, nodeId)) is not { CanSnooze: true }) return;
        _notifications?.Snooze(nodeId, TimeSpan.FromHours(4));
    }

    [RelayCommand]
    private async Task RebootNodeAsync(string? nodeId)
    {
        if (_maintenance is null || string.IsNullOrWhiteSpace(nodeId)) return;
        if (Rows.FirstOrDefault(r => Same(r, nodeId)) is not { CanReboot: true } || IsHeld(nodeId)) return;
        await StartRebootAsync(nodeId);
    }

    // Rows refresh on reports and once a minute; a pipeline may have taken the agent since.
    private bool IsHeld(string nodeId) => !string.IsNullOrEmpty(_pipelineOf(nodeId));

    private static bool Same(NodeUpdateRowVM row, string nodeId) =>
        string.Equals(row.AgentName, nodeId, StringComparison.OrdinalIgnoreCase);

    internal NodeUpdateActionVM ActionFor(string agentName)
    {
        if (_updateActions.TryGetValue(agentName, out var existing)) return existing;
        var created = new NodeUpdateActionVM { InstallAllowed = _maintenanceOptions.AllowUpdateInstall };
        _updateActions[agentName] = created;
        return created;
    }

    /// <summary>
    /// One button, two verbs: check when idle, install once updates are known. Per node and manual by
    /// design - nothing here acts on the fleet, and no snapshot is touched.
    /// </summary>
    [RelayCommand]
    private async Task UpdateActionAsync(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;

        var action = ActionFor(nodeId);
        if (!action.CanAct) return;

        if (_installer is null)
        {
            action.Detail = "No update installer is configured on this controller.";
            action.State = NodeUpdateActionState.Unsupported;
            return;
        }

        // Installing patches a live machine, so it is Administrator-only. Checking updates stays open.
        if (action.State == NodeUpdateActionState.Available)
        {
            // With install disabled the button only re-checks; the install verb is never offered.
            if (!_maintenanceOptions.AllowUpdateInstall)
            {
                await CheckUpdatesAsync(nodeId, action).ConfigureAwait(true);
                return;
            }

            if (_capabilities is not null && !_capabilities.Can(Permission.Fleet_InstallUpdates))
            {
                action.Detail = "Installing updates requires the Administrator role.";
                return;
            }
        }

        if (action.State == NodeUpdateActionState.Available)
            await InstallUpdatesAsync(nodeId, action).ConfigureAwait(true);
        else
            await CheckUpdatesAsync(nodeId, action).ConfigureAwait(true);
    }

    /// <summary>An online WSUS search has taken 287 s (JVGR2); past this the button reports why instead of spinning.</summary>
    internal TimeSpan CheckTimeout { get; set; } = TimeSpan.FromMinutes(6);

    private async Task CheckUpdatesAsync(string nodeId, NodeUpdateActionVM action)
    {
        action.Detail = "";
        action.State = NodeUpdateActionState.Checking;
        using var cts = new CancellationTokenSource(CheckTimeout);
        try
        {
            var result = await _installer!.SearchAsync(nodeId, cts.Token).WaitAsync(CheckTimeout).ConfigureAwait(true);
            if (!result.Ok)
            {
                action.Detail = result.Error ?? "Update search failed.";
                action.State = NodeUpdateActionState.Error;
                return;
            }

            action.AvailableCount = result.AvailableCount;
            var titles = string.Join(Environment.NewLine, result.Titles.Take(10));
            action.Detail = result.AvailableCount == 0 ? "No updates available."
                : action.InstallAllowed ? titles
                : FleetMaintenanceService.UpdateInstallDisabledMessage + Environment.NewLine + titles;
            action.State = result.AvailableCount > 0 ? NodeUpdateActionState.Available : NodeUpdateActionState.Done;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            action.Detail = $"WSUS search still running after {CheckTimeout.TotalMinutes:0} min - try again later, or check the node's update server.";
            action.State = NodeUpdateActionState.Error;
        }
        catch (Exception ex)
        {
            action.Detail = ex.Message;
            action.State = NodeUpdateActionState.Error;
        }
    }

    private async Task InstallUpdatesAsync(string nodeId, NodeUpdateActionVM action)
    {
        // Installs run as a maintenance OPERATION, never as a direct installer call: the operation is what sets
        // MaintenanceState.Updating (so DispatchGate stops sending work), takes the one-per-node slot, honours the
        // concurrency cap, and leaves a row crash recovery can find.
        if (_maintenance is null)
        {
            action.Detail = "No maintenance service is configured on this controller.";
            action.State = NodeUpdateActionState.Unsupported;
            return;
        }

        action.State = NodeUpdateActionState.Installing;
        try
        {
            await _maintenance.StartInstallUpdatesAsync(
                new InstallUpdatesRequest
                {
                    NodeId = nodeId,
                    TriggerSource = MaintenanceTriggerSource.FleetPanel,
                    TriggeredBy = Environment.UserName,
                    Reason = "Install Windows updates from the Fleet panel",
                },
                CancellationToken.None).ConfigureAwait(true);

            action.Detail = "Update operation queued; the node is out of rotation until it finishes.";
        }
        catch (MaintenanceInProgressException)
        {
            action.Detail = "This node already has a maintenance operation in flight.";
            action.State = NodeUpdateActionState.Error;
        }
        catch (Exception ex)
        {
            action.Detail = ex.Message;
            action.State = NodeUpdateActionState.Error;
        }
    }

    /// <summary>Settles the per-node action chip once the operation the UI started actually finishes.</summary>
    private void OnMaintenanceCompleted(object? sender, MaintenanceOperation op)
    {
        if (op.Kind != MaintenanceKind.InstallUpdates) return;

        _uiDispatcher.InvokeAsync(() =>
        {
            var action = ActionFor(op.NodeId);
            if (op.State == MaintenanceOperationState.Succeeded)
            {
                action.AvailableCount = 0;
                action.RebootRequired = false;
                action.Detail = "Updates installed and the node was verified.";
                action.State = NodeUpdateActionState.Done;
            }
            else
            {
                action.Detail = $"Update {op.State} at {op.FailurePhase ?? op.Phase}. The node is quarantined.";
                action.State = NodeUpdateActionState.Error;
            }
        });
    }

    /// <summary>Reboots only agents that need a restart, are online and hold no pipeline lock, after a confirm listing them.</summary>
    [RelayCommand]
    private async Task RebootAllReadyAsync()
    {
        if (_maintenance is null) return;

        var ready = Rows.Where(r => r.CanReboot && !IsHeld(r.AgentName)).Select(r => r.AgentName).ToList();
        if (ready.Count == 0) return;
        if (!Confirm($"Reboot {ready.Count} agent(s) that need a restart and are idle?\n\n{string.Join(Environment.NewLine, ready)}"))
            return;

        foreach (var node in ready)
            await StartRebootAsync(node);
    }

    // Concurrency is capped inside FleetMaintenanceService; anything over the cap queues rather than failing.
    private async Task StartRebootAsync(string nodeId)
    {
        try
        {
            await _maintenance!.StartRebootAsync(
                new RebootRequest
                {
                    NodeId = nodeId,
                    TriggerSource = MaintenanceTriggerSource.FleetPanel,
                    Reason = "Windows Update requires a reboot",
                },
                CancellationToken.None);
        }
        catch (MaintenanceInProgressException)
        {
            // Node already has an operation in flight — nothing to do.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _rowsDebounce.Stop();
        _ageTimer?.Stop();
        if (_store is not null)
        {
            _store.Changed -= OnStatusChanged;
            _store.Reported -= OnReported;
        }
        if (_notifications is not null) _notifications.NotificationsChanged -= OnNotificationsChanged;
        if (_maintenance is not null) _maintenance.OperationCompleted -= OnMaintenanceCompleted;
    }
}

/// <summary>Which condition a banner reports, used to scope dismissal.</summary>
public enum UpdateBannerKind
{
    RebootRequired,
    UpdatesPending,
}

/// <summary>One summary tile: a state, its agent count, and whether it is the active filter.</summary>
public sealed record UpdateTileVM(AgentUpdateKind Kind, string Label, int Count, bool IsSelected)
{
    public string AutomationName => $"{Label}: {Count} agent(s){(IsSelected ? ", filter on" : "")}";
}

/// <summary>One severity banner in the fleet banner stack (R15).</summary>
public sealed record UpdateBannerVM(
    bool IsWarning,
    string Title,
    string Detail,
    UpdateBannerKind Kind = UpdateBannerKind.RebootRequired,
    string Signature = "");

/// <summary>Status filter for the Maintenance-tab updates grid.</summary>
public enum UpdateRowFilter { All, NeedsAttention, RebootRequired, UpdatesPending, Stale }

/// <summary>Filter choice plus its label, so the combo needs no enum-to-text converter.</summary>
public sealed record UpdateFilterOption(UpdateRowFilter Value, string Label)
{
    public static IReadOnlyList<UpdateFilterOption> All { get; } =
    [
        new(UpdateRowFilter.All, "All agents"),
        new(UpdateRowFilter.NeedsAttention, "Needs attention"),
        new(UpdateRowFilter.RebootRequired, "Reboot required"),
        new(UpdateRowFilter.UpdatesPending, "Updates pending"),
        new(UpdateRowFilter.Stale, "Not reporting"),
    ];
}

/// <summary>One entry in the notification flyout (R16).</summary>
public sealed class FleetNotificationVM
{
    public FleetNotificationVM(FleetNotification n)
    {
        Id = n.Id;
        NodeId = n.NodeId;
        Title = n.Title;
        Description = n.Description;
        Acknowledged = n.Acknowledged;
        IsMuted = n.IsMutedAt(DateTimeOffset.UtcNow);
        Kind = n.Kind;
        SourceText = UpdateDisplay.SourceText(n.Source);
        RelativeTime = UpdateDisplay.Relative(n.DetectedUtc);
    }

    public Guid Id { get; }
    public string NodeId { get; }
    public string Title { get; }
    public string Description { get; }
    public bool Acknowledged { get; }

    /// <summary>Acknowledged, or inside an unexpired snooze. Snapshotted at construction, so the badge
    /// picks up a lapsed snooze on the next notification refresh rather than the instant it expires.</summary>
    public bool IsMuted { get; }

    public MaintenanceEventKind Kind { get; }
    public string SourceText { get; }
    public string RelativeTime { get; }
}

public enum NodeUpdateActionState { Idle, Checking, Available, Installing, Done, Error, Unsupported }

/// <summary>
/// The per-node "check / install updates" button. Patches the LIVE node only - a later revert to snapshot
/// discards the updates, which is the whole difference between this and a golden-image refresh.
/// </summary>
public sealed partial class NodeUpdateActionVM : ObservableObject
{
    [ObservableProperty] private NodeUpdateActionState _state = NodeUpdateActionState.Idle;
    [ObservableProperty] private int _availableCount;
    [ObservableProperty] private bool _rebootRequired;
    [ObservableProperty] private string _detail = "";

    /// <summary>False by default: without an explicit allow the button reports updates and never offers to install them.</summary>
    public bool InstallAllowed { get; init; }

    public string Label => State switch
    {
        NodeUpdateActionState.Checking => "Checking\u2026",
        NodeUpdateActionState.Available when !InstallAllowed => $"{AvailableCount} pending \u2014 recheck",
        NodeUpdateActionState.Available => AvailableCount == 1 ? "Install 1 update" : $"Install {AvailableCount} updates",
        NodeUpdateActionState.Installing => "Installing\u2026",
        NodeUpdateActionState.Done => "Up to date",
        NodeUpdateActionState.Error => "Failed \u2014 retry",
        NodeUpdateActionState.Unsupported => "Not supported",
        _ => "Check now",
    };

    /// <summary>Unsupported is terminal: the node cannot install, so offering a retry would be a lie.</summary>
    public bool CanAct => State is NodeUpdateActionState.Idle or NodeUpdateActionState.Available
        or NodeUpdateActionState.Done or NodeUpdateActionState.Error;

    public bool IsBusy => State is NodeUpdateActionState.Checking or NodeUpdateActionState.Installing;

    partial void OnStateChanged(NodeUpdateActionState value)
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(CanAct));
        OnPropertyChanged(nameof(IsBusy));
    }

    partial void OnAvailableCountChanged(int value) => OnPropertyChanged(nameof(Label));
}

/// <summary>One row of the Maintenance-tab updates grid, and the backing data for a card's shield badge (R17/R19/R23).</summary>
public sealed class NodeUpdateRowVM
{
    public NodeUpdateRowVM(string agentName, NodeUpdateStatus? status, bool online = true, NodeUpdateActionVM? action = null,
        string? pipeline = null)
    {
        AgentName = agentName;
        Pipeline = string.IsNullOrEmpty(pipeline) ? null : pipeline;
        Action = action ?? new NodeUpdateActionVM();
        HasReported = status is not null;
        IsOnline = online;
        var verdict = AgentUpdateState.Derive(status, online);
        UpdateKind = verdict.Kind;
        UpdateReason = verdict.Reason;
        Details = status?.Details;
        History = status?.History ?? [];
        State = status?.State ?? WindowsUpdateState.Unknown;
        ScanStatus = status?.ScanStatus ?? UpdateScanStatus.Unknown;
        PendingCount = status?.PendingCount;
        ScanError = status?.ScanError;
        Items = status?.Items ?? [];
        IsDraining = status?.State == WindowsUpdateState.RebootRequired;

        PendingText = AgentUpdateState.PendingText(status);
        KindText = UpdateDisplay.KindText(UpdateKind);
        RebootBlockedReason = AgentUpdateState.RebootBlockedReason(UpdateKind, online, Pipeline);
        var machine = Details?.Machine;
        LastBoot = machine?.LastBootUtc is { } boot ? boot.LocalDateTime.ToString("MMM d HH:mm") : "\u2014";
        RebootReasonLines = Details?.RebootReasons.Select(r => $"{r.Label}  ({r.Source})").ToList() ?? [];
        PendingItems = Items.Where(i => !string.Equals(i.Result, "Installed", StringComparison.OrdinalIgnoreCase)).ToList();
        LastInstallText = Details?.LastInstalledUtc is { } lastUtc
            ? $"{lastUtc.LocalDateTime:yyyy-MM-dd HH:mm} {Details.LastInstalledKb} {Details.LastInstalledTitle}".TrimEnd()
            : "unknown";
        UpdateSourceText = string.IsNullOrWhiteSpace(Details?.UpdateSource) ? "unknown" : Details!.UpdateSource!;
        ProbeTimeText = status is null ? "never" : AgentUpdateState.ReportTime(status).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
        MachineText = machine is null ? "No machine facts (older agent)"
            : $"{machine.OsCaption} {machine.OsBuild} \u00b7 agent {machine.AgentVersion} \u00b7 "
              + (machine.Interactive ? $"interactive session {machine.SessionId}" : "service session 0")
              + (string.IsNullOrEmpty(machine.AgentAccount) ? "" : $" as {machine.AgentAccount}")
              + (machine.FreeDiskCBytes is { } free ? $" \u00b7 C: {free / 1_073_741_824.0:0.0} GB free" : "");
        CheckErrors = Details?.CheckErrors ?? [];

        WindowsLastSearch = status?.WindowsLastSearchUtc is { } ws
            ? UpdateDisplay.Relative(ws)
            : "unknown";

        StateText = ScanStatus switch
        {
            UpdateScanStatus.Failed => "Scan failed",
            UpdateScanStatus.Stale => "Scan stale",
            _ => UpdateDisplay.StateText(State, HasReported),
        };
        DetectedBy = status is null ? "—" : UpdateDisplay.SourceText(status.LastSource);
        LastInstall = status?.LastInstallUtc is { } li ? li.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "—";
        LastReport = status is null ? "never" : UpdateDisplay.Relative(AgentUpdateState.ReportTime(status));

        // "No alert" and "agent has not reported for a day" must not look the same.
        IsStale = AgentUpdateState.IsStale(status, DateTimeOffset.UtcNow);

        DispatchText = State switch
        {
            WindowsUpdateState.RebootRequired => "Draining",
            WindowsUpdateState.UpdateInstalling => "Blocked",
            WindowsUpdateState.Suppressed => "Suppressed",
            _ => "Eligible",
        };

        Provenance = status is null
            ? "No report received from this agent yet."
            : $"Detected by {DetectedBy} at {status.LastEventUtc?.LocalDateTime:yyyy-MM-dd HH:mm} · last agent report {LastReport}";
    }

    public string AgentName { get; }

    /// <summary>The pipeline holding this agent's lock, or null when idle.</summary>
    public string? Pipeline { get; }
    public string PipelineText => Pipeline ?? "\u2014";
    public string KindText { get; }
    public string LastBoot { get; }

    /// <summary>Null when Reboot may be offered; shown as the disabled button's tooltip otherwise.</summary>
    public string? RebootBlockedReason { get; }
    public bool CanReboot => RebootBlockedReason is null;
    public string RebootToolTip => RebootBlockedReason ?? "Restart this agent now";
    public bool CanSnooze => UpdateKind == AgentUpdateKind.RebootRequired;

    public IReadOnlyList<string> RebootReasonLines { get; }
    public IReadOnlyList<UpdateItemDto> PendingItems { get; }
    public string LastInstallText { get; }
    public string UpdateSourceText { get; }
    public string ProbeTimeText { get; }
    public string MachineText { get; }
    public IReadOnlyList<string> CheckErrors { get; }

    /// <summary>Shared with the parent VM, so it outlives this row.</summary>
    public NodeUpdateActionVM Action { get; }

    public bool HasReported { get; }
    public bool IsOnline { get; }

    /// <summary>The one state the panel shows, with a plain one-line reason.</summary>
    public AgentUpdateKind UpdateKind { get; }
    public string UpdateReason { get; }
    public UpdateCheckDetails? Details { get; }
    public IReadOnlyList<UpdateStateChange> History { get; }
    public WindowsUpdateState State { get; }
    public string StateText { get; }
    public int? PendingCount { get; }

    /// <summary>The count, or an em dash when the scan cannot be believed.</summary>
    public string PendingText { get; }
    public UpdateScanStatus ScanStatus { get; }
    public string? ScanError { get; }
    public string WindowsLastSearch { get; }
    public IReadOnlyList<UpdateItemDto> Items { get; }
    public string DetectedBy { get; }
    public string LastInstall { get; }
    public string LastReport { get; }
    public bool IsStale { get; }
    public bool IsDraining { get; }
    public string DispatchText { get; }
    public string Provenance { get; }

    // A broken or stale scan is its own state. Folding it into "Unknown" hides the difference between
    // "nobody asked" and "we asked and it failed".
    public bool HasBadge => State is WindowsUpdateState.UpdatePending or WindowsUpdateState.RebootRequired
                            || ScanStatus is UpdateScanStatus.Failed or UpdateScanStatus.Stale;
    public bool IsRebootRequired => State == WindowsUpdateState.RebootRequired;
    public string BadgeText => State switch
    {
        WindowsUpdateState.RebootRequired => "Reboot required",
        WindowsUpdateState.UpdatePending => $"{PendingCount} pending",
        _ => ScanStatus switch
        {
            UpdateScanStatus.Failed => "Scan failed",
            UpdateScanStatus.Stale => $"Scan stale · {WindowsLastSearch}",
            _ => "",
        },
    };
}
internal static class UpdateDisplay
{
    public static string KindText(AgentUpdateKind kind) => kind switch
    {
        AgentUpdateKind.UpToDate => "Up to date",
        AgentUpdateKind.UpdatesPending => "Updates pending",
        AgentUpdateKind.RebootRequired => "Reboot required",
        AgentUpdateKind.ScanFailed => "Scan failed",
        AgentUpdateKind.NotReported => "Not reported",
        _ => "Offline",
    };

    public static string StateText(WindowsUpdateState state, bool hasReported) => state switch
    {
        WindowsUpdateState.UpToDate => "Up to date",
        WindowsUpdateState.UpdatePending => "Updates pending",
        WindowsUpdateState.UpdateInstalling => "Installing",
        WindowsUpdateState.RebootRequired => "Reboot required",
        WindowsUpdateState.Suppressed => "Suppressed",
        _ => hasReported ? "Unknown" : "Not reported",
    };

    public static string SourceText(MaintenanceEventSource source) => source switch
    {
        MaintenanceEventSource.EventLog => "Event log",
        MaintenanceEventSource.RegistryPoll => "Registry poll",
        MaintenanceEventSource.StartupSnapshot => "Startup snapshot",
        _ => "—",
    };

    public static string Relative(DateTimeOffset utc)
    {
        var delta = DateTimeOffset.UtcNow - utc;
        if (delta < TimeSpan.Zero) return "just now";
        if (delta.TotalSeconds < 60) return "just now";
        if (delta.TotalMinutes < 60) return $"{(int)delta.TotalMinutes} min ago";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours} h ago";
        return $"{(int)delta.TotalDays} d ago";
    }
}
