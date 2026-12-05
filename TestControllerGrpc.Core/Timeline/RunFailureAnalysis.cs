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

    /// <summary>One plain line: why it failed. Never the raw command line.</summary>
    public string Reason { get; init; } = "";
    public string NextAction { get; init; } = "";
    public ReasonKind ReasonKind { get; init; } = ReasonKind.Unknown;

    /// <summary>The install summary page on the controller, when the step wrote one.</summary>
    public string? SummaryPath { get; init; }

    /// <summary>The work succeeded; only the watcher or the exit code disagreed.</summary>
    public bool IsWarning { get; init; }
}

/// <summary>One row of the mail's node table: how far a node got and why it stopped.</summary>
public sealed record NodeOutcome(string Node, string StageReached, string Result, string Reason, string NextAction, string? SummaryPath);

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
    DateTime GeneratedUtc)
{
    /// <summary>Every node, passes included, in the order they first ran.</summary>
    public IReadOnlyList<NodeOutcome> Nodes { get; init; } = [];

    /// <summary>"Run tests on jvgr1" for every step that never started.</summary>
    public IReadOnlyList<string> NotRunSteps { get; init; } = [];

    /// <summary>True when every root cause is a warning: the work succeeded, a watcher or exit code disagreed.</summary>
    public bool OnlyWarnings => RootCauses.Count > 0 && RootCauses.All(r => r.Step.IsWarning) && LaterFailures == 0;
}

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

    /// <summary>Null when nothing failed. <paramref name="controller"/> names the share the install summaries are copied to.</summary>
    public static RunFailureAnalysis? Analyze(ExecutionSession session, DurationEstimator estimator, DateTime nowUtc, string? controller = null)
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
        var host = string.IsNullOrWhiteSpace(controller) ? Environment.MachineName : controller;
        var rootCauses = roots.Select(r => new RootCause(Failed(bars[r], logs, host), consequences[r])).ToList();

        double? lost = null;
        if (session.State != SessionState.Running && bars[roots[0]].EndUtc is { } firstEnd)
            lost = Math.Max(0, ((session.CompletedUtc ?? nowUtc) - firstEnd).TotalSeconds);

        var laterFailures = rootCauses.Sum(r => r.FailedCount);
        var notRun = rootCauses.Sum(r => r.NotRunCount);
        return new RunFailureAnalysis(
            session.SessionId, session.WatchItemTag, RunStatus.Display(session.State),
            Verdict(rootCauses.Select(r => r.Step).ToList(), laterFailures, notRun),
            rootCauses, lost, laterFailures, notRun, nowUtc)
        {
            Nodes = NodesOf(bars, rootCauses),
            NotRunSteps = bars.Where(b => b.Kind == StepState.NotRun).Select(b => $"{b.Step} on {b.Agent}").ToList(),
        };
    }

    private static IReadOnlyList<NodeOutcome> NodesOf(IReadOnlyList<TimelineBar> bars, IReadOnlyList<RootCause> roots)
    {
        var first = roots[0].Step;
        return bars
            .Where(b => !string.Equals(b.Agent, ActionDurationSampler.ControllerAgent, StringComparison.OrdinalIgnoreCase))
            .GroupBy(b => b.Agent, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var started = g.Where(b => b.Kind is StepState.Done or StepState.Failed or StepState.Running).ToList();
                var last = started.OrderBy(b => b.StartUtc ?? DateTime.MinValue).LastOrDefault();
                var stage = last is null ? "not started" : TopGroup(last);
                var root = roots.Select(r => r.Step).FirstOrDefault(s => string.Equals(s.Agent, g.Key, StringComparison.OrdinalIgnoreCase));
                if (root is not null)
                    return new NodeOutcome(g.Key, stage, root.IsWarning ? "Passed with warnings" : "Failed", root.Reason, root.NextAction, root.SummaryPath);
                if (g.Any(b => b.Kind == StepState.Failed))
                    return new NodeOutcome(g.Key, stage, "Failed", $"Failed after {first.Label}.", "Fix the root cause first.", null);
                if (started.Count == 0)
                    return new NodeOutcome(g.Key, stage, "Did not run", $"Stopped by {first.Label}.", "", null);
                if (g.Any(b => b.Kind == StepState.NotRun))
                    return new NodeOutcome(g.Key, stage, "Stopped", $"Later steps did not run because of {first.Label}.", "", null);
                if (g.Any(b => b.Kind == StepState.Running))
                    return new NodeOutcome(g.Key, stage, "Running", "", "", null);
                return new NodeOutcome(g.Key, stage, "Passed", "", "", null);
            })
            .ToList();
    }

    private static string TopGroup(TimelineBar bar)
        => bar.GroupPath.Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? bar.Step;

    private static Consequence ConsequenceOf(TimelineBar bar, ConsequenceLink link)
        => new(bar.Id, bar.Step, bar.Agent, bar.Kind, link);

    private static FailedStep Failed(TimelineBar bar, IReadOnlyList<PipelineLogEntry> logs, string controller)
    {
        double? took = bar.StartUtc is { } s && bar.EndUtc is { } e ? (e - s).TotalSeconds : null;
        var reason = StepFailureReasons.Explain(bar, OutputOf(bar, logs), controller);
        return new FailedStep(bar.Id, bar.Step, bar.Agent, bar.GroupPath, bar.StartUtc, took, bar.ExpectedSeconds,
            bar.ExitCode, ErrorLinesOf(bar, logs))
        {
            Reason = reason.Text,
            NextAction = reason.NextAction,
            ReasonKind = reason.Kind,
            SummaryPath = reason.SummaryPath,
            IsWarning = reason.IsWarning,
        };
    }

    /// <summary>Everything the step's agent logged while the step ran (live runs only).</summary>
    internal static IReadOnlyList<string> OutputOf(TimelineBar bar, IReadOnlyList<PipelineLogEntry> logs)
    {
        if (bar.StartUtc is not { } start) return [];
        var from = start.AddSeconds(-1);
        var to = (bar.EndUtc ?? DateTime.MaxValue.AddDays(-1)).AddSeconds(2);
        return logs
            .Where(l => string.Equals(l.AgentName ?? ActionDurationSampler.ControllerAgent, bar.Agent, StringComparison.OrdinalIgnoreCase))
            .Where(l => Utc(l.Timestamp) is var t && t >= from && t <= to)
            .Select(l => l.Message ?? "")
            .ToList();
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
            .GroupBy(r => (Generic(r).ToLowerInvariant(), r.ReasonKind))
            .Select(g =>
            {
                var step = Generic(g.First());
                var agents = g.Select(r => r.Agent).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var they = agents.Count switch { 1 => "it", 2 => "both", _ => $"all {agents.Count}" };
                switch (g.Key.ReasonKind)
                {
                    case ReasonKind.InstalledOk:
                        return $"{step} reported a failure on {JoinAnd(agents)}; {they} had actually installed";
                    case ReasonKind.StepTimeout:
                        return $"{step} took longer than its Timeout on {JoinAnd(agents)}";
                    case ReasonKind.AgentUnreachable:
                        return $"{JoinAnd(agents)} could not be reached during {step}";
                }
                var exits = g.Where(r => r.ExitCode is not null).Select(r => r.ExitCode!.Value).Distinct().ToList();
                var exit = exits.Count == 0 ? "" : $" (exit {string.Join(", ", exits)})";
                return $"{step} failed on {JoinAnd(agents)}{exit}";
            })
            .ToList();

        var verdict = JoinAnd(parts) + ".";
        string Steps(int n) => n == 1 ? "1 later step" : $"{n} later steps";
        if (laterFailures > 0 && notRun > 0) verdict += $" {Steps(laterFailures)} failed as a result and {notRun} did not run.";
        else if (laterFailures > 0) verdict += $" {Steps(laterFailures)} failed as a result.";
        else if (notRun > 0) verdict += $" {(notRun == 1 ? "1 step" : $"{notRun} steps")} did not run as a result.";
        return verdict;
    }

    /// <summary>"Install build on jvhist" -> "Install build", so the same step on several nodes reads as one.</summary>
    private static string Generic(FailedStep s)
    {
        var suffix = " on " + s.Agent;
        return s.Step.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? s.Step[..^suffix.Length] : s.Step;
    }

    private static string JoinAnd(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };
}
