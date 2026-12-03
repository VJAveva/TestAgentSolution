using System.Text.RegularExpressions;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Timeline;

/// <summary>A failed step as the "why did this run fail" panel shows it.</summary>
public sealed record FailedStep(
    string Id,
    string Step,
    string Agent,
    string GroupPath,
    DateTime? StartedUtc,
    double? DurationSeconds,
    double? ExpectedSeconds,
    int? ExitCode,
    /// <summary>The last error lines of its output (redacted), else its recorded error message.</summary>
    IReadOnlyList<string> ErrorLines)
{
    public string Label => $"{Step} on {Agent}";
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ConsequenceLink>))]
public enum ConsequenceLink
{
    /// <summary>Ran on the same agent after the root cause.</summary>
    SameAgent,
    /// <summary>Only runs if the root cause succeeds (a later step of a stop-on-failure sequence).</summary>
    WaitsOn,
    /// <summary>Did not run and no plan link is known (a run restored without its plan): attributed to the first root cause.</summary>
    After,
}

/// <summary>A later failure or a step that never ran, linked to the root cause it depends on.</summary>
public sealed record Consequence(string Id, string Step, string Agent, StepState Kind, ConsequenceLink Link);

public sealed record RootCause(FailedStep Step, IReadOnlyList<Consequence> Consequences)
{
    public int FailedCount => Consequences.Count(c => c.Kind == StepState.Failed);
    public int NotRunCount => Consequences.Count(c => c.Kind == StepState.NotRun);
}

/// <summary>"Why did this run fail?": root causes in time order, what each caused, and a one-line verdict.</summary>
public sealed record RunFailureAnalysis(
    string SessionId,
    string Pipeline,
    string Status,
    string Verdict,
    IReadOnlyList<RootCause> RootCauses,
    /// <summary>How long the run went on after the first root cause ended. Null while it is still running.</summary>
    double? TimeLostSeconds,
    int LaterFailures,
    int NotRun,
    DateTime GeneratedUtc);

/// <summary>
/// Finds the root causes of a run's failures. The earliest failure is a root cause; a later failure (or a step that
/// never ran) is its consequence when it ran on the same agent after it, or only runs if it succeeds. A failure with
/// no such link to an earlier one is a separate root cause. Pure: the session and the clock come in.
/// </summary>
public static class RunFailureAnalyzer
{
    public const int MaxErrorLines = 3;
    private const int MaxLineLength = 240;

    private static readonly Regex ErrorLine = new(
        @"\[FAIL\]|\berror\b|\bexception\b|\bfailed\b|\bfatal\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Null when nothing failed.</summary>
    public static RunFailureAnalysis? Analyze(ExecutionSession session, DurationEstimator estimator, DateTime nowUtc)
    {
        var (model, steps) = RunTimelineBuilder.BuildWithSteps(session, estimator, nowUtc);
        var bars = model.Bars;

        var failed = Enumerable.Range(0, bars.Count)
            .Where(i => bars[i].Kind == StepState.Failed)
            .OrderBy(i => bars[i].StartUtc ?? DateTime.MaxValue).ThenBy(i => i)
            .ToList();
        if (failed.Count == 0) return null;

        bool SameAgentAfter(int later, int earlier)
            => string.Equals(bars[later].Agent, bars[earlier].Agent, StringComparison.OrdinalIgnoreCase)
               && bars[later].StartUtc is { } l && bars[earlier].StartUtc is { } e && l >= e;

        var roots = new List<int>();
        var rootOf = new Dictionary<int, int>();
        var consequences = new Dictionary<int, List<Consequence>>();

        foreach (var f in failed)
        {
            ConsequenceLink? link = null;
            var cause = -1;
            foreach (var e in failed.TakeWhile(x => x != f))
            {
                if (steps[f].WaitsOn(steps[e])) link = ConsequenceLink.WaitsOn;
                else if (SameAgentAfter(f, e)) link = ConsequenceLink.SameAgent;
                else continue;
                cause = rootOf[e];
                break;
            }

            if (link is null)
            {
                roots.Add(f);
                rootOf[f] = f;
                consequences[f] = [];
            }
            else
            {
                rootOf[f] = cause;
                consequences[cause].Add(ConsequenceOf(bars[f], link.Value));
            }
        }

        foreach (var n in Enumerable.Range(0, bars.Count).Where(i => bars[i].Kind == StepState.NotRun))
        {
            var gate = failed.FirstOrDefault(e => steps[n].WaitsOn(steps[e]), -1);
            var cause = gate >= 0 ? rootOf[gate] : roots[0];
            consequences[cause].Add(ConsequenceOf(bars[n], gate >= 0 ? ConsequenceLink.WaitsOn : ConsequenceLink.After));
        }

        var logs = session.GetRecentLogs(0);
        var rootCauses = roots.Select(r => new RootCause(Failed(bars[r], logs), consequences[r])).ToList();

        double? lost = null;
        if (session.State != SessionState.Running && bars[roots[0]].EndUtc is { } firstEnd)
            lost = Math.Max(0, ((session.CompletedUtc ?? nowUtc) - firstEnd).TotalSeconds);

        var laterFailures = rootCauses.Sum(r => r.FailedCount);
        var notRun = rootCauses.Sum(r => r.NotRunCount);
        return new RunFailureAnalysis(
            session.SessionId, session.WatchItemTag, RunStatus.Display(session.State),
            Verdict(rootCauses.Select(r => r.Step).ToList(), laterFailures, notRun),
            rootCauses, lost, laterFailures, notRun, nowUtc);
    }

    private static Consequence ConsequenceOf(TimelineBar bar, ConsequenceLink link)
        => new(bar.Id, bar.Step, bar.Agent, bar.Kind, link);

    private static FailedStep Failed(TimelineBar bar, IReadOnlyList<PipelineLogEntry> logs)
    {
        double? took = bar.StartUtc is { } s && bar.EndUtc is { } e ? (e - s).TotalSeconds : null;
        return new FailedStep(bar.Id, bar.Step, bar.Agent, bar.GroupPath, bar.StartUtc, took, bar.ExpectedSeconds,
            bar.ExitCode, ErrorLinesOf(bar, logs));
    }

    /// <summary>The step's own error output if the log still has it (live runs), else its recorded error message.</summary>
    internal static IReadOnlyList<string> ErrorLinesOf(TimelineBar bar, IReadOnlyList<PipelineLogEntry> logs)
    {
        var fromLog = new List<string>();
        if (bar.StartUtc is { } start)
        {
            var from = start.AddSeconds(-1);
            var to = (bar.EndUtc ?? DateTime.MaxValue.AddDays(-1)).AddSeconds(2);
            fromLog = logs
                .Where(l => string.Equals(l.AgentName ?? ActionDurationSampler.ControllerAgent, bar.Agent, StringComparison.OrdinalIgnoreCase))
                .Where(l => Utc(l.Timestamp) is var t && t >= from && t <= to)
                .Select(l => l.Message)
                .Where(m => !string.IsNullOrWhiteSpace(m) && ErrorLine.IsMatch(m))
                .ToList();
        }

        var lines = fromLog.Count > 0
            ? fromLog
            : (bar.Reason ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        return lines.TakeLast(MaxErrorLines)
            .Select(l => SecurityRedactor.Redact(l.Trim()) ?? "")
            .Select(l => l.Length > MaxLineLength ? l[..MaxLineLength] + "…" : l)
            .Where(l => l.Length > 0)
            .ToList();
    }

    private static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Utc ? t : t.ToUniversalTime();

    /// <summary>"Install build failed on jvgr1 and jvhist (exit 1603). 12 later steps failed as a result."</summary>
    public static string Verdict(IReadOnlyList<FailedStep> roots, int laterFailures, int notRun)
    {
        var parts = roots
            .GroupBy(r => r.Step, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var agents = g.Select(r => r.Agent).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var exits = g.Where(r => r.ExitCode is not null).Select(r => r.ExitCode!.Value).Distinct().ToList();
                var exit = exits.Count == 0 ? "" : $" (exit {string.Join(", ", exits)})";
                return $"{g.Key} failed on {JoinAnd(agents)}{exit}";
            })
            .ToList();

        var verdict = JoinAnd(parts) + ".";
        string Steps(int n) => n == 1 ? "1 later step" : $"{n} later steps";
        if (laterFailures > 0 && notRun > 0) verdict += $" {Steps(laterFailures)} failed as a result and {notRun} did not run.";
        else if (laterFailures > 0) verdict += $" {Steps(laterFailures)} failed as a result.";
        else if (notRun > 0) verdict += $" {(notRun == 1 ? "1 step" : $"{notRun} steps")} did not run as a result.";
        return verdict;
    }

    private static string JoinAnd(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };
}
