using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TestControllerGrpc.Core.Maintenance;

namespace TestControllerGrpc.ViewModels.AgentWorkspace;

/// <summary>
/// Backing view model for the Agents ▸ Maintenance tab (spec R7/R11/R14): the in-flight operations (live phase +
/// progress + provenance) and the completed-operation history read from <see cref="IMaintenanceOperationStore"/>.
/// </summary>
public partial class MaintenanceVM : ObservableObject, IDisposable
{
    private readonly IFleetMaintenanceService? _service;
    private readonly IMaintenanceOperationStore? _store;
    private readonly Dispatcher _uiDispatcher;
    private readonly DispatcherTimer _elapsedTimer;
    private bool _disposed;

    public ObservableCollection<MaintenanceOpVM> ActiveOperations { get; } = new();
    public ObservableCollection<MaintenanceOpVM> History { get; } = new();

    [ObservableProperty] private int _activeCount;
    [ObservableProperty] private bool _isLoadingHistory;
    [ObservableProperty] private bool _failuresFirst;

    private IReadOnlyList<MaintenanceOperation> _historyRows = [];

    partial void OnFailuresFirstChanged(bool value) => ShowHistory();

    /// <summary>Failed and cancelled operations first when asked; newest first within each group as stored.</summary>
    internal static IEnumerable<MaintenanceOperation> Order(IEnumerable<MaintenanceOperation> rows, bool failuresFirst) =>
        failuresFirst ? rows.OrderBy(r => r.State is MaintenanceOperationState.Failed or MaintenanceOperationState.Cancelled ? 0 : 1) : rows;

    private void ShowHistory()
    {
        History.Clear();
        foreach (var op in Order(_historyRows, FailuresFirst))
            History.Add(new MaintenanceOpVM(op, isActive: false));
    }

    public bool HasActive => ActiveCount > 0;
    partial void OnActiveCountChanged(int value) => OnPropertyChanged(nameof(HasActive));

    /// <summary>Windows Update rollup and per-node rows rendered in this tab (R19); null until attached.</summary>
    public FleetUpdatesVM? Updates { get; private set; }

    public bool HasUpdates => Updates is not null;

    public void AttachUpdates(FleetUpdatesVM updates)
    {
        Updates = updates;
        OnPropertyChanged(nameof(Updates));
        OnPropertyChanged(nameof(HasUpdates));
    }

    public MaintenanceVM(IFleetMaintenanceService? service, IMaintenanceOperationStore? store, Dispatcher uiDispatcher)
    {
        _service = service;
        _store = store;
        _uiDispatcher = uiDispatcher;

        // A revert sits in one phase for minutes with no progress event, so the clock must tick on its own.
        _elapsedTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => TickElapsed(), uiDispatcher);
        _elapsedTimer.Start();

        if (_service is not null)
        {
            _service.ProgressChanged += OnProgress;
            _service.OperationCompleted += OnCompleted;
            SyncActive();
        }

        _ = LoadHistoryAsync();
    }

    private void OnProgress(object? sender, MaintenanceProgress p)
    {
        _uiDispatcher.InvokeAsync(() =>
        {
            SyncActive();
            ActiveOperations.FirstOrDefault(o => o.OperationId == p.OperationId)?.ApplyProgress(p);
        });
    }

    private void OnCompleted(object? sender, MaintenanceOperation op)
    {
        _uiDispatcher.InvokeAsync(async () =>
        {
            SyncActive();
            await LoadHistoryAsync();
        });
    }

    private void SyncActive()
    {
        if (_service is null) return;
        var current = _service.ActiveOperations.ToList();

        for (int i = ActiveOperations.Count - 1; i >= 0; i--)
            if (!current.Any(o => o.Id == ActiveOperations[i].OperationId))
                ActiveOperations.RemoveAt(i);

        foreach (var op in current)
            if (ActiveOperations.All(o => o.OperationId != op.Id))
                ActiveOperations.Add(new MaintenanceOpVM(op, isActive: true));

        ActiveCount = ActiveOperations.Count;
    }

    private async Task LoadHistoryAsync()
    {
        if (_store is null) return;
        IsLoadingHistory = true;
        try
        {
            var rows = await _store.GetHistoryAsync(null, null, null, CancellationToken.None);
            await _uiDispatcher.InvokeAsync(() =>
            {
                _historyRows = rows.ToList();
                ShowHistory();
            });
        }
        catch
        {
            // History is best-effort; a read failure should not break the tab.
        }
        finally
        {
            IsLoadingHistory = false;
        }
    }

    [RelayCommand]
    private async Task RefreshHistory() => await LoadHistoryAsync();

    private void TickElapsed()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var op in ActiveOperations) op.Tick(now);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _elapsedTimer.Stop();
        if (_service is not null)
        {
            _service.ProgressChanged -= OnProgress;
            _service.OperationCompleted -= OnCompleted;
        }
    }
}

/// <summary>One row in the Maintenance tab — a single operation, active or historical.</summary>
public partial class MaintenanceOpVM : ObservableObject
{
    public MaintenanceOpVM(MaintenanceOperation op, bool isActive)
    {
        OperationId = op.Id;
        NodeId = op.NodeId;
        KindText = op.Kind.ToString();
        SnapshotName = string.IsNullOrEmpty(op.SnapshotName) ? "—" : op.SnapshotName!;
        ScriptPath = string.IsNullOrEmpty(op.ScriptPath) ? "—" : op.ScriptPath!;
        TriggerSourceText = op.TriggerSource.ToString();
        TriggeredBy = string.IsNullOrEmpty(op.TriggeredBy) ? "—" : op.TriggeredBy!;
        Reason = string.IsNullOrEmpty(op.Reason) ? "—" : op.Reason!;
        LinkedRun = op.LinkedRunId?.ToString() ?? "—";
        StartedText = op.StartedUtc.ToLocalTime().ToString("MMM d HH:mm");
        DurationText = op.CompletedUtc is { } done ? FormatSpan(done - op.StartedUtc) : "";
        ResultText = op.State.ToString();
        FailureReasonText = FailureReasonFor(op);
        LogPath = op.LogPath ?? "";
        IsActive = isActive;
        StartedUtc = op.StartedUtc;

        _stateText = op.State.ToString();
        _phaseText = op.Phase.ToString();
    }

    public Guid OperationId { get; }
    public string NodeId { get; }
    public string KindText { get; }
    public string SnapshotName { get; }
    public string ScriptPath { get; }
    public string TriggerSourceText { get; }
    public string TriggeredBy { get; }
    public string Reason { get; }
    public string LinkedRun { get; }
    public string StartedText { get; }
    public string DurationText { get; }
    public string ResultText { get; }

    /// <summary>Why it failed, in plain words; rows written before the reason was stored say so.</summary>
    public string FailureReasonText { get; }

    internal static string FailureReasonFor(MaintenanceOperation op) =>
        op.State is not (MaintenanceOperationState.Failed or MaintenanceOperationState.Cancelled) ? ""
        : !string.IsNullOrWhiteSpace(op.FailureReason) ? op.FailureReason!
        : op.FailurePhase is { } phase ? $"stopped at {phase} (reason not recorded)"
        : "reason not recorded";
    public string LogPath { get; }
    public bool IsActive { get; }
    public DateTimeOffset StartedUtc { get; }

    /// <summary>The provenance strip (triggered from, by, reason, snapshot, script, linked run) is opt-in per card.</summary>
    [ObservableProperty] private bool _isDetailsExpanded;

    [ObservableProperty] private string _stateText;
    [ObservableProperty] private string _phaseText;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private int _stepNumber;
    [ObservableProperty] private int _stepCount;
    [ObservableProperty] private string _elapsed = "";

    public int ProgressPercent => StepCount > 0 ? (int)(100.0 * StepNumber / StepCount) : 0;

    public void ApplyProgress(MaintenanceProgress p)
    {
        PhaseText = p.Phase.ToString();
        StepNumber = p.StepNumber;
        StepCount = p.StepCount;
        Message = p.Message;
        Elapsed = FormatSpan(p.Elapsed);
        OnPropertyChanged(nameof(ProgressPercent));
    }

    public void Tick(DateTimeOffset now)
    {
        var span = now - StartedUtc;
        Elapsed = FormatSpan(span < TimeSpan.Zero ? TimeSpan.Zero : span);
    }

    private static string FormatSpan(TimeSpan t)
        => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
}
