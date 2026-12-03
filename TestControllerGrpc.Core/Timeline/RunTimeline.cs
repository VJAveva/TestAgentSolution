using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Timeline;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<RowState>))]
public enum RowState { Idle, Waiting, Running, Done, Failed }

/// <summary>One run's timeline: the single model both the WPF view and GET .../timeline serve.</summary>
public sealed record RunTimeline(
    TimelineHeader Header,
    IReadOnlyList<TimelineRow> Rows,
    IReadOnlyList<TimelineBar> Bars,
    /// <summary>False on a host without duration history: every estimate reads "unavailable".</summary>
    bool EstimatesAvailable,
    DateTime GeneratedUtc);

public sealed record TimelineHeader(
    string SessionId,
    string Pipeline,
    string Status,
    bool IsRunning,
    string Build,
    DateTime StartedUtc,
    DateTime? FinishedUtc,
    /// <summary>Actual finish for a finished run, forecast otherwise.</summary>
    DateTime ExpectedFinishUtc,
    bool FinishIsLowerBound,
    int StepsWithoutEstimate,
    int StepsDone,
    int StepsTotal,
    int Failed,
    double ProgressPercent,
    ProgressSplit Split);

/// <summary>Shares of the progress bar, weighted by expected time (by count when nothing has an estimate). Sums to 100.</summary>
public sealed record ProgressSplit(double Done, double Failed, double Running, double Waiting);

public sealed record TimelineRow(
    string Agent,
    bool IsController,
    /// <summary>False for an agent added only because the user asked to see every agent.</summary>
    bool InRun,
    RowState State,
    /// <summary>The bar the left column describes: the running step, the next waiting one, or the last failure.</summary>
    string? FocusBarId);

public sealed record TimelineBar(
    string Id,
    string NodeId,
    int Occurrence,
    string Agent,
    string Step,
    string GroupPath,
    StepState Kind,
    DateTime? StartUtc,
    DateTime? EndUtc,
    double? ExpectedSeconds,
    int SampleCount,
    EstimateSource EstimateSource,
    bool EndIsLowerBound,
    int TimeoutSeconds,
    int? ExitCode,
    string? Reason,
    bool IsReboot,
    DateTime? RebootSentUtc,
    DateTime? BackOnlineUtc,
    DateTime? LastOutputUtc);

/// <summary>An entry of the run picker.</summary>
public sealed record TimelineRunSummary(
    string SessionId, string Pipeline, DateTime StartedUtc, string Status, bool IsRunning, double DurationSeconds);

/// <summary>Builds <see cref="RunTimeline"/> from a session. Pure apart from the inputs, so WPF and REST show the same values.</summary>
public static class RunTimelineBuilder
{
    public const int PickerSize = 20;

    /// <summary>Running runs first (newest first), then finished ones; the first entry is the default selection.</summary>
    public static IReadOnlyList<TimelineRunSummary> ListRuns(ExecutionSessionManager sessions, DateTime nowUtc)
        => sessions.GetActiveSessions().OrderByDescending(s => s.StartedUtc)
            .Concat(sessions.GetHistory(PickerSize).OrderByDescending(s => s.StartedUtc))
            .Take(PickerSize)
            .Select(s => new TimelineRunSummary(
                s.SessionId, s.WatchItemTag, s.StartedUtc, StatusOf(s), s.State == SessionState.Running,
                ((s.CompletedUtc ?? nowUtc) - s.StartedUtc).TotalSeconds))
            .ToList();

    public static RunTimeline Build(
        ExecutionSession session, DurationEstimator estimator, DateTime nowUtc, IEnumerable<string>? otherAgents = null)
        => BuildWithSteps(session, estimator, nowUtc, otherAgents).Model;

    /// <summary>The timeline plus the forecast steps behind its bars (same order), which carry plan positions.</summary>
    public static (RunTimeline Model, IReadOnlyList<StepForecast> Steps) BuildWithSteps(
        ExecutionSession session, DurationEstimator estimator, DateTime nowUtc, IEnumerable<string>? otherAgents = null)
    {
        var finished = session.State != SessionState.Running;
        var results = session.ActionResults.ToList();
        var seen = results.Select(r => r.Sequence).ToHashSet();
        var running = session.RunningActions.Where(r => !seen.Contains(r.Sequence)).ToList();

        // (NodeId, occurrence) -> what happened, in the order the steps started.
        var actuals = new Dictionary<(string, int), (StepActual Actual, ActionExecutionResult Result)>();
        var perNode = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in results.Concat(running).OrderBy(r => r.Sequence))
        {
            if (string.IsNullOrEmpty(r.NodeId)) continue;
            var occ = perNode[r.NodeId] = perNode.GetValueOrDefault(r.NodeId) + 1;
            var isRunning = !seen.Contains(r.Sequence);
            // A run cancelled mid-step leaves the step unfinished: it ended, failed, when the run did.
            var ended = isRunning ? (finished ? session.CompletedUtc ?? nowUtc : (DateTime?)null) : r.StartedUtc + r.Duration;
            actuals[(r.NodeId, occ)] = (new StepActual(r.StartedUtc, ended, isRunning ? finished : r.IsRetryable), r);
        }

        var forecast = session.SnapshotNodes.Count > 0
            ? RunForecaster.Forecast(new ForecastInput
            {
                Nodes = session.SnapshotNodes,
                Templates = session.SnapshotTemplates,
                ResolveAgent = AgentResolver(session, results.Concat(running)),
                PatchCount = string.IsNullOrWhiteSpace(session.Patches) ? 0 : session.Patches.Split(',', StringSplitOptions.RemoveEmptyEntries).Length,
                Actual = (id, occ) => actuals.TryGetValue((id, occ), out var a) ? a.Actual : null,
                Estimator = estimator,
                RunStartUtc = session.StartedUtc,
                NowUtc = nowUtc,
                RunFinished = finished,
            })
            : FromResultsOnly(results.Concat(running), actuals, estimator, session, nowUtc, finished);

        var bars = forecast.Steps.Select(s =>
        {
            actuals.TryGetValue((s.NodeId, s.Occurrence), out var a);
            var r = a.Result;
            return new TimelineBar(
                $"{s.NodeId}#{s.Occurrence}", s.NodeId, s.Occurrence, s.Agent, s.Tag, s.GroupPath, s.State,
                s.StartUtc, s.EndUtc, s.Estimate.ExpectedSeconds, s.Estimate.SampleCount, s.Estimate.Source,
                s.EndIsLowerBound, s.TimeoutSeconds, r?.ExitCode,
                s.State == StepState.Failed ? r?.ErrorMessage : null,
                s.IsReboot, r?.RebootSentUtc, r?.BackOnlineUtc,
                s.State == StepState.Running ? session.LastOutputUtc(s.Agent) : null);
        }).ToList();

        return (new RunTimeline(
            Header(session, forecast, bars, finished),
            Rows(bars, otherAgents),
            bars,
            estimator.IsAvailable,
            nowUtc), forecast.Steps);
    }

    public static string StatusOf(ExecutionSession s) => RunStatus.Display(s.State);

    /// <summary>Raw AgentName -> machine: from steps that already ran (the executor's own resolution), else the run's parameters.</summary>
    private static Func<string?, string> AgentResolver(ExecutionSession session, IEnumerable<ActionExecutionResult> seen)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in seen)
            if (r.OriginalNode is ActionConfig { AgentName: { Length: > 0 } raw } && !string.IsNullOrEmpty(r.AgentName))
                map.TryAdd(raw, r.AgentName);

        return raw =>
        {
            if (string.IsNullOrWhiteSpace(raw)) return ActionDurationSampler.ControllerAgent;
            if (map.TryGetValue(raw, out var resolved)) return resolved;
            if (raw.StartsWith('[') && raw.EndsWith(']'))
            {
                var key = raw[1..^1];
                if (session.ResolvedParameters.TryGetValue(key, out var v) && v.Length > 0) return v;
                if (key.StartsWith('_') && session.ResolvedParameters.TryGetValue(key[1..], out v) && v.Length > 0) return v;
            }
            return raw;
        };
    }

    /// <summary>A run restored from disk has no plan (the snapshot is not saved): show what ran, forecast nothing.</summary>
    private static RunForecast FromResultsOnly(
        IEnumerable<ActionExecutionResult> all, Dictionary<(string, int), (StepActual Actual, ActionExecutionResult Result)> actuals,
        DurationEstimator estimator, ExecutionSession session, DateTime nowUtc, bool finished)
    {
        var steps = new List<StepForecast>();
        var stepOcc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var perNode = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in all.OrderBy(r => r.Sequence))
        {
            var agent = string.IsNullOrWhiteSpace(r.AgentName) ? ActionDurationSampler.ControllerAgent : r.AgentName;
            var key = $"{r.GroupPath}\u0001{r.ActionTag}\u0001{agent}";
            var occ = stepOcc[key] = stepOcc.GetValueOrDefault(key) + 1;
            var estimate = estimator.Estimate(new StepKey(r.GroupPath, r.ActionTag, occ, agent));

            // Same numbering as the actuals map; results from before NodeIds existed get one of their own.
            var nodeId = string.IsNullOrEmpty(r.NodeId) ? $"r{r.Sequence}" : r.NodeId;
            var nodeOcc = perNode[nodeId] = perNode.GetValueOrDefault(nodeId) + 1;
            if (!actuals.TryGetValue((nodeId, nodeOcc), out var entry))
                actuals[(nodeId, nodeOcc)] = entry = (new StepActual(r.StartedUtc, r.StartedUtc + r.Duration, r.IsRetryable), r);
            var actual = entry.Actual;

            var state = actual.EndedUtc is null ? StepState.Running : actual.Failed ? StepState.Failed : StepState.Done;
            var expectedEnd = estimate.ExpectedSeconds is { } x ? actual.StartedUtc.AddSeconds(x) : nowUtc;
            var end = actual.EndedUtc ?? (expectedEnd > nowUtc ? expectedEnd : nowUtc);
            var config = r.OriginalNode as ActionConfig;
            steps.Add(new StepForecast(nodeId, nodeOcc, r.ActionTag, r.GroupPath, agent,
                config?.IsReboot ?? r.RebootSentUtc is not null, config?.Timeout ?? 0,
                state, actual.StartedUtc, end, estimate, state == StepState.Running && !estimate.HasValue));
        }

        var finish = finished
            ? session.CompletedUtc ?? steps.Select(s => s.EndUtc ?? session.StartedUtc).DefaultIfEmpty(session.StartedUtc).Max()
            : steps.Select(s => s.EndUtc ?? nowUtc).DefaultIfEmpty(nowUtc).Max();
        return new RunForecast(steps, finish, false, steps.Count(s => s.EndIsLowerBound), 0);
    }

    private static TimelineHeader Header(ExecutionSession session, RunForecast forecast, IReadOnlyList<TimelineBar> bars, bool finished)
    {
        var counted = bars.Where(b => b.Kind is not (StepState.Skipped or StepState.NotRun)).ToList();
        var done = counted.Count(b => b.Kind == StepState.Done);
        var failed = counted.Count(b => b.Kind == StepState.Failed);

        double Weight(TimelineBar b) => b.ExpectedSeconds
            ?? (b.StartUtc is { } s && b.EndUtc is { } e && b.Kind is StepState.Done or StepState.Failed ? (e - s).TotalSeconds : 0);
        var byWeight = counted.Sum(Weight) > 0;
        double Share(StepState kind)
        {
            var total = byWeight ? counted.Sum(Weight) : counted.Count;
            if (total <= 0) return 0;
            var part = counted.Where(b => b.Kind == kind).Sum(b => byWeight ? Weight(b) : 1);
            return Math.Round(100 * part / total, 2);
        }

        var progress = session.SnapshotNodes.Count > 0 ? forecast.ProgressPercent
            : counted.Count == 0 ? 100 : 100.0 * (done + failed) / counted.Count;

        return new TimelineHeader(
            session.SessionId, session.WatchItemTag, StatusOf(session), !finished, session.BuildLabel,
            session.StartedUtc, finished ? session.CompletedUtc : null,
            finished ? session.CompletedUtc ?? forecast.ExpectedFinishUtc : forecast.ExpectedFinishUtc,
            forecast.FinishIsLowerBound, forecast.StepsWithoutEstimate,
            done + failed, counted.Count, failed, Math.Round(progress, 2),
            new ProgressSplit(Share(StepState.Done), Share(StepState.Failed), Share(StepState.Running), Share(StepState.Waiting)));
    }

    private static IReadOnlyList<TimelineRow> Rows(IReadOnlyList<TimelineBar> bars, IEnumerable<string>? otherAgents)
    {
        var rows = bars.GroupBy(b => b.Agent, StringComparer.OrdinalIgnoreCase)
            .Select(g => RowFor(g.Key, g.ToList()))
            .OrderBy(r => r.IsController ? 0 : 1).ThenBy(r => r.Agent, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var inRun = rows.Select(r => r.Agent).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in (otherAgents ?? []).Where(a => !string.IsNullOrWhiteSpace(a) && inRun.Add(a))
                     .OrderBy(a => a, StringComparer.OrdinalIgnoreCase))
            rows.Add(new TimelineRow(agent, false, InRun: false, RowState.Idle, null));
        return rows;
    }

    private static TimelineRow RowFor(string agent, List<TimelineBar> bars)
    {
        var isController = string.Equals(agent, ActionDurationSampler.ControllerAgent, StringComparison.OrdinalIgnoreCase);
        TimelineRow Row(RowState state, TimelineBar? focus) => new(agent, isController, true, state, focus?.Id);

        if (bars.Where(b => b.Kind == StepState.Running).OrderBy(b => b.StartUtc).FirstOrDefault() is { } run) return Row(RowState.Running, run);
        if (bars.Where(b => b.Kind == StepState.Waiting).OrderBy(b => b.StartUtc).FirstOrDefault() is { } next) return Row(RowState.Waiting, next);
        if (bars.Where(b => b.Kind == StepState.Failed).OrderByDescending(b => b.EndUtc).FirstOrDefault() is { } fail) return Row(RowState.Failed, fail);
        if (bars.Where(b => b.Kind == StepState.Done).OrderByDescending(b => b.EndUtc).FirstOrDefault() is { } last) return Row(RowState.Done, last);
        return Row(RowState.Idle, null);
    }
}

/// <summary>The timeline service both hosts register: picker list and one run's model.</summary>
public sealed class RunTimelineService(ExecutionSessionManager sessions, IDurationEstimator estimator, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public IReadOnlyList<TimelineRunSummary> ListRuns() => RunTimelineBuilder.ListRuns(sessions, _clock.GetUtcNow().UtcDateTime);

    /// <summary>Null when no such run is known (active or in the last 50).</summary>
    public async Task<RunTimeline?> GetAsync(string sessionId, IEnumerable<string>? otherAgents, CancellationToken ct)
    {
        if (sessions.GetSession(sessionId) is not { } session) return null;
        var forPipeline = await estimator.ForPipelineAsync(session.WatchItemTag, ct).ConfigureAwait(false);
        return RunTimelineBuilder.Build(session, forPipeline, _clock.GetUtcNow().UtcDateTime, otherAgents);
    }

    /// <summary>Null when no such run is known; <see cref="RunFailureReport.HasFailures"/> false when nothing failed.</summary>
    public async Task<RunFailureReport?> GetFailureReportAsync(string sessionId, CancellationToken ct)
    {
        if (sessions.GetSession(sessionId) is not { } session) return null;
        var forPipeline = await estimator.ForPipelineAsync(session.WatchItemTag, ct).ConfigureAwait(false);
        var analysis = RunFailureAnalyzer.Analyze(session, forPipeline, _clock.GetUtcNow().UtcDateTime);
        return new RunFailureReport(analysis is not null, analysis);
    }
}

/// <summary>GET .../failure-analysis body: always an object, so a run without failures is a plain 200.</summary>
public sealed record RunFailureReport(bool HasFailures, RunFailureAnalysis? Analysis);
