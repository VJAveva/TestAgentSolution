namespace TestControllerGrpc.Core.Maintenance;

/// <summary>The one state an agent shows in the updates panel; the summary tiles add up to the agent count.</summary>
public enum AgentUpdateKind
{
    Offline,
    NotReported,
    ScanFailed,
    RebootRequired,
    UpdatesPending,
    UpToDate,
}

public sealed record AgentUpdateVerdict(AgentUpdateKind Kind, string Reason);

public static class AgentUpdateState
{
    /// <summary>Agents report hourly at least, so a day without a report is worth flagging.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    /// <summary>The agent's own check time when it sent one, else when the controller received the report.</summary>
    public static DateTimeOffset ReportTime(NodeUpdateStatus s) => s.ProbeUtc ?? s.LastReportUtc;

    public static bool IsStale(NodeUpdateStatus? s, DateTimeOffset now) => s is null || now - ReportTime(s) > StaleAfter;

    /// <summary>
    /// Offline, then Not reported, then Reboot required (registry signals stay valid when the search fails),
    /// then Scan failed, Updates pending, Up to date. The reason is one plain line.
    /// </summary>
    public static AgentUpdateVerdict Derive(NodeUpdateStatus? status, bool online)
    {
        if (!online)
            return new(AgentUpdateKind.Offline, status is null
                ? "Agent offline; it has not reported since the controller started"
                : "Agent offline; showing its last report");

        if (status is null)
            return new(AgentUpdateKind.NotReported, "No report since the controller started; the agent reports within 20 s of starting and every hour");

        var details = status.Details;
        if (details is null && status.ScanStatus == UpdateScanStatus.Unknown && status.PendingCount is null && !IsRebootRequired(status))
            return new(AgentUpdateKind.NotReported, "Agent sent no scan result; it may be an older build");

        if (IsRebootRequired(status))
        {
            var labels = details?.RebootReasons.Select(r => r.Label).ToList() ?? [];
            var text = labels.Count > 0 ? string.Join("; ", labels) : "Windows reports a pending restart";
            if (status.ScanStatus == UpdateScanStatus.Failed) text += " (update search also failed)";
            return new(AgentUpdateKind.RebootRequired, "Restart needed: " + text);
        }

        if (status.ScanStatus == UpdateScanStatus.Failed)
            return new(AgentUpdateKind.ScanFailed, "Scan failed: " + (string.IsNullOrWhiteSpace(status.ScanError) ? "no reason given (see agent log)" : status.ScanError));

        if (status.PendingCount is null)
            return new(AgentUpdateKind.NotReported, status.ScanStatus == UpdateScanStatus.Unknown
                ? "Update search is turned off on this agent"
                : "Agent sent no pending-update count");

        var stale = status.ScanStatus == UpdateScanStatus.Stale && status.WindowsLastSearchUtc is { } last
            ? $" (Windows last searched {last.ToLocalTime():d MMM})"
            : "";

        if (status.PendingCount > 0)
        {
            var security = status.Items.Count(i => i.Classification is UpdateClassification.Security or UpdateClassification.Critical);
            var securityText = security > 0 ? $", {security} security/critical" : "";
            return new(AgentUpdateKind.UpdatesPending, $"{status.PendingCount} update(s) pending{securityText}{stale}");
        }

        return new(AgentUpdateKind.UpToDate, "No updates pending" + stale);
    }

    /// <summary>Null when a reboot may be offered; otherwise why the Reboot button is disabled.</summary>
    public static string? RebootBlockedReason(AgentUpdateKind kind, bool online, string? pipeline) =>
        !online ? "Agent is offline"
        : kind != AgentUpdateKind.RebootRequired ? "No restart is needed"
        : !string.IsNullOrEmpty(pipeline) ? $"Busy: pipeline {pipeline} holds this agent"
        : null;

    /// <summary>The pipeline holding the agent lock (its session id when the tag is empty), or null when free.</summary>
    public static string? PipelineOf(TestControllerGrpc.Services.AgentLockManager locks, string node) =>
        locks.GetLock(node) is { } l ? (string.IsNullOrEmpty(l.WatchItemTag) ? l.SessionId : l.WatchItemTag) : null;

    /// <summary>"3 (1 security)", or an em dash when the scan cannot be believed.</summary>
    public static string PendingText(NodeUpdateStatus? s)
    {
        if (s is not { ScanStatus: UpdateScanStatus.Ok, PendingCount: { } n }) return "\u2014";
        var security = s.Items.Count(i => i.Classification is UpdateClassification.Security or UpdateClassification.Critical);
        return security > 0 ? $"{n} ({security} security)" : n.ToString();
    }

    private static bool IsRebootRequired(NodeUpdateStatus s) =>
        s.State == WindowsUpdateState.RebootRequired || s.Details?.RebootReasons.Count > 0;
}
