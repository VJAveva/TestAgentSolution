using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Timeline;

/// <summary>Plain reasons for failed steps: the RESULT line first, then known patterns, exit code, last [FAIL] line.</summary>
public sealed class PlainReasonTests
{
    private static readonly DateTime Start = new(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc);
    private const string Ctrl = "jvgr22";

    private static TimelineBar Bar(string step, string agent, string? reason = null, int? exit = 1, int timeout = 4500, double? expected = null) => new(
        "b1", "n1", 0, agent, step, "Sanity - Install build", StepState.Failed, Start, Start.AddMinutes(30), expected, 0,
        EstimateSource.None, false, timeout, exit, reason, false, null, null, null);

    [Fact]
    public void Parse_Should_ReadEveryField_When_GivenTheScriptsResultLine()
    {
        var r = InstallResultLine.TryParse(
            "RESULT status=TimedOut machine=jvhist build=OAK_SP2023R2SP2_20261204.1 components=38/38 setup=3010 configurator=Skipped duration=00:30:10 exit=2 reason=\"Time limit of 30 min reached; last component: AVEVA Help\" log=\"C:\\InstallLogs\\Install-Build_1.log\"");

        Assert.NotNull(r);
        Assert.Equal(("TimedOut", "jvhist", "OAK_SP2023R2SP2_20261204.1", "38/38", "3010", 2), (r!.Status, r.Machine, r.Build, r.Components, r.Setup, r.ExitCode));
        Assert.Equal("Time limit of 30 min reached; last component: AVEVA Help", r.Reason);
        Assert.Equal(@"C:\InstallLogs\Install-Build_1.log", r.Log);
        Assert.True(r.SetupSucceeded);
    }

    [Fact]
    public void Explain_Should_SayInstalledOk_When_TheWatcherTimedOutButSetupReturned3010()
    {
        var output = new[] { "[FAIL] Install did not finish within the limits",
            "RESULT status=TimedOut machine=jvhist build=OAK_1 components=38/38 setup=3010 configurator=Skipped duration=00:30:10 exit=2 reason=\"Time limit of 30 min reached\" log=\"-\"" };

        var p = StepFailureReasons.Explain(Bar("Install build on jvhist", "jvhist", exit: 2), output, Ctrl);

        Assert.Equal(ReasonKind.InstalledOk, p.Kind);
        Assert.True(p.IsWarning);
        Assert.StartsWith("Installed OK on jvhist (Setup.exe returned 3010)", p.Text);
        Assert.Contains("Raise the install time limit", p.NextAction);
        Assert.Equal(@"\\jvgr22\c$\TestResults\OAK_1\Install\jvhist\InstallSummary_jvhist_OAK_1.html", p.SummaryPath);
    }

    [Fact]
    public void Explain_Should_SayInstalledAndSetupStillFinishing_When_TheScriptReportsInstalledSetupStillRunning()
    {
        // 5 Dec, warmgr: 38/38 installed, Setup.exe still running at the total limit.
        var output = new[] { "RESULT status=InstalledSetupStillRunning machine=warmgr build=OAK_1 components=38/38 setup=- configurator=Skipped duration=00:50:00 exit=5 reason=\"38/38 installed, Setup still finishing at 50 min\" log=\"-\"" };

        var p = StepFailureReasons.Explain(Bar("Install build on warmgr", "warmgr", exit: 5), output, Ctrl);

        Assert.Equal(ReasonKind.InstallTimedOut, p.Kind);
        Assert.Equal("Build installed on warmgr (38/38 installed, Setup still finishing at 50 min); the run stopped so nothing disturbs Setup.exe.", p.Text);
        Assert.StartsWith("Check Setup.exe has exited on warmgr", p.NextAction);
        Assert.Equal(@"\\jvgr22\c$\TestResults\OAK_1\Install\warmgr\InstallSummary_warmgr_OAK_1.html", p.SummaryPath);
    }

    [Fact]
    public void Explain_Should_SayInstalledOk_When_AnOldScriptLoggedSetupSuccessThenFailed()
    {
        // 4 Dec, jvhist: 38/38 installed, Setup.exe 3010, the 30-min watcher still reported failure.
        var output = new[] { "Setup.exe final return code: 3010 (SUCCESS - reboot required)", "[FAIL] BUILD INSTALLATION HAD FAILURES" };

        var p = StepFailureReasons.Explain(Bar("Install build on jvhist", "jvhist"), output, Ctrl);

        Assert.Equal(ReasonKind.InstalledOk, p.Kind);
    }

    [Fact]
    public void Explain_Should_NameTheStepTimeoutInPlainWords_When_TheGrpcCallWasCancelled()
    {
        var bar = Bar("Run Prepare-Agent on jvhist", "jvhist",
            reason: "[jvhist] gRPC call cancelled after 00:15:00: cmd /c C:\\TestAgentService\\Prepare-Agent.bat jvgr22 TestSetup\\Common",
            exit: -1, timeout: 900, expected: 180);

        var p = StepFailureReasons.Explain(bar, [], Ctrl);

        Assert.Equal(ReasonKind.StepTimeout, p.Kind);
        Assert.Equal("'Run Prepare-Agent on jvhist' took longer than its 15-min Timeout on jvhist (usually 3 min).", p.Text);
        Assert.DoesNotContain("Prepare-Agent.bat", p.Text + p.NextAction);
    }

    [Theory]
    [InlineData("Failed", "Install failed on jvgr1: AVEVA Historian: 1603 (fatal install error).", "Open the install summary for jvgr1.")]
    [InlineData("PrereqMissing", "Install could not start on jvgr1: AVEVA Historian: 1603 (fatal install error).", "Check the build drop")]
    public void Explain_Should_UseTheResultReason_When_TheInstallFailed(string status, string text, string next)
    {
        var line = $"RESULT status={status} machine=jvgr1 build=OAK_1 components=37/38 setup=1603 configurator=NotRun duration=00:20:00 exit=1 reason=\"AVEVA Historian: 1603 (fatal install error)\" log=\"-\"";

        var p = StepFailureReasons.Explain(Bar("Install build on jvgr1", "jvgr1"), [line], Ctrl);

        Assert.Equal(text, p.Text);
        Assert.StartsWith(next, p.NextAction);
    }

    [Fact]
    public void Explain_Should_FallBackToTheExitMeaningThenTheLastFailLine_When_ThereIsNoResultLine()
    {
        Assert.Equal("'Copy files on jvgr1' failed on jvgr1: exit 1603 (fatal install error).",
            StepFailureReasons.Explain(Bar("Copy files on jvgr1", "jvgr1", exit: 1603), [], Ctrl).Text);
        Assert.Equal("'Copy files on jvgr1' failed on jvgr1: share not reachable.",
            StepFailureReasons.Explain(Bar("Copy files on jvgr1", "jvgr1", exit: 4), ["[FAIL] share not reachable"], Ctrl).Text);
    }

    // ---- run level: counts, verdict, mail -----------------------------------

    private static ActionConfig Remote(string tag, string agent, int timeout = 0) =>
        new() { Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = agent, Command = "cmd", Timeout = timeout };

    private static ActionExecutionResult Ran(ActionConfig node, int startMin, int minutes, bool failed = false, string? error = null, int exit = 1) => new()
    {
        ActionTag = node.Tag, AgentName = node.AgentName, NodeId = node.NodeId, OriginalNode = node,
        StartedUtc = Start.AddMinutes(startMin), Duration = TimeSpan.FromMinutes(minutes),
        Outcome = failed ? ActionOutcome.Failed : ActionOutcome.Success, ExitCode = failed ? exit : 0, ErrorMessage = failed ? error : null,
    };

    /// <summary>The 4 Dec shape: install on three nodes; two report failure but installed, smoke never runs.</summary>
    private static ExecutionSession FourDec()
    {
        var gr1 = Remote("Install build on jvgr1", "jvgr1");
        var hist = Remote("Install build on jvhist", "jvhist");
        var kpri = Remote("Install build on jvkpri", "jvkpri");
        var smoke = Remote("jvgr1 - Run Set1", "jvgr1");
        var session = new ExecutionSession
        {
            SessionId = "s4", WatchItemTag = "SP2023R2SP2-Five Nodes", StartedUtc = Start, State = SessionState.Failed,
            CompletedUtc = Start.AddMinutes(40),
            SnapshotNodes =
            [
                new ActionGroupConfig
                {
                    Tag = "Run", ExecutionType = ExecutionMode.Sequential,
                    Children =
                    [
                        new ActionGroupConfig { Tag = "Sanity - Install build", ExecutionType = ExecutionMode.Parallel, Children = [gr1, hist, kpri] },
                        new ActionGroupConfig { Tag = "Sanity - Smoke", ExecutionType = ExecutionMode.Parallel, Children = [smoke] },
                    ],
                },
            ],
        };
        session.AddResult(Ran(gr1, 0, 25));
        session.AddResult(Ran(hist, 0, 31, failed: true, exit: 1));
        session.AddResult(Ran(kpri, 0, 31, failed: true, exit: 1));
        foreach (var node in new[] { "jvhist", "jvkpri" })
        {
            session.AddLogEntry(new PipelineLogEntry(Start.AddMinutes(30), "Output", "Setup.exe final return code: 3010 (SUCCESS - reboot required)", AgentName: node));
            session.AddLogEntry(new PipelineLogEntry(Start.AddMinutes(30), "Output", "[FAIL] BUILD INSTALLATION HAD FAILURES", AgentName: node));
        }
        return session;
    }

    [Fact]
    public void Verdict_Should_SayBothHadInstalled_When_TheWatcherFailedTwoNodesThatInstalled()
    {
        var a = RunFailureAnalyzer.Analyze(FourDec(), DurationEstimator.Unavailable, Start.AddHours(1), Ctrl)!;

        Assert.Equal("Install build reported a failure on jvhist and jvkpri; both had actually installed. 1 step did not run as a result.", a.Verdict);
        Assert.True(a.OnlyWarnings);
    }

    [Fact]
    public void Mail_Should_ListEveryNodeAndTheStepsThatDidNotRun_When_TheRunFailed()
    {
        var a = RunFailureAnalyzer.Analyze(FourDec(), DurationEstimator.Unavailable, Start.AddHours(1), Ctrl)!;

        Assert.Equal(["jvgr1", "jvhist", "jvkpri"], a.Nodes.Select(n => n.Node));
        Assert.Equal("Stopped", a.Nodes[0].Result);
        Assert.Equal("Passed with warnings", a.Nodes[1].Result);
        Assert.Equal("Run", a.Nodes[1].StageReached); // the top-level group, as in the run mail's phase columns
        var text = RunFailureMail.Text(a);
        Assert.Contains("1 step did not run: jvgr1 - Run Set1 on jvgr1.", text);
        Assert.Single(text.Split('\n'), l => l.Contains("did not run:"));
    }

    [Fact]
    public void Mail_Should_KeepTheCommandLineOutOfTheHeadline_When_AStepTimedOut()
    {
        var prep = Remote("Run Prepare-Agent on jvhist", "jvhist", timeout: 900);
        var session = new ExecutionSession
        {
            SessionId = "s5", WatchItemTag = "Five Nodes", StartedUtc = Start, State = SessionState.Failed, CompletedUtc = Start.AddMinutes(20),
            SnapshotNodes = [prep],
        };
        session.AddResult(Ran(prep, 0, 15, failed: true, exit: -1,
            error: "[jvhist] gRPC call cancelled after 00:15:00: cmd /c C:\\TestAgentService\\Prepare-Agent.bat jvgr22"));

        var mail = RunFailureMail.Prepend("Smoke sets Set1-Set3 run.", isHtml: false, session, Start.AddHours(1), Ctrl);

        var headline = mail[..mail.IndexOf("Root cause:", StringComparison.Ordinal)];
        Assert.Contains("took longer than its 15-min Timeout on jvhist", headline);
        Assert.DoesNotContain("Prepare-Agent.bat", headline);
        var notes = mail.IndexOf(RunFailureMail.NotesHeadingText, StringComparison.Ordinal);
        Assert.InRange(notes, 0, mail.IndexOf("Smoke sets", StringComparison.Ordinal));
    }

    [Fact]
    public void Subject_Should_StartWithTheControllersVerdict_When_TheRunHasFailures()
    {
        Assert.Equal("FAILED - Nightly SP2023R2SP2", RunFailureMail.PrefixSubject("PASSED - Nightly SP2023R2SP2", "FAILED - "));
        Assert.Equal("PASSED WITH WARNINGS - ", RunFailureMail.SubjectPrefix(FourDec(), Start.AddHours(1)));

        var ok = new ExecutionSession { SessionId = "ok", StartedUtc = Start };
        Assert.Equal("PASSED - ", RunFailureMail.SubjectPrefix(ok, Start.AddHours(1)));
    }

    [Fact]
    public void Summary_Should_CountTwoOfThirty_When_TwoStepsFailedAndTheRunStopped()
    {
        var session = new ExecutionSession { State = SessionState.Failed };
        for (var i = 0; i < 30; i++)
            session.AddResult(new ActionExecutionResult { Outcome = i < 2 ? ActionOutcome.Failed : ActionOutcome.Success });

        Assert.Equal("2 of 30 actions failed; the run stopped", session.SummaryText);
    }
}
