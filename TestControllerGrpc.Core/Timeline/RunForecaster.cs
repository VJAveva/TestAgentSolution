using TestControllerGrpc.Models;

namespace TestControllerGrpc.Core.Timeline;

// Strings on the wire whatever the host's JSON options: the web tier forwards the controller's body unchanged.
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<StepState>))]
public enum StepState { Waiting, Running, Done, Failed, Skipped, NotRun }

/// <summary>What actually happened to one occurrence of a step. <see cref="EndedUtc"/> null = still running.</summary>
public sealed record StepActual(DateTime StartedUtc, DateTime? EndedUtc, bool Failed);

public sealed record ForecastInput
{
    /// <summary>The run's snapshot nodes, Refs NOT expanded (a Ref's RunWhen lives on the Ref).</summary>
    public required IReadOnlyList<IActionNode> Nodes { get; init; }
    public IReadOnlyDictionary<string, TemplateConfig> Templates { get; init; } =
        new Dictionary<string, TemplateConfig>(StringComparer.OrdinalIgnoreCase);
    /// <summary>Raw AgentName -> machine name, the same way the executor resolves it.</summary>
    public Func<string?, string> ResolveAgent { get; init; } = DefaultAgent;
    /// <summary>Patches in this run; drives RunWhen="EachPatch" / "AnyPatch".</summary>
    public int PatchCount { get; init; }
    /// <summary>Actual state of (NodeId, occurrence of that NodeId in the run, 1-based), or null if it never started.</summary>
    public Func<string, int, StepActual?> Actual { get; init; } = (_, _) => null;
    public required DurationEstimator Estimator { get; init; }
    public required DateTime RunStartUtc { get; init; }
    public required DateTime NowUtc { get; init; }
    /// <summary>A finished run forecasts nothing: steps that never started are NotRun, not Waiting.</summary>
    public bool RunFinished { get; init; }

    public static string DefaultAgent(string? agent)
        => string.IsNullOrWhiteSpace(agent) ? ActionDurationSampler.ControllerAgent : agent;
}

/// <summary>One level of a step's plan position: which container, which child, and whether a failure there stops the later children.</summary>
public readonly record struct PlanSlot(int Container, int Index, bool Gates);

public sealed record StepForecast(
    string NodeId, int Occurrence, string Tag, string GroupPath, string Agent, bool IsReboot, int TimeoutSeconds,
    StepState State, DateTime? StartUtc, DateTime? EndUtc, DurationEstimate Estimate,
    /// <summary>No estimate: EndUtc is only "not before" (running) or the step's start (waiting).</summary>
    bool EndIsLowerBound)
{
    /// <summary>Where the step sits in the plan, outermost container first.</summary>
    public IReadOnlyList<PlanSlot> Lineage { get; init; } = [];

    /// <summary>
    /// True when this step only runs if <paramref name="earlier"/> succeeds: the first container where their
    /// positions differ is a stop-on-failure sequence and <paramref name="earlier"/> comes first in it.
    /// </summary>
    public bool WaitsOn(StepForecast earlier)
    {
        for (var i = 0; i < Math.Min(Lineage.Count, earlier.Lineage.Count); i++)
        {
            var (mine, theirs) = (Lineage[i], earlier.Lineage[i]);
            if (mine.Container != theirs.Container) return false;
            if (mine.Index != theirs.Index) return mine.Gates && theirs.Index < mine.Index;
        }
        return false;
    }

    /// <summary>Expected time left for a running step; 0 once it is over its expected time. Null without an estimate.</summary>
    public double? RemainingSeconds(DateTime nowUtc)
        => State != StepState.Running || StartUtc is null || Estimate.ExpectedSeconds is not { } expected
            ? null
            : Math.Max(expected - (nowUtc - StartUtc.Value).TotalSeconds, 0);

    /// <summary>How far past its expected time a step ran (or is running). Null when not over or no estimate.</summary>
    public double? OverBySeconds(DateTime nowUtc)
    {
        if (StartUtc is null || Estimate.ExpectedSeconds is not { } expected) return null;
        var end = State == StepState.Running ? nowUtc : EndUtc;
        if (end is null || State is StepState.Waiting or StepState.NotRun or StepState.Skipped) return null;
        var over = (end.Value - StartUtc.Value).TotalSeconds - expected;
        return over > 0 ? over : null;
    }
}

public sealed record RunForecast(
    IReadOnlyList<StepForecast> Steps,
    DateTime ExpectedFinishUtc,
    /// <summary>Some remaining step has no estimate: show "&gt;= time · N steps without estimate".</summary>
    bool FinishIsLowerBound,
    int StepsWithoutEstimate,
    double ProgressPercent);

/// <summary>
/// Walks a run's plan from its current state: sequential groups add up, parallel groups end with their longest
/// branch, skipped steps take no time, and a failure that stops a group stops the forecast for the rest of it.
/// Pure: everything comes in through <see cref="ForecastInput"/>, so it is deterministic under test.
/// </summary>
public static class RunForecaster
{
    public static RunForecast Forecast(ForecastInput input)
    {
        var walk = new Walk(input);
        var (end, _) = walk.Children(input.Nodes, ExecutionMode.Sequential, stopOnFailure: false, "", input.RunStartUtc, forced: null);

        var steps = walk.Steps;
        var finish = input.RunFinished
            ? steps.Where(s => s.EndUtc is not null).Select(s => s.EndUtc!.Value).DefaultIfEmpty(input.RunStartUtc).Max()
            : end;
        var unknown = steps.Count(s => s.EndIsLowerBound);

        return new RunForecast(steps, finish, !input.RunFinished && unknown > 0, unknown, Progress(steps));
    }

    /// <summary>Finished expected time over all expected time; by step count when nothing has an estimate.</summary>
    private static double Progress(IReadOnlyList<StepForecast> steps)
    {
        var counted = steps.Where(s => s.State is not (StepState.Skipped or StepState.NotRun)).ToList();
        if (counted.Count == 0) return 100;

        static bool Finished(StepForecast s) => s.State is StepState.Done or StepState.Failed;
        double Weight(StepForecast s) => s.Estimate.ExpectedSeconds
            ?? (Finished(s) && s.StartUtc is { } a && s.EndUtc is { } b ? (b - a).TotalSeconds : 0);

        var total = counted.Sum(Weight);
        if (total <= 0) return 100.0 * counted.Count(Finished) / counted.Count;
        return 100.0 * counted.Where(Finished).Sum(Weight) / total;
    }

    private sealed class Walk(ForecastInput input)
    {
        public List<StepForecast> Steps { get; } = [];
        private readonly Dictionary<string, int> _nodeOccurrence = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _stepOccurrence = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _visiting = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<PlanSlot> _lineage = [];
        private int _containers;

        /// <param name="forced">Skipped (skip flag / RunWhen) or NotRun (an earlier failure stopped the group) for the whole subtree.</param>
        /// <returns>When the children end, and whether a failure stopped the parent.</returns>
        public (DateTime End, bool Stopped) Children(
            IReadOnlyList<IActionNode> nodes, ExecutionMode mode, bool stopOnFailure, string groupPath, DateTime start, StepState? forced)
        {
            if (mode == ExecutionMode.Parallel)
            {
                var container = ++_containers;
                var end = start;
                var anyFailed = false;
                for (var i = 0; i < nodes.Count; i++)
                {
                    _lineage.Add(new PlanSlot(container, i, Gates: false));
                    var (e, ok) = Node(nodes[i], groupPath, start, forced, stopOnFailure);
                    _lineage.RemoveAt(_lineage.Count - 1);
                    if (e > end) end = e;
                    anyFailed |= !ok;
                }
                return (end, anyFailed && stopOnFailure);
            }

            var seq = ++_containers;
            var t = start;
            var stopped = false;
            for (var i = 0; i < nodes.Count; i++)
            {
                _lineage.Add(new PlanSlot(seq, i, Gates: stopOnFailure));
                var (e, ok) = Node(nodes[i], groupPath, t, forced ?? (stopped ? StepState.NotRun : null), stopOnFailure);
                _lineage.RemoveAt(_lineage.Count - 1);
                t = e;
                if (!ok && stopOnFailure) stopped = true;
            }
            return (t, stopped);
        }

        /// <returns>When the node ends, and whether it counts as succeeded for its parent.</returns>
        private (DateTime End, bool Ok) Node(IActionNode node, string groupPath, DateTime start, StepState? forced, bool stopOnFailure)
        {
            if (node is ISkippableNode { Skip: true }) forced ??= StepState.Skipped;
            switch (node)
            {
                case ActionConfig action:
                    return Action(action, groupPath, start, forced);

                case ActionGroupConfig group:
                {
                    var path = groupPath.Length == 0 ? group.Tag : groupPath + ActionExecutionResult.GroupSeparator + group.Tag;
                    var end = start;
                    var stopped = false;
                    var passes = Passes(group.RunWhen, ref forced);
                    for (var i = 0; i < passes; i++)
                    {
                        (end, var s) = Children(group.Children, group.ExecutionType, !group.FailAndContinue, path, end, forced);
                        stopped |= s;
                    }
                    return (end, !stopped || group.FailAndContinue);
                }

                case RefConfig reference:
                {
                    if (!input.Templates.TryGetValue(reference.TemplateID, out var template) || !_visiting.Add(reference.TemplateID))
                        return (start, true);
                    var end = start;
                    var stopped = false;
                    var passes = Passes(reference.RunWhen, ref forced);
                    // Inline semantics, the same as the executor: the parent's stop-on-failure rule covers the template's steps.
                    for (var i = 0; i < passes; i++)
                    {
                        (end, var s) = Children(template.Children, ExecutionMode.Sequential, stopOnFailure, groupPath, end, forced);
                        stopped |= s;
                    }
                    _visiting.Remove(reference.TemplateID);
                    return (end, !stopped);
                }

                default:
                    return (start, true);
            }
        }

        /// <summary>How many times a RunWhen node runs; a node that runs zero times still lists its steps as Skipped.</summary>
        private int Passes(string? runWhen, ref StepState? forced)
        {
            if (string.IsNullOrWhiteSpace(runWhen)) return 1;
            var passes = string.Equals(runWhen, RunWhenValues.EachPatch, StringComparison.OrdinalIgnoreCase) ? input.PatchCount
                : string.Equals(runWhen, RunWhenValues.AnyPatch, StringComparison.OrdinalIgnoreCase) ? Math.Min(input.PatchCount, 1)
                : 0;
            if (passes > 0) return passes;
            forced ??= StepState.Skipped;
            return 1;
        }

        private (DateTime End, bool Ok) Action(ActionConfig action, string groupPath, DateTime start, StepState? forced)
        {
            var nodeOcc = _nodeOccurrence[action.NodeId] = _nodeOccurrence.GetValueOrDefault(action.NodeId) + 1;
            var tag = action.ResolvedTag;
            var agent = input.ResolveAgent(action.AgentName);
            var stepKey = $"{groupPath}\u0001{tag}\u0001{agent}";
            var stepOcc = _stepOccurrence[stepKey] = _stepOccurrence.GetValueOrDefault(stepKey) + 1;

            var estimate = input.Estimator.Estimate(new StepKey(groupPath, tag, stepOcc, agent));
            if (!estimate.HasValue && action.IsReboot && input.Estimator.RebootSeconds(agent) is { } reboot)
                estimate = new DurationEstimate(reboot, 0, EstimateSource.RebootMedian);

            StepForecast Make(StepState state, DateTime? s, DateTime? e, bool lowerBound)
                => new(action.NodeId, nodeOcc, tag, groupPath, agent, action.IsReboot, action.Timeout, state, s, e, estimate, lowerBound)
                {
                    Lineage = [.. _lineage],
                };

            if (forced is { } state)
            {
                Steps.Add(Make(state, null, null, false));
                return (start, true);
            }

            if (input.Actual(action.NodeId, nodeOcc) is { } actual)
            {
                if (actual.EndedUtc is { } ended)
                {
                    Steps.Add(Make(actual.Failed ? StepState.Failed : StepState.Done, actual.StartedUtc, ended, false));
                    return (Later(start, ended), !actual.Failed || action.FailAndContinue);
                }

                // Running: ends at its expected end, or now if it is already over (or has no estimate).
                var expectedEnd = estimate.ExpectedSeconds is { } x ? actual.StartedUtc.AddSeconds(x) : input.NowUtc;
                var end = Later(expectedEnd, input.NowUtc);
                Steps.Add(Make(StepState.Running, actual.StartedUtc, end, !estimate.HasValue));
                return (Later(start, end), true);
            }

            if (input.RunFinished)
            {
                Steps.Add(Make(StepState.NotRun, null, null, false));
                return (start, true);
            }

            var forecastStart = Later(start, input.NowUtc);
            var forecastEnd = forecastStart.AddSeconds(estimate.ExpectedSeconds ?? 0);
            Steps.Add(Make(StepState.Waiting, forecastStart, forecastEnd, !estimate.HasValue));
            return (forecastEnd, true);
        }

        private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;
    }
}
