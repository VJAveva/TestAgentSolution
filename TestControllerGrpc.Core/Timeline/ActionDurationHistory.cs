using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Timeline;

/// <summary>
/// One successful run of one step on one agent. The step is identified by pipeline + GroupPath + Tag + occurrence,
/// because NodeIds are regenerated every time the WatchList loads. Renaming a step's Tag therefore starts a new history.
/// </summary>
/// <param name="GroupPath">Null for runs saved before GroupPath was recorded; such samples match any group path.</param>
/// <param name="Occurrence">1 for the first time this Tag ran on this agent under this GroupPath in the run, 2 for the second...</param>
public sealed record ActionDurationSample(
    string SessionId,
    string Pipeline,
    string? GroupPath,
    string StepTag,
    int Occurrence,
    string Agent,
    DateTime StartedUtc,
    double DurationSeconds,
    int? ExitCode,
    double? RebootSeconds);

/// <summary>Durable per-step duration history used for expected-time estimates.</summary>
public interface IActionDurationHistory
{
    /// <summary>Fire-and-forget: queues samples for a background writer. Never blocks a run.</summary>
    void Enqueue(IReadOnlyList<ActionDurationSample> samples);

    /// <summary>Every retained sample of one pipeline, newest first.</summary>
    Task<IReadOnlyList<ActionDurationSample>> GetSamplesAsync(string pipeline, CancellationToken ct);
}

/// <summary>Turns finished runs into duration samples.</summary>
public static class ActionDurationSampler
{
    public const string ControllerAgent = "Controller";

    public static IReadOnlyList<ActionDurationSample> FromSession(ExecutionSession session)
        => Build(session.SessionId, session.WatchItemTag, session.ActionResults
            .OrderBy(r => r.Sequence)
            .Select(r => new Row(r.GroupPath, r.ActionTag, r.AgentName, r.Outcome.ToString(),
                r.StartedUtc, r.Duration, r.ExitCode, r.RebootSentUtc, r.BackOnlineUtc)));

    public static IReadOnlyList<ActionDurationSample> FromPersisted(ExecutionSessionManager.PersistedSession session)
        => Build(session.SessionId, session.WatchItemTag, session.ActionResults
            .OrderBy(r => r.Sequence)
            .Select(r => new Row(r.GroupPath, r.ActionTag, r.AgentName, r.Outcome,
                ParseUtc(r.StartedUtc), TimeSpan.TryParse(r.Duration, out var d) ? d : null, r.ExitCode,
                ParseUtc(r.RebootSentUtc), ParseUtc(r.BackOnlineUtc))));

    private sealed record Row(
        string? GroupPath, string Tag, string? Agent, string Outcome, DateTime? StartedUtc, TimeSpan? Duration,
        int? ExitCode, DateTime? RebootSentUtc, DateTime? BackOnlineUtc);

    private static IReadOnlyList<ActionDurationSample> Build(string sessionId, string pipeline, IEnumerable<Row> rows)
    {
        var samples = new List<ActionDurationSample>();
        if (string.IsNullOrEmpty(pipeline)) return samples;

        // Every row counts towards occurrence, kept or not, so the second "Prep" is always #2.
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var agent = string.IsNullOrWhiteSpace(row.Agent) ? ControllerAgent : row.Agent;
            var key = $"{row.GroupPath}\u0001{row.Tag}\u0001{agent}";
            var occurrence = seen[key] = seen.GetValueOrDefault(key) + 1;

            if (!string.Equals(row.Outcome, nameof(ActionOutcome.Success), StringComparison.OrdinalIgnoreCase)) continue;
            if (row.StartedUtc is not { } started || row.Duration is not { } duration || duration <= TimeSpan.Zero) continue;
            if (string.IsNullOrWhiteSpace(row.Tag)) continue;

            double? reboot = row.RebootSentUtc is { } sent && row.BackOnlineUtc is { } back && back >= sent
                ? (back - sent).TotalSeconds
                : null;

            samples.Add(new ActionDurationSample(sessionId, pipeline, row.GroupPath, row.Tag, occurrence, agent,
                started, duration.TotalSeconds, row.ExitCode, reboot));
        }
        return samples;
    }

    private static DateTime? ParseUtc(string? value)
    {
        if (!DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var utc)) return null;
        return utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
    }
}

/// <summary>Feeds the duration history: every archived run, plus a one-off backfill from the saved session file.</summary>
public sealed class ActionDurationRecorder : IDisposable
{
    private readonly ExecutionSessionManager _sessions;
    private readonly IActionDurationHistory _history;

    public ActionDurationRecorder(ExecutionSessionManager sessions, IActionDurationHistory history)
    {
        _sessions = sessions;
        _history = history;
        _sessions.SessionArchived += OnArchived;
    }

    private void OnArchived(ExecutionSession session)
    {
        var samples = ActionDurationSampler.FromSession(session);
        if (samples.Count > 0) _history.Enqueue(samples);
    }

    /// <summary>Queues samples from every run in the session file. Safe to repeat: the store ignores samples it already has.</summary>
    public int Backfill()
    {
        var samples = _sessions.GetPersistedHistory().SelectMany(ActionDurationSampler.FromPersisted).ToList();
        if (samples.Count > 0) _history.Enqueue(samples);
        return samples.Count;
    }

    public void Dispose() => _sessions.SessionArchived -= OnArchived;
}
