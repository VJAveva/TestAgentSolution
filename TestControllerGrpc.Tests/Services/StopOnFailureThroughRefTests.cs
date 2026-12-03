using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

/// <summary>
/// "Run stages (stop on first failure)" kept going after Install build failed: the stage is a Ref, and a Ref
/// swallowed its template's failure (children ran with continue-on-failure and the Ref always reported success).
/// A Ref now behaves as if its template's steps were written inline in the parent group.
/// </summary>
public sealed class StopOnFailureThroughRefTests
{
    private readonly Mock<IAgentGrpcDispatcher> _dispatcher = new();
    private readonly ExecutionSessionManager _sessions = new();
    private readonly ActionPipelineExecutor _executor;
    private readonly List<string> _ran = [];

    public StopOnFailureThroughRefTests()
    {
        var cfg = new BuildResultsConfig();
        _executor = new ActionPipelineExecutor(_dispatcher.Object, _sessions, NullLogger<ActionPipelineExecutor>.Instance,
            new TrxResultsParser(), new BuildResultsAggregator(cfg), new BuildReportHtmlGenerator(cfg), cfg);

        _dispatcher
            .Setup(d => d.ExecuteRemoteCommandAsync(It.IsAny<ActionConfig>(), It.IsAny<PipelineExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns<ActionConfig, PipelineExecutionContext, CancellationToken>((a, _, _) =>
            {
                lock (_ran) _ran.Add(a.Tag);
                return Task.FromResult(a.Tag.StartsWith("Install build on jvgr1", StringComparison.Ordinal)
                    ? new ActionResult(false, 1603, "[FAIL] MSI returned 1603")
                    : new ActionResult(true, 0, ""));
            });

        _executor.LoadTemplates(Templates);
    }

    private static ActionConfig Step(string tag, string agent, bool failAndContinue = false) => new()
    {
        Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = agent, Command = "cmd", FailAndContinue = failAndContinue,
    };

    /// <summary>The Fleet10 shape: Install is a Parallel group of Sequential per-node chains.</summary>
    internal static readonly List<TemplateConfig> Templates =
    [
        new() { ID = "PrepSanity", Children = [Step("Prep jvgr1", "jvgr1")] },
        new()
        {
            ID = "InstallSanity",
            Children =
            [
                new ActionGroupConfig
                {
                    Tag = "Sanity - Install build", ExecutionType = ExecutionMode.Parallel,
                    Children =
                    [
                        new ActionGroupConfig
                        {
                            Tag = "GR1 jvgr1", ExecutionType = ExecutionMode.Sequential,
                            Children = [Step("Install build on jvgr1", "jvgr1"), Step("Restart jvgr1", "jvgr1", failAndContinue: true)],
                        },
                        new ActionGroupConfig
                        {
                            Tag = "Historian", ExecutionType = ExecutionMode.Sequential,
                            Children = [Step("Install build on jvhist", "jvhist")],
                        },
                    ],
                },
            ],
        },
        new() { ID = "SmokeSanity", Children = [Step("Smoke on jvgr1", "jvgr1")] },
    ];

    internal static ActionGroupConfig RunStages(bool stopOnFailure = true) => new()
    {
        Tag = "Run stages (stop on first failure)", ExecutionType = ExecutionMode.Sequential, FailAndContinue = !stopOnFailure,
        Children = [new RefConfig { TemplateID = "PrepSanity" }, new RefConfig { TemplateID = "InstallSanity" }, new RefConfig { TemplateID = "SmokeSanity" }],
    };

    internal static EventConfig Pipeline(bool stopOnFailure = true) => new()
    {
        Type = "Renamed", ExecutionType = ExecutionMode.Sequential,
        Children =
        [
            new ActionGroupConfig
            {
                Tag = "SP2023R2SP2-Five Nodes", ExecutionType = ExecutionMode.Sequential, FailAndContinue = true,
                Children = [RunStages(stopOnFailure), Step("Sending Email", "jvgr1")],
            },
        ],
    };

    [Fact]
    public async Task TrackedRun_Should_StopTheStages_When_AStepInsideAParallelGroupOfARefFails()
    {
        await _executor.ExecuteEventTrackedAsync("Five", Pipeline(), new PipelineExecutionContext(), CancellationToken.None);

        Assert.Contains("Install build on jvhist", _ran); // the parallel sibling still finishes
        Assert.DoesNotContain("Smoke on jvgr1", _ran);
        Assert.Contains("Sending Email", _ran); // the outer group continues on failure
        Assert.Equal(SessionState.Failed, _sessions.GetHistory(1).Single().State);
    }

    [Fact]
    public async Task UntrackedRun_Should_StopTheStages_When_AStepInsideAParallelGroupOfARefFails()
    {
        await _executor.ExecuteEventAsync(Pipeline(), new PipelineExecutionContext(), CancellationToken.None);

        Assert.DoesNotContain("Smoke on jvgr1", _ran);
        Assert.Contains("Sending Email", _ran);
    }

    [Fact]
    public async Task TrackedRun_Should_RunTheNextStage_When_TheStagesGroupContinuesOnFailure()
    {
        await _executor.ExecuteEventTrackedAsync("Five", Pipeline(stopOnFailure: false), new PipelineExecutionContext(), CancellationToken.None);

        Assert.Contains("Smoke on jvgr1", _ran);
        Assert.Equal(SessionState.Failed, _sessions.GetHistory(1).Single().State); // Sanity - Install build itself stops on failure
    }

    [Fact]
    public void Forecast_Should_MarkTheNextStageNotRun_When_AStepInsideARefFailed()
    {
        var install = (ActionConfig)((ActionGroupConfig)((ActionGroupConfig)Templates[1].Children[0]).Children[0]).Children[0];
        var start = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
        var ran = new Dictionary<string, StepActual>
        {
            [((ActionConfig)Templates[0].Children[0]).NodeId] = new(start, start.AddMinutes(1), Failed: false),
            [install.NodeId] = new(start.AddMinutes(1), start.AddMinutes(5), Failed: true),
            [((ActionConfig)((ActionGroupConfig)((ActionGroupConfig)Templates[1].Children[0]).Children[1]).Children[0]).NodeId] =
                new(start.AddMinutes(1), start.AddMinutes(4), Failed: false),
        };
        var forecast = RunForecaster.Forecast(new ForecastInput
        {
            Nodes = Pipeline().Children,
            Templates = Templates.ToDictionary(t => t.ID, StringComparer.OrdinalIgnoreCase),
            Actual = (id, _) => ran.GetValueOrDefault(id),
            Estimator = DurationEstimator.Unavailable,
            RunStartUtc = start,
            NowUtc = start.AddMinutes(6),
        });

        Assert.Equal(StepState.NotRun, forecast.Steps.Single(s => s.Tag == "Smoke on jvgr1").State);
        Assert.Equal(StepState.Waiting, forecast.Steps.Single(s => s.Tag == "Sending Email").State);
    }
}
