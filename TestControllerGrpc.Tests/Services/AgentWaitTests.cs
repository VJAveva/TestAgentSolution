using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>
/// Run 39abaa: every restart step reported "REBOOT OK" ~40 s after `shutdown /r /t 120` - the agent was still up and
/// answering - and WarmTestPrep then ran against nodes that were about to restart.
/// </summary>
public sealed class AgentWaitTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(5);

    /// <summary>Delay that never sleeps but records what it was asked to wait.</summary>
    private sealed class Clock
    {
        public List<TimeSpan> Waits { get; } = [];
        public Task Delay(TimeSpan t, CancellationToken _) { Waits.Add(t); return Task.CompletedTask; }
    }

    /// <summary>Probe answering from a script: true = agent answered.</summary>
    private static Func<CancellationToken, Task<bool>> Script(params bool[] answers)
    {
        var i = 0;
        return _ => Task.FromResult(answers[Math.Min(i++, answers.Length - 1)]);
    }

    [Fact]
    public async Task WaitForReboot_Should_NotReportBack_When_TheAgentHasNotGoneOfflineYet()
    {
        // Still up for the whole 120 s countdown, then down, then back.
        var probe = Script(true, true, true, true, true, true, true, true, true, true, true, true, false, false, true);

        var result = await AgentWait.WaitForRebootAsync(probe, Poll, Budget, Budget, new Clock().Delay, CancellationToken.None);

        Assert.Equal(AgentWait.RebootResult.BackOnline, result.Outcome);
        Assert.Equal(15, result.Probes); // it did not stop at the first "up" answer
    }

    [Fact]
    public async Task WaitForReboot_Should_Fail_When_TheAgentNeverGoesOffline()
    {
        var result = await AgentWait.WaitForRebootAsync(Script(true), Poll, Budget, Budget, new Clock().Delay, CancellationToken.None);

        Assert.Equal(AgentWait.RebootResult.NeverWentOffline, result.Outcome);
    }

    [Fact]
    public async Task WaitForReboot_Should_Fail_When_TheAgentDoesNotComeBack()
    {
        var result = await AgentWait.WaitForRebootAsync(Script(true, false), Poll, Budget, Budget, new Clock().Delay, CancellationToken.None);

        Assert.Equal(AgentWait.RebootResult.NotBack, result.Outcome);
    }

    [Fact]
    public async Task WaitForReboot_Should_ReportBack_When_TheAgentWentDownAndAnswersAgain()
    {
        var result = await AgentWait.WaitForRebootAsync(Script(false, true), Poll, Budget, Budget, new Clock().Delay, CancellationToken.None);

        Assert.Equal(AgentWait.RebootResult.BackOnline, result.Outcome);
    }

    // ── WaitForAgents built-in ──────────────────────────────────────────

    [Theory]
    [InlineData("WaitForAgents", "\"warmgr,warmpri\" warmbak;warmhist", new[] { "warmgr", "warmpri", "warmbak", "warmhist" }, 15, 1200, 300)]
    [InlineData("waitforagents", "jvgr1 /poll:5 /timeout:60 /settle:0", new[] { "jvgr1" }, 5, 60, 0)]
    public void TryParse_Should_ReadAgentsAndOptions_When_TheCommandIsWaitForAgents(
        string command, string parameters, string[] agents, int poll, int timeout, int settle)
    {
        Assert.True(AgentWait.TryParse(command, parameters, out var request, out var error));

        Assert.Null(error);
        Assert.Equal(agents, request!.Agents);
        Assert.Equal(TimeSpan.FromSeconds(poll), request.Poll);
        Assert.Equal(TimeSpan.FromSeconds(timeout), request.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(settle), request.Settle);
    }

    [Fact]
    public void TryParse_Should_ReturnFalse_When_TheCommandIsAnythingElse() =>
        Assert.False(AgentWait.TryParse("cmd", "/c WaitForAgents", out _, out _));

    [Theory]
    [InlineData("")]
    [InlineData("/poll:15")]
    [InlineData("[_AgentsGroup]")]
    public void TryParse_Should_Refuse_When_NoAgentIsNamed(string parameters)
    {
        Assert.True(AgentWait.TryParse("WaitForAgents", parameters, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public async Task WaitForAgents_Should_SettleAfterAllAreOnline_When_TheLastOneComesBackLate()
    {
        var online = new Dictionary<string, Queue<bool>>
        {
            ["warmgr"] = new([true]),
            ["warmhist"] = new([false, false, true]),
        };
        var clock = new Clock();
        var request = new AgentWait.WaitRequest(["warmgr", "warmhist"], TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(5));

        var offline = await AgentWait.WaitForAgentsAsync(request,
            (name, _) => Task.FromResult(online[name].Count > 1 ? online[name].Dequeue() : online[name].Peek()),
            clock.Delay, CancellationToken.None);

        Assert.Empty(offline);
        Assert.Equal(TimeSpan.FromMinutes(5), clock.Waits[^1]);
        Assert.Equal(2, clock.Waits.Count(w => w == TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task WaitForAgents_Should_NameTheOfflineOnes_When_TheTimeoutPasses()
    {
        var clock = new Clock();
        var request = new AgentWait.WaitRequest(["warmgr", "warmpri", "warmhist"], TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(5));

        var offline = await AgentWait.WaitForAgentsAsync(request,
            (name, _) => Task.FromResult(name == "warmgr"), clock.Delay, CancellationToken.None);

        Assert.Equal(["warmpri", "warmhist"], offline);
        Assert.Equal(80, clock.Waits.Count); // 20 min of 15 s polls, and no settle
        Assert.Equal("Agents still offline after 20 min: warmpri, warmhist", AgentWait.OfflineMessage(request, offline));
    }

    [Fact]
    public async Task ExecuteLocalCommand_Should_FailNamingTheAgent_When_AWaitForAgentsAgentIsNotRegistered()
    {
        using var dispatcher = new AgentGrpcDispatcher(Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentGrpcDispatcher>.Instance,
            new Moq.Mock<IAppLogger>().Object, new Moq.Mock<IEventAggregator>().Object);
        var step = new TestControllerGrpc.Models.ActionConfig
        {
            Type = TestControllerGrpc.Models.ActionType.RunCommand, Command = "WaitForAgents", Parameters = "ghost /timeout:0 /settle:0",
        };

        var result = await dispatcher.ExecuteLocalCommandAsync(step, new TestControllerGrpc.Models.PipelineExecutionContext(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("Agents still offline after 0 min: ghost", result.ErrorMessage);
    }
}
