using System.Collections.Concurrent;
using System.Text.Json;

namespace TestControllerGrpc.Core.Maintenance;

/// <summary>
/// In-memory, idempotent store of per-node Windows Update posture (spec §16/§19). Level fields (reboot-required,
/// pending count, items) are always overwritten from the incoming status — the agent sends the complete state, never
/// a delta. Duplicate or stale events (same node+kind, not newer) are ignored so reconnect snapshots don't re-alarm.
/// </summary>
public sealed class NodeUpdateStatusStore : INodeUpdateStatusStore
{
    internal const int HistoryLimit = 50;

    private readonly ConcurrentDictionary<string, NodeUpdateStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Node, MaintenanceEventKind Kind), DateTimeOffset> _lastSeen = new();
    private readonly string? _persistPath;
    private readonly Action<string>? _warn;
    private readonly object _saveGate = new();

    /// <param name="persistPath">When set, the last report per agent survives a controller restart.</param>
    public NodeUpdateStatusStore(string? persistPath = null, Action<string>? warn = null)
    {
        _persistPath = persistPath;
        _warn = warn;
        Load();
    }

    public event EventHandler<NodeUpdateStatusChanged>? Changed;
    public event EventHandler<string>? Reported;

    public NodeUpdateStatus? Get(string nodeId) => _statuses.TryGetValue(nodeId, out var s) ? s : null;

    public IReadOnlyCollection<NodeUpdateStatus> GetAll() => _statuses.Values.ToList();

    public void Apply(NodeMaintenanceEventDto evt)
    {
        var dedupKey = (evt.NodeId.ToLowerInvariant(), evt.Kind);
        if (_lastSeen.TryGetValue(dedupKey, out var seenAt) && evt.DetectedUtc <= seenAt)
            return;  // duplicate or older than what we already have for this node+kind
        _lastSeen[dedupKey] = evt.DetectedUtc;

        var existing = Get(evt.NodeId);
        var previous = existing?.State ?? WindowsUpdateState.Unknown;

        var suppressed = existing?.SuppressedUntilUtc is { } until && until > evt.DetectedUtc;
        var newState = suppressed ? WindowsUpdateState.Suppressed : DeriveState(evt.Status, evt.Kind);

        var updated = new NodeUpdateStatus
        {
            NodeId = evt.NodeId,
            State = newState,
            LastSource = evt.Source,
            LastEventUtc = evt.DetectedUtc,
            LastReportUtc = DateTimeOffset.UtcNow,
            ProbeUtc = evt.Status.Details?.CheckedUtc is { } checkedUtc && checkedUtc != default ? checkedUtc : evt.DetectedUtc,
            LastInstallUtc = evt.Status.LastInstallUtc ?? existing?.LastInstallUtc,
            PendingCount = evt.Status.PendingCount,
            Items = evt.Status.Items,
            ScanStatus = evt.Status.ScanStatus,
            LastScanUtc = evt.Status.LastScanUtc ?? existing?.LastScanUtc,
            WindowsLastSearchUtc = evt.Status.WindowsLastSearchUtc ?? existing?.WindowsLastSearchUtc,
            ScanError = evt.Status.ScanError,
            Details = evt.Status.Details,
            SuppressedUntilUtc = existing?.SuppressedUntilUtc,
            SnoozedUntilUtc = existing?.SnoozedUntilUtc,
            Acknowledged = existing?.Acknowledged ?? false,
        };
        _statuses[evt.NodeId] = updated with { History = WithChange(existing?.History ?? [], updated) };
        Save();

        if (previous != newState)
            Changed?.Invoke(this, new NodeUpdateStatusChanged(evt.NodeId, previous, newState));
        Reported?.Invoke(this, evt.NodeId);
    }

    public void Suppress(string nodeId, DateTimeOffset until)
    {
        // A node reverted before it ever reported still needs the window open, so seed an entry when absent.
        var existing = Get(nodeId) ?? new NodeUpdateStatus
        {
            NodeId = nodeId,
            State = WindowsUpdateState.Unknown,
            LastSource = MaintenanceEventSource.Unspecified,
            LastReportUtc = DateTimeOffset.UtcNow,
        };

        var previous = existing.State;
        _statuses[nodeId] = existing with { SuppressedUntilUtc = until, State = WindowsUpdateState.Suppressed };
        Save();
        if (previous != WindowsUpdateState.Suppressed)
            Changed?.Invoke(this, new NodeUpdateStatusChanged(nodeId, previous, WindowsUpdateState.Suppressed));
    }

    /// <summary>Appends only when the plain state or reason moved; 280 identical hourly reports are not history.</summary>
    private static IReadOnlyList<UpdateStateChange> WithChange(IReadOnlyList<UpdateStateChange> history, NodeUpdateStatus status)
    {
        var verdict = AgentUpdateState.Derive(status, online: true);
        if (history.Count > 0 && history[^1].Kind == verdict.Kind && history[^1].Reason == verdict.Reason)
            return history;
        return history.Append(new UpdateStateChange(AgentUpdateState.ReportTime(status), verdict.Kind, verdict.Reason))
            .TakeLast(HistoryLimit).ToList();
    }

    private void Load()
    {
        if (string.IsNullOrEmpty(_persistPath) || !File.Exists(_persistPath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<List<NodeUpdateStatus>>(File.ReadAllText(_persistPath), WindowsUpdateEventMapper.JsonOptions) ?? [];
            foreach (var status in saved.Where(s => !string.IsNullOrWhiteSpace(s.NodeId)))
                _statuses[status.NodeId] = status;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _warn?.Invoke($"Could not read {_persistPath}; starting with no saved update reports: {ex.Message}");
        }
    }

    private void Save()
    {
        if (string.IsNullOrEmpty(_persistPath)) return;
        lock (_saveGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_persistPath)!);
                var temp = _persistPath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(_statuses.Values.OrderBy(s => s.NodeId).ToList(), WindowsUpdateEventMapper.JsonOptions));
                File.Move(temp, _persistPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _warn?.Invoke($"Could not save update reports to {_persistPath}: {ex.Message}");
            }
        }
    }

    // Installing is transient (comes from the event); otherwise the registry level is the source of truth.
    private static WindowsUpdateState DeriveState(WindowsUpdateStatusDto status, MaintenanceEventKind kind)
    {
        if (kind == MaintenanceEventKind.UpdateInstalling)
            return WindowsUpdateState.UpdateInstalling;
        if (status.RebootRequired)
            return WindowsUpdateState.RebootRequired;
        if (status.PendingCount is > 0)
            return WindowsUpdateState.UpdatePending;

        // UpToDate is a claim about the machine, so only make it when the scan succeeded. A failed, stale or
        // absent scan reports Unknown - it must not look clean, and the policy maps it to None so it does not
        // block dispatch either.
        return status.ScanStatus == UpdateScanStatus.Ok
            ? WindowsUpdateState.UpToDate
            : WindowsUpdateState.Unknown;
    }
}
