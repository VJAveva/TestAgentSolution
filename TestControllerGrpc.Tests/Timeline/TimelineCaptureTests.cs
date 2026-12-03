using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestController.Persistence.RunHistory;
using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Timeline;

/// <summary>
/// Timeline Part 1a: each saved step result can be matched to its plan node, names the real agent, carries reboot
/// times, survives a restart, and successful steps land in the duration history.
/// </summary>
public sealed class TimelineCaptureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "timeline-capture-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IAgentGrpcDispatcher> _dispatcher = new();

    public TimelineCaptureTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private ActionPipelineExecutor Executor(ExecutionSessionManager sessions)
    {
        var cfg = new BuildResultsConfig();
        return new ActionPipelineExecutor(_dispatcher.Object, sessions, NullLogger<ActionPipelineExecutor>.Instance,
            new TrxResultsParser(), new BuildResultsAggregator(cfg), new BuildReportHtmlGenerator(cfg), cfg);
    }

    private void RemoteReturns(ActionResult result)
        => _dispatcher.Setup(d => d.ExecuteRemoteCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private static ActionConfig Remote(string tag, string agent = "[_Agent]")
        => new() { Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = agent, Command = "cmd" };

    private static PipelineExecutionContext Context()
    {
        var ctx = new PipelineExecutionContext();
        ParameterResolver.SetParameter(ctx, "_Agent", "warmgr", ParameterRank.Global);
        return ctx;
    }

    /// <summary>Setup = [Ref Install, Ref Install, Prep]: the template's step runs twice under one NodeId.</summary>
    private static (EventConfig Event, TemplateConfig Template) RefPipeline()
    {
        var template = new TemplateConfig { ID = "Install", Children = [Remote("Install build")] };
        var evt = new EventConfig
        {
            Children =
            [
                new ActionGroupConfig
                {
                    Tag = "Setup",
                    Children = [new RefConfig { TemplateID = "Install" }, new RefConfig { TemplateID = "Install" }, Remote("Prep")],
                },
            ],
        };
        return (evt, template);
    }

    [Fact]
    public async Task Result_Should_CarryTheSnapshotNodeId_When_TheStepRunsInsideARefTemplate()
    {
        RemoteReturns(new ActionResult(true, 0, ""));
        var sessions = new ExecutionSessionManager();
        var executor = Executor(sessions);
        var (evt, template) = RefPipeline();
        executor.LoadTemplates([template]);

        await executor.ExecuteEventTrackedAsync("P", evt, Context(), CancellationToken.None);

        var session = sessions.GetHistory(1).Single();
        var leaves = new List<string>();
        Collect(SnapshotExpander.ExpandForDisplay(session.SnapshotNodes, session.SnapshotTemplates), leaves);
        var results = session.ActionResults.OrderBy(r => r.Sequence).Select(r => r.NodeId).ToList();

        Assert.Equal(3, results.Count);
        Assert.All(results, id => Assert.False(string.IsNullOrEmpty(id)));
        Assert.Equal(leaves, results);

        static void Collect(IEnumerable<IActionNode> nodes, List<string> into)
        {
            foreach (var node in nodes)
            {
                if (node is ActionConfig a) into.Add(a.NodeId);
                else if (node is ActionGroupConfig g) Collect(g.Children, into);
            }
        }
    }

    [Fact]
    public async Task Result_Should_NameTheResolvedAgent_When_AgentNameIsAToken()
    {
        RemoteReturns(new ActionResult(true, 0, ""));
        var sessions = new ExecutionSessionManager();

        await Executor(sessions).ExecuteSingleActionTrackedAsync("P", Remote("Prep"), Context(), CancellationToken.None);

        Assert.Equal("warmgr", sessions.GetHistory(1).Single().ActionResults.Single().AgentName);
    }

    [Fact]
    public async Task RebootStep_Should_SaveSentAndBackOnlineTimes_When_TheDispatcherReportsThem()
    {
        var sent = new DateTime(2026, 12, 3, 23, 32, 0, DateTimeKind.Utc);
        RemoteReturns(new ActionResult(true, 0, "") { RebootSentUtc = sent, BackOnlineUtc = sent.AddMinutes(3) });
        var sessions = new ExecutionSessionManager();

        await Executor(sessions).ExecuteSingleActionTrackedAsync("P", Remote("Reboot"), Context(), CancellationToken.None);

        var result = sessions.GetHistory(1).Single().ActionResults.Single();
        Assert.Equal(sent, result.RebootSentUtc);
        Assert.Equal(sent.AddMinutes(3), result.BackOnlineUtc);
    }

    [Fact]
    public async Task SessionFile_Should_KeepNodeIdGroupPathAndRebootTimes_When_TheControllerRestarts()
    {
        var sent = new DateTime(2026, 12, 3, 23, 32, 0, DateTimeKind.Utc);
        RemoteReturns(new ActionResult(true, 0, "") { RebootSentUtc = sent, BackOnlineUtc = sent.AddMinutes(3) });
        var file = Path.Combine(_dir, "session-snapshots.json");
        var sessions = new ExecutionSessionManager(new EventAggregator(), file);
        var executor = Executor(sessions);
        var (evt, template) = RefPipeline();
        executor.LoadTemplates([template]);
        await executor.ExecuteEventTrackedAsync("P", evt, Context(), CancellationToken.None);
        var before = sessions.GetHistory(1).Single().ActionResults.OrderBy(r => r.Sequence).First();

        var restored = new ExecutionSessionManager(new EventAggregator(), file).GetHistory(1).Single()
            .ActionResults.OrderBy(r => r.Sequence).First();

        Assert.Equal(before.NodeId, restored.NodeId);
        Assert.Equal("Setup", restored.GroupPath);
        Assert.Equal(sent, restored.RebootSentUtc);
        Assert.Equal(sent.AddMinutes(3), restored.BackOnlineUtc);
    }

    [Fact]
    public void Sampler_Should_NumberRepeatedStepsAndKeepOnlySuccesses_When_ARunFinishes()
    {
        var session = new ExecutionSession { SessionId = "s1", WatchItemTag = "WARM" };
        var t0 = new DateTime(2026, 12, 3, 23, 0, 0, DateTimeKind.Utc);
        session.AddResult(Result("Install", "warmgr", ActionOutcome.Success, t0, 600));
        session.AddResult(Result("Install", "warmgr", ActionOutcome.Failed, t0.AddMinutes(10), 60));
        session.AddResult(Result("Install", "warmgr", ActionOutcome.Success, t0.AddMinutes(11), 300));
        session.AddResult(Result("Mail", null, ActionOutcome.Success, t0.AddMinutes(20), 2));

        var samples = ActionDurationSampler.FromSession(session);

        Assert.Equal([1, 3], samples.Where(s => s.StepTag == "Install").Select(s => s.Occurrence));
        Assert.Equal("Controller", samples.Single(s => s.StepTag == "Mail").Agent);
        Assert.All(samples, s => Assert.Equal("Setup", s.GroupPath));
    }

    [Fact]
    public void Sampler_Should_MarkGroupPathUnknown_When_TheSessionFileIsFromBeforeTheTimeline()
    {
        var legacy = new ExecutionSessionManager.PersistedSession
        {
            SessionId = "old",
            WatchItemTag = "WARM",
            ActionResults =
            [
                new ExecutionSessionManager.PersistedActionResult
                {
                    ActionTag = "Install", AgentName = "warmgr", Outcome = "Success",
                    Duration = "00:20:10", StartedUtc = "2026-11-30T23:05:00.0000000Z", Sequence = 1,
                },
            ],
        };

        var sample = ActionDurationSampler.FromPersisted(legacy).Single();

        Assert.Null(sample.GroupPath);
        Assert.Equal(1210, sample.DurationSeconds);
    }

    [Fact]
    public void Sampler_Should_SaveRebootSeconds_When_TheStepRebooted()
    {
        var session = new ExecutionSession { SessionId = "s1", WatchItemTag = "WARM" };
        var t0 = new DateTime(2026, 12, 3, 23, 0, 0, DateTimeKind.Utc);
        var reboot = Result("Reboot", "warmgr", ActionOutcome.Success, t0, 200);
        reboot.RebootSentUtc = t0.AddSeconds(10);
        reboot.BackOnlineUtc = t0.AddSeconds(190);
        session.AddResult(reboot);

        Assert.Equal(180, ActionDurationSampler.FromSession(session).Single().RebootSeconds);
    }

    [Fact]
    public async Task Recorder_Should_QueueTheRun_When_ARunIsArchived()
    {
        RemoteReturns(new ActionResult(true, 0, ""));
        var history = new FakeHistory();
        var sessions = new ExecutionSessionManager();
        using var recorder = new ActionDurationRecorder(sessions, history);

        await Executor(sessions).ExecuteSingleActionTrackedAsync("P", Remote("Prep"), Context(), CancellationToken.None);

        var sample = Assert.Single(history.Queued);
        Assert.Equal(("P", "Prep", "warmgr"), (sample.Pipeline, sample.StepTag, sample.Agent));
    }

    [Fact]
    public async Task Store_Should_IgnoreASampleItAlreadyHas_When_TheSameRunIsQueuedTwice()
    {
        var store = new SqliteActionDurationHistory(Path.Combine(_dir, "run-history.db"));
        var sample = Sample("s1", DateTime.UtcNow);

        store.Enqueue([sample]);
        Assert.Equal(1, await store.FlushAsync(CancellationToken.None));
        store.Enqueue([sample]);
        Assert.Equal(0, await store.FlushAsync(CancellationToken.None));

        Assert.Single(await store.GetSamplesAsync("WARM", CancellationToken.None));
    }

    [Fact]
    public async Task Store_Should_KeepTheNewest20_When_AStepHasMoreSamples()
    {
        var store = new SqliteActionDurationHistory(Path.Combine(_dir, "run-history.db"));
        var t0 = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        store.Enqueue(Enumerable.Range(0, 25).Select(i => Sample($"s{i}", t0.AddDays(i))).ToList());

        await store.FlushAsync(CancellationToken.None);

        var kept = await store.GetSamplesAsync("WARM", CancellationToken.None);
        Assert.Equal(SqliteActionDurationHistory.KeepPerStep, kept.Count);
        Assert.Equal(t0.AddDays(5), kept.Min(s => s.StartedUtc));
    }

    [Fact]
    public async Task Store_Should_ReturnLegacySamplesWithUnknownGroupPath_When_Backfilled()
    {
        var store = new SqliteActionDurationHistory(Path.Combine(_dir, "run-history.db"));
        store.Enqueue([Sample("old", DateTime.UtcNow) with { GroupPath = null }, Sample("new", DateTime.UtcNow) with { GroupPath = "" }]);

        await store.FlushAsync(CancellationToken.None);

        var samples = await store.GetSamplesAsync("WARM", CancellationToken.None);
        Assert.Null(samples.Single(s => s.SessionId == "old").GroupPath);
        Assert.Equal("", samples.Single(s => s.SessionId == "new").GroupPath);
    }

    private static ActionExecutionResult Result(string tag, string? agent, ActionOutcome outcome, DateTime started, double seconds) => new()
    {
        ActionTag = tag, AgentName = agent, GroupPath = "Setup", Outcome = outcome,
        StartedUtc = started, Duration = TimeSpan.FromSeconds(seconds),
    };

    private static ActionDurationSample Sample(string session, DateTime started)
        => new(session, "WARM", "Setup", "Install", 1, "warmgr", started, 1200, 0, null);

    private sealed class FakeHistory : IActionDurationHistory
    {
        public List<ActionDurationSample> Queued { get; } = [];
        public void Enqueue(IReadOnlyList<ActionDurationSample> samples) => Queued.AddRange(samples);
        public Task<IReadOnlyList<ActionDurationSample>> GetSamplesAsync(string pipeline, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ActionDurationSample>>(Queued);
    }
}
