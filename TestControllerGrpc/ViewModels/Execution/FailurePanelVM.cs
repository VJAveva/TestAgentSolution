using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TestControllerGrpc.Core.Timeline;

namespace TestControllerGrpc.ViewModels.Execution;

/// <summary>"Why did this run fail?" at the top of a failed run's card.</summary>
public sealed partial class FailurePanelVM : ObservableObject
{
    public required string SessionId { get; init; }
    public required string Verdict { get; init; }
    public string TimeLostText { get; init; } = "";
    public bool HasTimeLost => TimeLostText.Length > 0;
    public ObservableCollection<RootCauseVM> RootCauses { get; } = [];

    public static FailurePanelVM From(RunFailureAnalysis a)
    {
        var panel = new FailurePanelVM
        {
            SessionId = a.SessionId,
            Verdict = a.Verdict,
            TimeLostText = a.TimeLostSeconds is > 0 and var lost
                ? $"Time lost: the run went on for {TimelineLayout.Duration(lost)} after the first root cause."
                : "",
        };
        foreach (var r in a.RootCauses) panel.RootCauses.Add(RootCauseVM.From(a.SessionId, r));
        return panel;
    }

    /// <summary>Marks the card's chips: root causes get a marker, consequences are dimmed and name their cause.</summary>
    public static void MarkChips(SessionCardVM card, RunFailureAnalysis? a)
    {
        var roles = new Dictionary<(string Agent, string Step), (string Role, string Text)>(AgentStepComparer.Instance);
        foreach (var r in a?.RootCauses ?? [])
        {
            roles[(r.Step.Agent, r.Step.Step)] = ("Root", "Root cause of this run's failure");
            foreach (var c in r.Consequences)
                roles.TryAdd((c.Agent, c.Step), ("Consequence", $"Consequence of: {r.Step.Label}"));
        }

        foreach (var agent in card.Agents)
            foreach (var pill in agent.Actions)
            {
                var (role, text) = roles.GetValueOrDefault((AgentOf(agent.AgentName), pill.Tag), ("", ""));
                pill.CauseRole = role;
                pill.CauseText = text;
            }
    }

    /// <summary>Dashboard rows show controller steps under an empty or "Controller" name; the analysis always says Controller.</summary>
    private static string AgentOf(string rowName)
        => string.IsNullOrWhiteSpace(rowName) ? ActionDurationSampler.ControllerAgent : rowName;

    private sealed class AgentStepComparer : IEqualityComparer<(string Agent, string Step)>
    {
        public static readonly AgentStepComparer Instance = new();
        public bool Equals((string Agent, string Step) x, (string Agent, string Step) y)
            => string.Equals(x.Agent, y.Agent, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Step, y.Step, StringComparison.Ordinal);
        public int GetHashCode((string Agent, string Step) k)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Agent), StringComparer.Ordinal.GetHashCode(k.Step));
    }
}

public sealed partial class RootCauseVM : ObservableObject
{
    public required string SessionId { get; init; }
    public required string Agent { get; init; }
    public required string Label { get; init; }
    public string OpenLogName => $"Open the log of {Label}";
    public string Facts { get; init; } = "";
    public string Reason { get; init; } = "";
    public string NextAction { get; init; } = "";
    public bool HasNextAction => NextAction.Length > 0;
    public string SummaryPath { get; init; } = "";
    public bool HasSummary => SummaryPath.Length > 0;
    public string ErrorText { get; init; } = "";
    public bool HasErrorText => ErrorText.Length > 0;
    public string ConsequenceSummary { get; init; } = "";
    public bool HasConsequences => Consequences.Count > 0;
    public IReadOnlyList<string> Consequences { get; init; } = [];

    /// <summary>Collapsed by default: the root cause is what matters, the list is for checking.</summary>
    [ObservableProperty] private bool _isExpanded;

    public static RootCauseVM From(string sessionId, RootCause r)
    {
        var s = r.Step;
        var facts = new List<string>();
        if (s.StartedUtc is { } at) facts.Add($"started {TimelineLayout.Local(at)}");
        if (s.DurationSeconds is { } took)
            facts.Add(s.ExpectedSeconds is { } exp
                ? $"took {TimelineLayout.Duration(took)} (expected {TimelineLayout.Approx(exp)})"
                : $"took {TimelineLayout.Duration(took)}");
        if (s.ExitCode is { } code) facts.Add($"exit {code}");

        return new RootCauseVM
        {
            SessionId = sessionId,
            Agent = s.Agent,
            Label = s.Label,
            Facts = string.Join(" \u00b7 ", facts),
            Reason = s.Reason,
            NextAction = s.NextAction.Length > 0 ? "Next: " + s.NextAction : "",
            SummaryPath = s.SummaryPath ?? "",
            ErrorText = string.Join(Environment.NewLine, s.ErrorLines),
            ConsequenceSummary = Summary(r),
            Consequences = r.Consequences
                .Select(c => $"{c.Step} on {c.Agent} \u2014 {(c.Kind == StepState.NotRun ? "did not run" : "failed")}")
                .ToList(),
        };
    }

    private static string Summary(RootCause r) => (r.FailedCount, r.NotRunCount) switch
    {
        (0, 0) => "",
        (var f, 0) => $"{f} more failure{(f == 1 ? "" : "s")} caused by this",
        (0, var n) => $"{n} step{(n == 1 ? "" : "s")} did not run because of this",
        var (f, n) => $"{f} more failure{(f == 1 ? "" : "s")} and {n} step{(n == 1 ? "" : "s")} not run, caused by this",
    };
}
