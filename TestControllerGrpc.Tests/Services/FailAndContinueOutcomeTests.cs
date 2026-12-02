using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>
/// "Continue on failure" decides whether the run goes ON; it must not turn the failed step into a success.
/// Copy-DependentBinaries on warmbak exited 2 and the session still said "All 1 actions succeeded".
/// </summary>
public sealed class FailAndContinueOutcomeTests
{
    private readonly Mock<IAgentGrpcDispatcher> _dispatcher = new();
    private readonly ExecutionSessionManager _sessions = new();
    private readonly ActionPipelineExecutor _executor;
    private readonly List<string> _log = [];

    public FailAndContinueOutcomeTests()
    {
        var cfg = new BuildResultsConfig();
        _executor = new ActionPipelineExecutor(_dispatcher.Object, _sessions, NullLogger<ActionPipelineExecutor>.Instance,
            new TrxResultsParser(), new BuildResultsAggregator(cfg), new BuildReportHtmlGenerator(cfg), cfg);
        _executor.LogEntry += e => _log.Add(e.Message);

        _dispatcher
            .Setup(d => d.ExecuteRemoteCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns<ActionConfig, PipelineExecutionContext, CancellationToken>((a, _, _) => Task.FromResult(
                a.Tag.StartsWith("Copy", StringComparison.Ordinal)
                    ? new ActionResult(false, 2, "[FAIL] VS2022 vstest.console.exe not found")
                    : new ActionResult(true, 0, "")));
    }

    private static ActionConfig Copy() => new()
    {
        Tag = "Copy dependent binaries on warmbak", Type = ActionType.RunRemoteCommand, AgentName = "warmbak",
        Command = "cmd", Parameters = "/c Copy-DependentBinaries.bat", FailAndContinue = true,
    };

    private static ActionConfig Next() => new()
    {
        Tag = "Run tests on warmbak", Type = ActionType.RunRemoteCommand, AgentName = "warmbak", Command = "cmd",
    };

    private ExecutionSession Last() => _sessions.GetHistory(1).Single();

    [Fact]
    public async Task SingleAction_Should_CountTheFailure_When_TheStepContinuesOnFailure()
    {
        await _executor.ExecuteSingleActionTrackedAsync("WARM", Copy(), new PipelineExecutionContext(), CancellationToken.None);

        var session = Last();
        Assert.Equal(ActionOutcome.Failed, Assert.Single(session.ActionResults).Outcome);
        Assert.Equal(1, session.FailedCount);
        Assert.Equal(SessionState.Failed, session.State);
        Assert.Equal("All 1 actions failed", session.SummaryText);
        Assert.DoesNotContain(_log, m => m.Contains("actions succeeded"));
    }

    [Fact]
    public async Task Event_Should_RunTheNextStepAndReportPartialFailure_When_AContinueOnFailureStepFails()
    {
        var evt = new EventConfig { Type = "Renamed", ExecutionType = ExecutionMode.Sequential, Children = [Copy(), Next()] };

        await _executor.ExecuteEventTrackedAsync("WARM", evt, new PipelineExecutionContext(), CancellationToken.None);

        var session = Last();
        Assert.Equal(2, session.TotalActions); // continue-on-failure still continues
        Assert.Equal(SessionState.PartialFailure, session.State);
        Assert.Equal("1 of 2 actions failed", session.SummaryText);
        Assert.Contains(session.FailedActions, r => r.ActionTag == "Copy dependent binaries on warmbak");
    }

    [Fact]
    public async Task UntrackedAction_Should_ShowFailedProgress_When_TheStepContinuesOnFailure()
    {
        var statuses = new List<string>();
        _executor.NodeProgress += (_, status, _) => statuses.Add(status);

        var ok = await _executor.ExecuteSingleActionAsync(Copy(), new PipelineExecutionContext(), CancellationToken.None);

        Assert.False(ok);
        Assert.Equal("Failed", statuses[^1]);
    }
}
