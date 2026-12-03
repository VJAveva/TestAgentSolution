using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Timeline;

/// <summary>"Why did this run fail?": root causes, their consequences and the one-line verdict.</summary>
public sealed class RunFailureAnalysisTests
{
    private static readonly DateTime Start = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    private static ActionConfig Remote(string tag, string agent) =>
        new() { Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = agent, Command = "cmd" };

    private static ActionExecutionResult Ran(ActionConfig node, int startMin, int minutes, bool failed = false, string? error = null) => new()
    {
        ActionTag = node.Tag, AgentName = node.AgentName, NodeId = node.NodeId, OriginalNode = node,
        StartedUtc = Start.AddMinutes(startMin), Duration = TimeSpan.FromMinutes(minutes),
        Outcome = failed ? ActionOutcome.Failed : ActionOutcome.Success,
        ExitCode = failed ? 1603 : 0, ErrorMessage = failed ? error ?? "Install failed" : null,
    };

    private static ExecutionSession Session(IEnumerable<IActionNode> nodes, int finishedMin = 60) => new()
    {
        SessionId = "s1", WatchItemTag = "Five Nodes", StartedUtc = Start, State = SessionState.Failed,
        CompletedUtc = Start.AddMinutes(finishedMin), SnapshotNodes = [.. nodes],
    };

    private static RunFailureAnalysis Analyze(ExecutionSession s) =>
        RunFailureAnalyzer.Analyze(s, DurationEstimator.Unavailable, Start.AddHours(2))!;

    /// <summary>Stages stop on first failure: install on two nodes in parallel, then smoke on both.</summary>
    private sealed class Stages
    {
        public readonly ActionConfig Prep = Remote("Prep", "jvgr1");
        public readonly ActionConfig InstallGr = Remote("Install build", "jvgr1");
        public readonly ActionConfig InstallHist = Remote("Install build", "jvhist");
        public readonly ActionConfig SmokeGr = Remote("Smoke", "jvgr1");
        public readonly ActionConfig SmokeHist = Remote("Smoke", "jvhist");
        public readonly ExecutionSession Session;

        public Stages(bool histFails, bool stopOnFailure = true)
        {
            Session = Session([
                new ActionGroupConfig
                {
                    Tag = "Run stages", ExecutionType = ExecutionMode.Sequential, FailAndContinue = !stopOnFailure,
                    Children =
                    [
                        Prep,
                        new ActionGroupConfig { Tag = "Install", ExecutionType = ExecutionMode.Parallel, Children = [InstallGr, InstallHist] },
                        new ActionGroupConfig { Tag = "Smoke", ExecutionType = ExecutionMode.Parallel, Children = [SmokeGr, SmokeHist] },
                    ],
                },
            ]);
            Session.AddResult(Ran(Prep, 0, 5));
            Session.AddResult(Ran(InstallGr, 5, 10, failed: true));
            Session.AddResult(Ran(InstallHist, 6, 11, failed: histFails));
            if (!stopOnFailure)
            {
                Session.AddResult(Ran(SmokeGr, 17, 3, failed: true, error: "Smoke failed: product not installed"));
                Session.AddResult(Ran(SmokeHist, 17, 3));
            }
        }
    }

    [Fact]
    public void Analyze_Should_MakeTheEarliestFailureTheRootCause_When_LaterStepsDidNotRun()
    {
        var run = new Stages(histFails: false);

        var a = Analyze(run.Session);

        var root = Assert.Single(a.RootCauses);
        Assert.Equal(("Install build", "jvgr1"), (root.Step.Step, root.Step.Agent));
        Assert.Equal(1603, root.Step.ExitCode);
        Assert.Equal(["Smoke", "Smoke"], root.Consequences.Select(c => c.Step));
        Assert.All(root.Consequences, c => Assert.Equal((StepState.NotRun, ConsequenceLink.WaitsOn), (c.Kind, c.Link)));
    }

    [Fact]
    public void Analyze_Should_ListIndependentFailuresAsSeparateRootCauses_When_ParallelStepsBothFail()
    {
        var run = new Stages(histFails: true);

        var a = Analyze(run.Session);

        Assert.Equal(["jvgr1", "jvhist"], a.RootCauses.Select(r => r.Step.Agent));
        Assert.Equal("Install build failed on jvgr1 and jvhist (exit 1603). 2 steps did not run as a result.", a.Verdict);
    }

    [Fact]
    public void Analyze_Should_LinkALaterFailureToItsCause_When_ItRanOnTheSameAgentAfterIt()
    {
        var run = new Stages(histFails: false, stopOnFailure: false);

        var a = Analyze(run.Session);

        var root = Assert.Single(a.RootCauses);
        var smoke = Assert.Single(root.Consequences);
        Assert.Equal(("Smoke", "jvgr1", StepState.Failed, ConsequenceLink.SameAgent), (smoke.Step, smoke.Agent, smoke.Kind, smoke.Link));
        Assert.Equal("Install build failed on jvgr1 (exit 1603). 1 later step failed as a result.", a.Verdict);
    }

    [Fact]
    public void Analyze_Should_ReportTimeLost_When_TheRunWentOnAfterTheRootCause()
    {
        var a = Analyze(new Stages(histFails: false).Session);

        Assert.Equal(45 * 60, a.TimeLostSeconds); // Install on jvgr1 ended at 0:15, the run at 1:00
    }

    [Fact]
    public void Analyze_Should_ReturnNull_When_NothingFailed()
    {
        var prep = Remote("Prep", "jvgr1");
        var session = Session([prep]);
        session.AddResult(Ran(prep, 0, 5));

        Assert.Null(RunFailureAnalyzer.Analyze(session, DurationEstimator.Unavailable, Start.AddHours(1)));
    }

    [Fact]
    public void Analyze_Should_ShowTheStepsErrorLinesRedacted_When_TheLogStillHasThem()
    {
        var run = new Stages(histFails: false);
        var t = Start.AddMinutes(14);
        run.Session.AddLogEntry(new PipelineLogEntry(t, "Output", "Copying files...", AgentName: "jvgr1"));
        run.Session.AddLogEntry(new PipelineLogEntry(t, "Output", "[FAIL] msiexec returned 1603", AgentName: "jvgr1"));
        run.Session.AddLogEntry(new PipelineLogEntry(t, "Output", "error: login failed password=Hunter2!", AgentName: "jvgr1"));
        run.Session.AddLogEntry(new PipelineLogEntry(t, "Output", "[FAIL] other agent", AgentName: "jvhist"));

        var lines = Analyze(run.Session).RootCauses[0].Step.ErrorLines;

        Assert.Equal(2, lines.Count);
        Assert.Equal("[FAIL] msiexec returned 1603", lines[0]);
        Assert.DoesNotContain("Hunter2", lines[1]);
    }

    [Fact]
    public void Analyze_Should_FallBackToTheRecordedError_When_TheLogIsGone()
    {
        var lines = Analyze(new Stages(histFails: false).Session).RootCauses[0].Step.ErrorLines;

        Assert.Equal(["Install failed"], lines);
    }

    [Fact]
    public void Mail_Should_PutTheVerdictAboveTheBody_When_AStepFailed()
    {
        var run = new Stages(histFails: true);

        var mail = RunFailureMail.Prepend("Nightly results attached.", isHtml: false, run.Session, Start.AddHours(2));

        var lines = mail.Split(Environment.NewLine);
        Assert.Equal("WHY DID THIS RUN FAIL?", lines[0]);
        Assert.Equal("Install build failed on jvgr1 and jvhist (exit 1603). 2 steps did not run as a result.", lines[1]);
        Assert.Contains("Root cause: Install build on jvgr1 - exit 1603", mail);
        Assert.EndsWith("Nightly results attached.", mail);
    }

    [Fact]
    public void Mail_Should_InsertAnEncodedBlockAfterTheBodyTag_When_TheMailIsHtml()
    {
        var run = new Stages(histFails: false);
        run.Session.AddLogEntry(new PipelineLogEntry(Start.AddMinutes(14), "Output", "[FAIL] <setup> returned 1603", AgentName: "jvgr1"));

        var mail = RunFailureMail.Prepend("<html><body class='x'><h1>Report</h1></body></html>", isHtml: true, run.Session, Start.AddHours(2));

        Assert.StartsWith("<html><body class='x'><div", mail);
        Assert.Contains("Install build failed on jvgr1 (exit 1603).", mail);
        Assert.Contains("[FAIL] &lt;setup&gt; returned 1603", mail);
        Assert.True(mail.IndexOf("ROOT CAUSE", StringComparison.Ordinal) < mail.IndexOf("<h1>Report", StringComparison.Ordinal));
    }

    [Fact]
    public void Mail_Should_LeaveTheBodyAlone_When_NothingFailed()
    {
        var prep = Remote("Prep", "jvgr1");
        var session = Session([prep]);
        session.AddResult(Ran(prep, 0, 5));
        const string body = "All good.";

        Assert.Same(body, RunFailureMail.Prepend(body, isHtml: false, session, Start.AddHours(1)));
    }

    [Fact]
    public void CompleteSession_Should_SaveTheVerdictWithTheRun_When_StepsFailed()
    {
        var sessions = new ExecutionSessionManager();
        var install = Remote("Install build", "jvgr1");
        var smoke = Remote("Smoke", "jvgr1");
        var session = sessions.BeginSession("Five", "Renamed", new(), [install, smoke], "v1");
        session.AddResult(Ran(install, 0, 5, failed: true));
        session.MarkStoppedByFailure();

        sessions.CompleteSession("v1");

        Assert.Equal(SessionState.Failed, session.State);
        Assert.StartsWith("Install build failed on jvgr1 (exit 1603).", session.FailureVerdict);
    }
}
