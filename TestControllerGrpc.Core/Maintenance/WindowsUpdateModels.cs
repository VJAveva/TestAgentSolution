namespace TestControllerGrpc.Core.Maintenance;

// Windows Update data shapes (Part 2, spec §16/§19). The agent always sends the complete level state, so the
// controller can reconstruct a node's posture from a single message even after a dropped connection.

/// <summary>One Windows Update, as reported by the agent.</summary>
public sealed record UpdateItemDto
{
    public required string KbId { get; init; }
    public string Title { get; init; } = "";
    /// <summary>Installed | Failed | Pending.</summary>
    public string Result { get; init; } = "";
    /// <summary>e.g. "0x80073712"; empty on success.</summary>
    public string ResultCode { get; init; } = "";

    /// <summary>Security | Critical | Other; empty from older agents.</summary>
    public string Classification { get; init; } = "";
    public long? SizeBytes { get; init; }
    public string RebootBehavior { get; init; } = "";
}

/// <summary>The full level state of a node's Windows Update posture (never a delta).</summary>
public sealed record WindowsUpdateStatusDto
{
    public bool RebootRequired { get; init; }

    // Null means "not known". A failed scan used to report 0, which read as a clean node.
    public int? PendingCount { get; init; }
    public IReadOnlyList<UpdateItemDto> Items { get; init; } = [];
    public DateTimeOffset? LastInstallUtc { get; init; }

    /// <summary>Whether the pending-update read can be believed. Defaults to Unknown so an agent that does
    /// not send it cannot be mistaken for a healthy scan.</summary>
    public UpdateScanStatus ScanStatus { get; init; } = UpdateScanStatus.Unknown;

    /// <summary>When the agent last read the local update cache successfully.</summary>
    public DateTimeOffset? LastScanUtc { get; init; }

    /// <summary>When Windows itself last refreshed updates; null when the COM API does not expose it.</summary>
    public DateTimeOffset? WindowsLastSearchUtc { get; init; }

    public string? ScanError { get; init; }

    public UpdateCheckDetails? Details { get; init; }
}

/// <summary>Controller-side twin of the agent's NodeMaintenanceEvent proto (the gRPC handler maps proto → this).</summary>
public sealed record NodeMaintenanceEventDto
{
    public required string NodeId { get; init; }
    public required MaintenanceEventKind Kind { get; init; }
    public required MaintenanceEventSource Source { get; init; }
    public required WindowsUpdateStatusDto Status { get; init; }
    public DateTimeOffset DetectedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string? AgentVersion { get; init; }
}

/// <summary>Live per-node update posture held by the controller (in memory; rebuilt from startup snapshots).</summary>
public sealed record NodeUpdateStatus
{
    public required string NodeId { get; init; }
    public required WindowsUpdateState State { get; init; }
    public required MaintenanceEventSource LastSource { get; init; }
    public DateTimeOffset? LastEventUtc { get; init; }

    /// <summary>Wall-clock of the last report from this node — drives staleness display.</summary>
    public DateTimeOffset LastReportUtc { get; init; }

    /// <summary>When the agent ran the check that produced the last report; null from older agents.</summary>
    public DateTimeOffset? ProbeUtc { get; init; }

    /// <summary>Every change of the derived state, oldest first, capped.</summary>
    public IReadOnlyList<UpdateStateChange> History { get; init; } = [];

    public DateTimeOffset? LastInstallUtc { get; init; }

    /// <summary>Null when the scan did not succeed — never coerce this to zero for display.</summary>
    public int? PendingCount { get; init; }
    public IReadOnlyList<UpdateItemDto> Items { get; init; } = [];

    /// <summary>Unknown unless the agent proved otherwise — see <see cref="WindowsUpdateStatusDto.ScanStatus"/>.</summary>
    public UpdateScanStatus ScanStatus { get; init; } = UpdateScanStatus.Unknown;
    public DateTimeOffset? LastScanUtc { get; init; }
    public DateTimeOffset? WindowsLastSearchUtc { get; init; }
    public string? ScanError { get; init; }
    public UpdateCheckDetails? Details { get; init; }
    public DateTimeOffset? SuppressedUntilUtc { get; init; }
    public DateTimeOffset? SnoozedUntilUtc { get; init; }
    public bool Acknowledged { get; init; }
}

/// <summary>Raised when a node's <see cref="WindowsUpdateState"/> transitions.</summary>
public sealed record NodeUpdateStatusChanged(string NodeId, WindowsUpdateState Previous, WindowsUpdateState Current);

public sealed record UpdateStateChange(DateTimeOffset AtUtc, AgentUpdateKind Kind, string Reason);

/// <summary>Configurable mapping from update posture to scheduling decision, plus timing knobs (spec §14/§24).</summary>
public sealed record UpdatePolicy
{
    public MaintenanceState PendingEffect { get; init; } = MaintenanceState.None;
    public MaintenanceState InstallingEffect { get; init; } = MaintenanceState.Updating;
    public MaintenanceState RebootRequiredEffect { get; init; } = MaintenanceState.Draining;

    /// <summary>Unattended reboot on RebootRequired — off by default (a warm box's config must not vanish silently).</summary>
    public bool AutoReboot { get; init; }

    /// <summary>Optional daily window during which <see cref="AutoReboot"/> may fire. Null means any time.</summary>
    public TimeOnly? AutoRebootWindowStart { get; init; }

    public TimeOnly? AutoRebootWindowEnd { get; init; }

    public TimeSpan RegistryPollInterval { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan SuppressionWindow { get; init; } = TimeSpan.FromMinutes(60);
    public TimeSpan CoalescingWindow { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxConcurrentReboots { get; init; } = 1;

    /// <summary>Golden-image refreshes running at once. Each one holds a PowerCLI session for the whole
    /// revert-patch-snapshot cycle, so this is a hypervisor budget, not just a fleet-availability one.</summary>
    public int MaxConcurrentRefreshes { get; init; } = 1;

    /// <summary>Update installs running at once. One by design: a patch run takes a node out of rotation, and
    /// patching a whole pool simultaneously is how a fleet goes dark.</summary>
    public int MaxConcurrentUpdates { get; init; } = 1;

    /// <summary>True when <paramref name="at"/> falls inside the configured window (or no window is set).
    /// A window whose end is before its start wraps past midnight.</summary>
    public bool IsWithinAutoRebootWindow(DateTimeOffset at)
    {
        if (AutoRebootWindowStart is not { } start || AutoRebootWindowEnd is not { } end)
            return true;

        var now = TimeOnly.FromDateTime(at.LocalDateTime);
        return start <= end
            ? now >= start && now <= end
            : now >= start || now <= end;
    }
}

/// <summary>An operator-facing notification about a node's update posture.</summary>
public sealed record FleetNotification
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string NodeId { get; init; }
    public required MaintenanceEventKind Kind { get; init; }
    public required string Title { get; init; }
    public string Description { get; init; } = "";
    public MaintenanceEventSource Source { get; init; }
    public DateTimeOffset DetectedUtc { get; init; } = DateTimeOffset.UtcNow;
    public bool Acknowledged { get; init; }

    /// <summary>Set by a timed snooze. Unlike <see cref="Acknowledged"/> this lapses, so the entry re-surfaces.</summary>
    public DateTimeOffset? SnoozedUntilUtc { get; init; }

    /// <summary>True when the entry should not count as unread: acknowledged outright, or still inside a snooze.</summary>
    public bool IsMutedAt(DateTimeOffset now)
        => Acknowledged || (SnoozedUntilUtc is { } until && now < until);

    /// <summary>True when raised inside the post-revert suppression window (shown but not alarmed).</summary>
    public bool IsSuppressed { get; init; }
}
