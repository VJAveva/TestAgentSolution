using System.Text.Json;
using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Timeline;

/// <summary>Timeline Part 2a: the run model both the WPF view and GET .../timeline serve.</summary>
public sealed class RunTimelineTests
{
    private static readonly DateTime Start = new(2026, 12, 3, 23, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = Start.AddMinutes(70);

    private static ActionConfig Remote(string tag, string agent) =>
        new() { Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = agent, Command = "cmd" };

    private static ActionDurationSample Sample(string tag, string agent, double seconds, string groupPath = "") =>
        new("old", "WARM", groupPath, tag, 1, agent, Start.AddDays(-1), seconds, 0, null);

    private static ActionExecutionResult Ran(ActionConfig node, string agent, DateTime started, double seconds,
        ActionOutcome outcome = ActionOutcome.Success, string groupPath = "") => new()
    {
        ActionTag = node.Tag, AgentName = agent, NodeId = node.NodeId, OriginalNode = node, GroupPath = groupPath,
        StartedUtc = started, Duration = TimeSpan.FromSeconds(seconds), Outcome = outcome,
        ExitCode = outcome == ActionOutcome.Success ? 0 : 1603,
        ErrorMessage = outcome == ActionOutcome.Success ? null : "Install failed",
    };

    private static ExecutionSession Session(List<IActionNode> nodes, SessionState state = SessionState.Running,
        Dictionary<string, string>? parameters = null) => new()
    {
        SessionId = "221cf3",
        WatchItemTag = "WARM",
        StartedUtc = Start,
        State = state,
        CompletedUtc = state == SessionState.Running ? null : Start.AddMinutes(60),
        SnapshotNodes = nodes,
        ResolvedParameters = parameters ?? new(),
    };

    /// <summary>Install on two agents in parallel, then RDI on warmgr, then mail from the controller.</summary>
    private sealed class WarmRun
    {
        public readonly ActionConfig InstallGr = Remote("Install build", "warmgr");
        public readonly ActionConfig InstallHist = Remote("Install build", "warmhist");
        public readonly ActionConfig Rdi = Remote("Execute RDI", "warmgr");
        public readonly ActionConfig Mail = new() { Tag = "Sending Email", Type = ActionType.SendMail };
        public readonly ExecutionSession Session;

        public WarmRun(SessionState state = SessionState.Running)
        {
            Session = Session([
                new ActionGroupConfig { Tag = "Install", ExecutionType = ExecutionMode.Parallel, FailAndContinue = true, Children = [InstallGr, InstallHist] },
                Rdi, Mail,
            ], state);
            Session.AddResult(Ran(InstallGr, "warmgr", Start.AddMinutes(10), 1200, groupPath: "Install"));
            Session.AddResult(Ran(InstallHist, "warmhist", Start.AddMinutes(10), 900, ActionOutcome.Failed, "Install"));
        }

        public void StartRdi(DateTime started)
        {
            var running = new ActionExecutionResult { ActionTag = Rdi.Tag, AgentName = "warmgr", NodeId = Rdi.NodeId, OriginalNode = Rdi, StartedUtc = started };
            Session.MarkRunning(running);
        }
    }

    private static readonly DurationEstimator History = new([
        Sample("Install build", "warmgr", 1260, "Install"), Sample("Execute RDI", "warmgr", 1440), Sample("Sending Email", "Controller", 30),
    ]);

    [Fact]
    public void Build_Should_ListControllerFirstThenOnlyTheAgentsInTheRun_When_TheRunIsLive()
    {
        var run = new WarmRun();

        var model = RunTimelineBuilder.Build(run.Session, History, Now, otherAgents: ["jvgr1", "WARMGR"]);

        Assert.Equal(["Controller", "warmgr", "warmhist", "jvgr1"], model.Rows.Select(r => r.Agent));
        Assert.Equal([true, true, true, false], model.Rows.Select(r => r.InRun));
        Assert.DoesNotContain(model.Rows, r => string.IsNullOrWhiteSpace(r.Agent));
    }

    [Fact]
    public void Build_Should_PutTheControllerRowFirst_When_AnAgentSortsBeforeIt()
    {
        var session = Session([Remote("Prep", "agentA"), new ActionConfig { Tag = "Mail", Type = ActionType.SendMail }]);

        var rows = RunTimelineBuilder.Build(session, History, Now).Rows;

        Assert.Equal(["Controller", "agentA"], rows.Select(r => r.Agent));
    }

    [Fact]
    public void Build_Should_ShowTheRunningStepWithItsEstimateAndLastOutput_When_AStepIsRunning()
    {
        var run = new WarmRun();
        run.StartRdi(Now.AddMinutes(-8));
        run.Session.NoteOutput("warmgr", Now.AddSeconds(-12));

        var model = RunTimelineBuilder.Build(run.Session, History, Now);

        var rdi = model.Bars.Single(b => b.Step == "Execute RDI");
        Assert.Equal(StepState.Running, rdi.Kind);
        Assert.Equal(1440, rdi.ExpectedSeconds);
        Assert.Equal(Now.AddMinutes(16), rdi.EndUtc);
        Assert.Equal(Now.AddSeconds(-12), rdi.LastOutputUtc);
        var row = model.Rows.Single(r => r.Agent == "warmgr");
        Assert.Equal((RowState.Running, rdi.Id), (row.State, row.FocusBarId));
    }

    [Fact]
    public void Build_Should_ForecastTheMailAfterRdi_When_TheControllerIsWaiting()
    {
        var run = new WarmRun();
        run.StartRdi(Now.AddMinutes(-8));

        var model = RunTimelineBuilder.Build(run.Session, History, Now);

        var mail = model.Bars.Single(b => b.Step == "Sending Email");
        Assert.Equal((StepState.Waiting, Now.AddMinutes(16)), (mail.Kind, mail.StartUtc));
        Assert.Equal(Now.AddMinutes(16).AddSeconds(30), model.Header.ExpectedFinishUtc);
        Assert.False(model.Header.FinishIsLowerBound);
        Assert.Equal(RowState.Waiting, model.Rows.Single(r => r.IsController).State);
    }

    [Fact]
    public void Build_Should_CarryExitCodeReasonAndRowFailure_When_AStepFailed()
    {
        var model = RunTimelineBuilder.Build(new WarmRun().Session, History, Now);

        var failed = model.Bars.Single(b => b.Agent == "warmhist");
        Assert.Equal((StepState.Failed, 1603, "Install failed"), (failed.Kind, failed.ExitCode, failed.Reason));
        Assert.Equal(RowState.Failed, model.Rows.Single(r => r.Agent == "warmhist").State);
        Assert.Equal((2, 4, 1), (model.Header.StepsDone, model.Header.StepsTotal, model.Header.Failed));
    }

    [Fact]
    public void Header_Should_SplitTheProgressBarIntoShares_When_StepsAreInEveryState()
    {
        var run = new WarmRun();
        run.StartRdi(Now.AddMinutes(-8));

        var split = RunTimelineBuilder.Build(run.Session, History, Now).Header.Split;

        Assert.Equal(100, split.Done + split.Failed + split.Running + split.Waiting, precision: 1);
        Assert.True(split.Done > 0 && split.Failed > 0 && split.Running > 0 && split.Waiting > 0);
    }

    [Fact]
    public void Build_Should_ReportNoEstimateAndALowerBound_When_AStepHasNoHistory()
    {
        var run = new WarmRun();
        run.StartRdi(Now.AddMinutes(-8));

        var model = RunTimelineBuilder.Build(run.Session, new DurationEstimator([]), Now);

        Assert.True(model.Header.FinishIsLowerBound);
        Assert.Equal(EstimateSource.None, model.Bars.Single(b => b.Step == "Execute RDI").EstimateSource);
        Assert.True(model.EstimatesAvailable);
    }

    [Fact]
    public void Build_Should_SayEstimatesUnavailable_When_TheHostKeepsNoHistory()
    {
        var model = RunTimelineBuilder.Build(new WarmRun().Session, DurationEstimator.Unavailable, Now);

        Assert.False(model.EstimatesAvailable);
        Assert.All(model.Bars, b => Assert.Equal(EstimateSource.Unavailable, b.EstimateSource));
    }

    [Fact]
    public void Build_Should_ShowTheActualFinishAndNotRunSteps_When_TheRunIsOver()
    {
        var model = RunTimelineBuilder.Build(new WarmRun(SessionState.PartialFailure).Session, History, Now);

        Assert.Equal(Start.AddMinutes(60), model.Header.FinishedUtc);
        Assert.Equal(Start.AddMinutes(60), model.Header.ExpectedFinishUtc);
        Assert.False(model.Header.IsRunning);
        Assert.Equal(StepState.NotRun, model.Bars.Single(b => b.Step == "Execute RDI").Kind);
    }

    [Fact]
    public void Build_Should_EndAStepFailedAtTheRunsEnd_When_TheRunWasCancelledMidStep()
    {
        var run = new WarmRun(SessionState.Failed);
        run.StartRdi(Start.AddMinutes(45));

        var rdi = RunTimelineBuilder.Build(run.Session, History, Now).Bars.Single(b => b.Step == "Execute RDI");

        Assert.Equal((StepState.Failed, Start.AddMinutes(60)), (rdi.Kind, rdi.EndUtc));
    }

    [Fact]
    public void Build_Should_NameTheMachineForAWaitingStep_When_ItsAgentIsAToken()
    {
        var first = Remote("Prep", "[_Agent1]");
        var second = Remote("Install", "[_Agent1]");
        var third = Remote("Tests", "[_Agent2]");
        var session = Session([first, second, third], parameters: new() { ["_Agent2"] = "warmbak" });
        session.AddResult(Ran(first, "warmgr", Start, 60));

        var bars = RunTimelineBuilder.Build(session, History, Now).Bars;

        Assert.Equal(["warmgr", "warmgr", "warmbak"], bars.Select(b => b.Agent));
    }

    [Fact]
    public void Build_Should_ShowWhatRan_When_TheRunWasRestoredWithoutItsPlan()
    {
        var install = Remote("Install build", "warmgr");
        var session = Session([], SessionState.Completed);
        session.AddResult(Ran(install, "warmgr", Start, 1200));

        var model = RunTimelineBuilder.Build(session, History, Now);

        var bar = Assert.Single(model.Bars);
        Assert.Equal((StepState.Done, Start, Start.AddSeconds(1200)), (bar.Kind, bar.StartUtc, bar.EndUtc));
        Assert.Equal(["warmgr"], model.Rows.Select(r => r.Agent));
    }

    [Fact]
    public void Model_Should_SerializeStatesAsText_When_SentOverRest()
    {
        var run = new WarmRun();
        run.StartRdi(Now.AddMinutes(-8));

        var json = JsonSerializer.Serialize(RunTimelineBuilder.Build(run.Session, History, Now));

        Assert.Contains("\"Kind\":\"Running\"", json);
        Assert.Contains("\"State\":\"Waiting\"", json);
        Assert.Contains("\"EstimateSource\":\"SameAgent\"", json);
    }

    [Fact]
    public void SessionManager_Should_TrackARunningStepUntilItsResultArrives_When_AStepStartsAndEnds()
    {
        var sessions = new ExecutionSessionManager();
        var session = sessions.BeginSession("WARM", "Renamed", new(), [], "s1");
        var result = new ActionExecutionResult { ActionTag = "Install", StartedUtc = Start };

        sessions.BeginAction("s1", result);
        var whileRunning = session.RunningActions.Count;
        sessions.RecordResult("s1", result);

        Assert.Equal(1, whileRunning);
        Assert.Empty(session.RunningActions);
        Assert.Single(session.ActionResults);
    }

    [Fact]
    public void ListRuns_Should_PutRunningRunsFirst_When_HistoryIsNewer()
    {
        var sessions = new ExecutionSessionManager();
        sessions.BeginSession("Old-but-running", "Renamed", new(), [], "running");
        sessions.BeginSession("Finished", "Renamed", new(), [], "done");
        sessions.CompleteSession("done");

        var runs = RunTimelineBuilder.ListRuns(sessions, DateTime.UtcNow);

        Assert.Equal(["running", "done"], runs.Select(r => r.SessionId));
        Assert.True(runs[0].IsRunning);
        Assert.Equal("Succeeded", runs[1].Status);
    }

    [Fact]
    public void ListRuns_Should_ReturnAtMost20_When_MoreRunsExist()
    {
        var sessions = new ExecutionSessionManager();
        for (var i = 0; i < 25; i++)
        {
            sessions.BeginSession("P", "Renamed", new(), [], $"s{i}");
            sessions.CompleteSession($"s{i}");
        }

        Assert.Equal(RunTimelineBuilder.PickerSize, RunTimelineBuilder.ListRuns(sessions, DateTime.UtcNow).Count);
    }
}
