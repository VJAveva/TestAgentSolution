namespace TestControllerGrpc.Core.Maintenance;

/// <summary>The plain reasons the history shows for a failed reboot or revert.</summary>
public static class MaintenanceFailureReasons
{
    public const string AgentUnreachableBeforeReboot = "agent unreachable before reboot (gRPC down)";
    public const string InterruptedByRestart = "interrupted by controller restart";
    public const string Cancelled = "cancelled by the operator";

    public static string Unexpected(Exception ex) => $"unexpected error: {ex.Message}";

    public static string NotBack(TimeSpan wait) => $"agent not back within {Math.Max(1, (int)Math.Round(wait.TotalMinutes))} min";

    public static string RevertApiError(string detail) => $"revert API error: {detail.Trim()}";

    /// <summary>A reboot that was never issued: the dispatcher's own wording mapped to one plain line.</summary>
    public static string ForRebootCommand(string? dispatcherMessage) =>
        dispatcherMessage is not null && dispatcherMessage.Contains("unreachable", StringComparison.OrdinalIgnoreCase)
            ? AgentUnreachableBeforeReboot
            : $"reboot command failed: {(string.IsNullOrWhiteSpace(dispatcherMessage) ? "no detail" : dispatcherMessage.Trim())}";
}
