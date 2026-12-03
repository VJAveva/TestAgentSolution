using TestControllerGrpc.Models;

namespace TestControllerGrpc.Services;

/// <summary>One mapping from a run's final state to the words every view shows, so they cannot disagree.</summary>
public static class RunStatus
{
    public const string Succeeded = "Succeeded";
    public const string CompletedWithFailures = "Completed with failures";
    public const string Failed = "Failed";
    public const string Running = "Running";

    /// <summary>Wire value of ExecutionCompletedEvent / SignalR "ExecutionCompleted": Success | PartialFailure | Failed.</summary>
    public static string EventState(SessionState? state) => state switch
    {
        SessionState.PartialFailure => "PartialFailure",
        SessionState.Failed => "Failed",
        _ => "Success",
    };

    public static string Display(SessionState state) => state switch
    {
        SessionState.Running => Running,
        SessionState.Completed => Succeeded,
        SessionState.PartialFailure => CompletedWithFailures,
        _ => Failed,
    };

    /// <summary>Display text for an event-state string (Success / PartialFailure / Failed / Cancelled ...).</summary>
    public static string DisplayOfEventState(string state) => state switch
    {
        "Success" => Succeeded,
        "PartialFailure" => CompletedWithFailures,
        _ => state,
    };

    /// <summary>
    /// The completion event for a finished run, from its step results. <paramref name="failedAnyway"/>: the caller saw the
    /// run fail outside the step results (an event threw), which must never read as a success.
    /// </summary>
    public static ExecutionCompletedEvent CompletedEvent(ExecutionSession? session, string sessionId, string tag, bool failedAnyway = false)
    {
        var state = EventState(session?.State);
        if (failedAnyway && state == "Success") state = "Failed";
        return new ExecutionCompletedEvent(sessionId, tag, state,
            session?.SucceededCount ?? 0, session?.FailedCount ?? 0, session?.TotalActions ?? 0);
    }
}
