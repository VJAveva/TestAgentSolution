namespace TestControllerGrpc.Core.Maintenance;

/// <summary>
/// The wire contract the agent puts in <c>ExecutionEvent.detail</c> for an EVENT_WINDOWS_UPDATE event, and the
/// controller reads back via <see cref="WindowsUpdateEventMapper"/>. Shared by both sides so the shape cannot drift.
/// Carries the complete level state on every message, never a delta (spec §16).
/// </summary>
public sealed record WindowsUpdatePayload
{
    public MaintenanceEventKind Kind { get; init; }
    public MaintenanceEventSource Source { get; init; }
    public bool RebootRequired { get; init; }
    public int? PendingCount { get; init; }
    public IReadOnlyList<UpdateItemDto> Items { get; init; } = [];
    public DateTimeOffset? LastInstallUtc { get; init; }

    // Added after the first release: an older agent simply omits these and lands on Unknown/null, which is
    // the honest answer rather than a fabricated "clean".
    public UpdateScanStatus ScanStatus { get; init; } = UpdateScanStatus.Unknown;
    public DateTimeOffset? LastScanUtc { get; init; }
    public DateTimeOffset? WindowsLastSearchUtc { get; init; }
    public string? ScanError { get; init; }
    public UpdateCheckDetails? Details { get; init; }

    /// <summary>Left at default when the agent omits it; the controller then substitutes its receive time.</summary>
    public DateTimeOffset DetectedUtc { get; init; }

    /// <summary>Every status field goes on the wire; leaving one out made every agent read "scan not proven".</summary>
    public static WindowsUpdatePayload From(
        MaintenanceEventKind kind, MaintenanceEventSource source, WindowsUpdateStatusDto status,
        IReadOnlyList<UpdateItemDto> items, DateTimeOffset detectedUtc) => new()
    {
        Kind = kind,
        Source = source,
        RebootRequired = status.RebootRequired,
        PendingCount = status.PendingCount,
        Items = items,
        LastInstallUtc = status.LastInstallUtc,
        ScanStatus = status.ScanStatus,
        LastScanUtc = status.LastScanUtc,
        WindowsLastSearchUtc = status.WindowsLastSearchUtc,
        ScanError = status.ScanError,
        Details = status.Details,
        DetectedUtc = detectedUtc,
    };
}
