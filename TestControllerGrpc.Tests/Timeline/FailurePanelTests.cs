using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels;
using TestControllerGrpc.ViewModels.Execution;

namespace TestControllerGrpc.Tests.Timeline;

/// <summary>WPF: the failure panel on a run card, the chip markers and the run history verdict.</summary>
public sealed class FailurePanelTests
{
    private static readonly DateTime Start = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    private static ActionConfig Remote(string tag, string agent) =>
        new() { Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = agent, Command = "cmd" };

    /// <summary>Install fails on jvgr1, so Smoke (same stop-on-failure sequence) never runs; jvhist's Prep succeeded.</summary>
    private static (ExecutionSession Session, SessionCardVM Card) FailedRun()
    {
        var install = Remote("Install build", "jvgr1");
        var smoke = Remote("Smoke", "jvgr1");
        var prep = Remote("Prep", "jvhist");
        var session = new ExecutionSession
        {
            SessionId = "s1", WatchItemTag = "Five Nodes", StartedUtc = Start, State = SessionState.Failed,
            CompletedUtc = Start.AddMinutes(30),
            SnapshotNodes =
            [
                prep,
                new ActionGroupConfig { Tag = "Stages", ExecutionType = ExecutionMode.Sequential, Children = [install, smoke] },
            ],
        };
        session.AddResult(new ActionExecutionResult
        {
            ActionTag = prep.Tag, AgentName = "jvhist", NodeId = prep.NodeId, OriginalNode = prep,
            StartedUtc = Start, Duration = TimeSpan.FromMinutes(1), Outcome = ActionOutcome.Success,
        });
        session.AddResult(new ActionExecutionResult
        {
            ActionTag = install.Tag, AgentName = "jvgr1", NodeId = install.NodeId, OriginalNode = install,
            StartedUtc = Start.AddMinutes(1), Duration = TimeSpan.FromMinutes(9), Outcome = ActionOutcome.Failed,
            ExitCode = 1603, ErrorMessage = "[FAIL] msiexec returned 1603",
        });

        var card = new SessionCardVM { SessionId = "s1", WatchItemTag = "Five Nodes", Status = "Failed" };
        var gr = card.GetOrCreateAgent("jvgr1");
        gr.UpdateAction(tag: "Install build", actionType: "", command: "cmd", status: "Failed");
        gr.UpdateAction(tag: "Smoke", actionType: "", command: "cmd", status: "Pending");
        card.GetOrCreateAgent("jvhist").UpdateAction(tag: "Prep", actionType: "", command: "cmd", status: "Success");
        return (session, card);
    }

    private static ExecutionDashboardVM Vm() => ExecutionDashboardVM.CreateForFeed(System.Windows.Threading.Dispatcher.CurrentDispatcher);

    [Fact]
    public async Task UpdateFailure_Should_ShowTheRootCauseAndVerdict_When_TheRunFailed()
    {
        var (session, card) = FailedRun();

        await Vm().UpdateFailureAsync(card, session);

        var panel = Assert.IsType<FailurePanelVM>(card.Failure);
        Assert.Equal("Install build failed on jvgr1 (exit 1603). 1 step did not run as a result.", panel.Verdict);
        var root = Assert.Single(panel.RootCauses);
        Assert.Equal(("Install build on jvgr1", "[FAIL] msiexec returned 1603"), (root.Label, root.ErrorText));
        Assert.Equal("1 step did not run because of this", root.ConsequenceSummary);
        Assert.False(root.IsExpanded);
        Assert.Equal("Time lost: the run went on for 20m after the first root cause.", panel.TimeLostText);
    }

    [Fact]
    public async Task UpdateFailure_Should_MarkTheRootChipAndDimItsConsequences_When_TheRunFailed()
    {
        var (session, card) = FailedRun();

        await Vm().UpdateFailureAsync(card, session);

        var chips = card.Agents.SelectMany(a => a.Actions).ToDictionary(p => p.Tag);
        Assert.Equal("Root", chips["Install build"].CauseRole);
        Assert.Equal(("Consequence", "Consequence of: Install build on jvgr1"), (chips["Smoke"].CauseRole, chips["Smoke"].CauseText));
        Assert.Contains("Consequence of: Install build on jvgr1", chips["Smoke"].Tooltip);
        Assert.Equal("", chips["Prep"].CauseRole);
    }

    [Fact]
    public async Task UpdateFailure_Should_ShowNoPanel_When_NothingFailed()
    {
        var (session, card) = FailedRun();
        var clean = new ExecutionSession { SessionId = "s2", WatchItemTag = "P", StartedUtc = Start, State = SessionState.Completed };

        await Vm().UpdateFailureAsync(card, clean);

        Assert.Null(card.Failure);
        Assert.NotNull(session);
    }

    [Fact]
    public void HistoryRow_Should_ShowTheVerdictInItsTooltip_When_TheRunFailed()
    {
        var row = new HistorySessionItem { State = SessionState.Failed, Verdict = "Install build failed on jvgr1 (exit 1603)." };

        Assert.Equal("Failed: Install build failed on jvgr1 (exit 1603).", row.RowTooltip);
    }
}
