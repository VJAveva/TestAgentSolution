using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>
/// The saved result of every action carries why it failed and its exit code. Mail, history, the dashboard and the
/// failure report all read <see cref="ActionExecutionResult.ErrorMessage"/>; it used to stay empty for any dispatched
/// action, so a failed step showed no reason anywhere but the live log.
/// </summary>
[Collection("TokenState")] // registers a secret with the process-wide redactor
public sealed class ActionResultReasonTests : IDisposable
{
    private const string Secret = "hunter2xyz";
    private readonly Mock<IAgentGrpcDispatcher> _dispatcher = new();
    private readonly ExecutionSessionManager _sessions = new();
    private readonly ActionPipelineExecutor _executor;

    public ActionResultReasonTests()
    {
        SecurityRedactor.ClearSecretValues();
        var cfg = new BuildResultsConfig { SmtpServer = "127.0.0.1", SmtpPort = 1 };
        _executor = new ActionPipelineExecutor(_dispatcher.Object, _sessions, NullLogger<ActionPipelineExecutor>.Instance,
            new TrxResultsParser(), new BuildResultsAggregator(cfg), new BuildReportHtmlGenerator(cfg), cfg);
    }

    public void Dispose() => SecurityRedactor.ClearSecretValues();

    private async Task<ActionExecutionResult> Run(ActionConfig action, PipelineExecutionContext? ctx = null)
    {
        await _executor.ExecuteSingleActionTrackedAsync("P", action, ctx ?? new PipelineExecutionContext(), CancellationToken.None);
        return _sessions.GetHistory(1).Single().ActionResults.Single();
    }

    [Fact]
    public async Task RemoteFailure_Should_SaveTheReasonAndExitCode_When_TheScriptFails()
    {
        _dispatcher.Setup(d => d.ExecuteRemoteCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActionResult(false, 2, "The command reported 1 failure(s) on stdout (exit code 2): [FAIL] vstest.console.exe not found"));

        var result = await Run(new ActionConfig { Tag = "Copy", Type = ActionType.RunRemoteCommand, AgentName = "warmbak", Command = "cmd" });

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("[FAIL] vstest.console.exe not found", result.ErrorMessage);
    }

    [Fact]
    public async Task LocalFailure_Should_SaveTheReason_When_TheCommandFails()
    {
        _dispatcher.Setup(d => d.ExecuteLocalCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActionResult(false, 5, "Local command failed: run.bat. [ACCESS DENIED]"));

        var result = await Run(new ActionConfig { Tag = "Local", Type = ActionType.RunCommand, Command = "run.bat" });

        Assert.Equal(5, result.ExitCode);
        Assert.Equal("Local command failed: run.bat. [ACCESS DENIED]", result.ErrorMessage);
    }

    [Fact]
    public async Task SendMailFailure_Should_SaveTheSmtpReason_When_TheServerRefuses()
    {
        var result = await Run(new ActionConfig
        {
            Tag = "Mail", Type = ActionType.SendMail, From = "ci@corp.com", To = "team@corp.com", Title = "t", Body = "b",
        });

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.StartsWith("SendMail failed via 127.0.0.1:1: Failure sending mail. -> ", result.ErrorMessage);
    }

    [Fact]
    public async Task Failure_Should_SaveARedactedReason_When_TheMessageCarriesASecret()
    {
        var ctx = new PipelineExecutionContext();
        ParameterResolver.SetParameter(ctx, "_RcloudPassword", Secret, ParameterRank.Global);
        _dispatcher.Setup(d => d.ExecuteRemoteCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActionResult(false, 1, $"revert.bat Pool jvgr1 svc {Secret} failed"));

        var result = await Run(new ActionConfig { Tag = "Revert", Type = ActionType.RunRemoteCommand, AgentName = "jvgr1", Command = "cmd" }, ctx);

        Assert.DoesNotContain(Secret, result.ErrorMessage);
        Assert.Contains("failed", result.ErrorMessage);
    }

    [Fact]
    public async Task Success_Should_SaveTheExitCodeAndNoReason_When_TheStepPasses()
    {
        _dispatcher.Setup(d => d.ExecuteRemoteCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActionResult(true, 0, ""));

        var result = await Run(new ActionConfig { Tag = "Ok", Type = ActionType.RunRemoteCommand, AgentName = "jvgr1", Command = "cmd" });

        Assert.Equal(ActionOutcome.Success, result.Outcome);
        Assert.Equal(0, result.ExitCode);
        Assert.True(string.IsNullOrEmpty(result.ErrorMessage));
    }

    [Fact]
    public async Task Summary_Should_CountTheFailure_When_TheStepFails()
    {
        _dispatcher.Setup(d => d.ExecuteRemoteCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActionResult(false, 2, "boom"));

        await Run(new ActionConfig { Tag = "Copy", Type = ActionType.RunRemoteCommand, AgentName = "warmbak", Command = "cmd", FailAndContinue = true });

        Assert.Equal("All 1 actions failed", _sessions.GetHistory(1).Single().SummaryText);
    }

    [Fact]
    public async Task RunEmail_Should_ShowTheSavedReason_When_AStepFailed()
    {
        _dispatcher.Setup(d => d.ExecuteRemoteCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActionResult(false, 2, "[FAIL] VS2022 vstest.console.exe not found"));
        await Run(new ActionConfig { Tag = "Copy", Type = ActionType.RunRemoteCommand, AgentName = "warmbak", Command = "cmd" });

        var html = ConsolidatedRunEmailBuilder.BuildHtml(ConsolidatedRunReportBuilder.Build(_sessions.GetHistory(1).Single()));

        Assert.Contains("vstest.console.exe not found", html);
    }
}
