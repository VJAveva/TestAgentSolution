namespace TestControllerGrpc.Services;

/// <summary>Result of executing a single action (local or remote).</summary>
public sealed record ActionResult(bool Success, int ExitCode, string ErrorMessage)
{
    /// <summary>Set only by a reboot step: restart accepted, and agent answering again.</summary>
    public DateTime? RebootSentUtc { get; init; }
    public DateTime? BackOnlineUtc { get; init; }

    /// <summary>Set when the step succeeded with something missing; the step is then reported as Warning.</summary>
    public string? Warning { get; init; }
}

/// <summary>Log entry emitted by the action pipeline executor.</summary>
/// <remarks>
/// <see cref="AgentName"/> and <see cref="SessionId"/> are optional attribution
/// added in P2-1 so the multi-session dashboard can filter logs per agent and
/// per session. Existing callers that pass only the first three arguments
/// remain source-compatible.
/// <para>
/// <see cref="RunId"/>, <see cref="Pipeline"/>, <see cref="Action"/> and
/// <see cref="Exception"/> are the structured tracing fields: <see cref="RunId"/>
/// groups every entry of one execution end-to-end (mirrors the gRPC
/// <c>x-correlation-id</c>), while <see cref="Action"/>/<see cref="Pipeline"/>
/// identify the failing step without overloading <see cref="Category"/>.
/// </para>
/// </remarks>
public sealed record PipelineLogEntry(
    DateTime Timestamp,
    string Category,
    string Message,
    string? AgentName = null,
    string? SessionId = null,
    string? Severity = null,
    string? RunId = null,
    string? Pipeline = null,
    string? Action = null,
    string? Exception = null);

/// <summary>A single step in agent diagnostic results.</summary>
public sealed record DiagnosticStep(string Name, bool Passed, string Detail, bool IsFatal = true);

/// <summary>Per-agent health state tracked by the resilience layer.</summary>
public sealed record AgentHealthState
{
    /// <summary>Logical name of the agent this state applies to.</summary>
    public required string AgentName { get; init; }

    /// <summary>Indicates whether the agent is currently considered healthy by the circuit breaker.</summary>
    public bool IsHealthy { get; set; } = true;

    /// <summary>Number of consecutive failed operations since the last success.</summary>
    public int ConsecutiveFailures { get; set; }

    /// <summary>UTC timestamp of the most recent successful interaction with the agent, if any.</summary>
    public DateTime? LastSuccessUtc { get; set; }

    /// <summary>UTC timestamp at which the circuit breaker was last opened, if currently open.</summary>
    public DateTime? CircuitOpenedUtc { get; set; }

    /// <summary>UTC timestamp of the last auto channel reset, used to enforce a cooldown period.</summary>
    public DateTime? LastAutoResetUtc { get; set; }
}
