using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Tests.Timeline;

/// <summary>Timeline Part 1b: expected durations (median of the newest 5) and the run forecast.</summary>
public sealed class RunForecastTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 0, 10, 0, DateTimeKind.Utc);

    private static ActionDurationSample Sample(string tag, double seconds, int daysAgo, string agent = "warmgr",
        string? groupPath = "", int occurrence = 1, double? reboot = null)
        => new($"s{daysAgo}{tag}{agent}{occurrence}", "WARM", groupPath, tag, occurrence, agent,
            Now.AddDays(-daysAgo), seconds, 0, reboot);

    private static ActionConfig Step(string tag, string agent = "warmgr", bool skip = false, bool isReboot = false)
        => new() { Tag = tag, Type = ActionType.RunRemoteCommand, AgentName = agent, Command = "cmd", Skip = skip, IsReboot = isReboot };

    private static RunForecast Forecast(IReadOnlyList<IActionNode> nodes, IReadOnlyList<ActionDurationSample> samples,
        Dictionary<(string, int), StepActual>? actual = null, int patches = 0, bool finished = false,
        Dictionary<string, TemplateConfig>? templates = null)
        => RunForecaster.Forecast(new ForecastInput
        {
            Nodes = nodes,
            Templates = templates ?? new Dictionary<string, TemplateConfig>(StringComparer.OrdinalIgnoreCase),
            Estimator = new DurationEstimator(samples),
            RunStartUtc = Now,
            NowUtc = Now,
            PatchCount = patches,
            RunFinished = finished,
            Actual = (id, occ) => actual?.GetValueOrDefault((id, occ)),
        });

    // ---- estimator ------------------------------------------------------------------------------

    [Fact]
    public void Estimate_Should_UseTheMedianOfTheNewestFive_When_MoreHistoryExists()
    {
        var samples = new[] { 100, 200, 300, 400, 500, 600, 700 }.Select((s, i) => Sample("Install", s, daysAgo: 7 - i)).ToList();

        var estimate = new DurationEstimator(samples).Estimate(new StepKey("", "Install", 1, "warmgr"));

        Assert.Equal((500d, 5, EstimateSource.SameAgent), (estimate.ExpectedSeconds!.Value, estimate.SampleCount, estimate.Source));
    }

    [Fact]
    public void Median_Should_AverageTheMiddlePair_When_TheCountIsEven()
        => Assert.Equal(200, DurationEstimator.Median([300, 100]));

    [Fact]
    public void Estimate_Should_FallBackToAnyAgent_When_ThisAgentHasNoHistory()
    {
        var estimate = new DurationEstimator([Sample("Install", 900, 1, agent: "warmbak")])
            .Estimate(new StepKey("", "Install", 1, "warmgr"));

        Assert.Equal((900d, EstimateSource.AnyAgent), (estimate.ExpectedSeconds!.Value, estimate.Source));
    }

    [Fact]
    public void Estimate_Should_ReportNoEstimate_When_TheStepHasNoHistory()
    {
        var estimate = new DurationEstimator([Sample("Install", 900, 1)]).Estimate(new StepKey("", "Prep", 1, "warmgr"));

        Assert.Equal(EstimateSource.None, estimate.Source);
        Assert.Null(estimate.ExpectedSeconds);
    }

    [Fact]
    public void Estimate_Should_UseLegacySamples_When_TheirGroupPathIsUnknown()
    {
        var estimate = new DurationEstimator([Sample("Install", 900, 1, groupPath: null)])
            .Estimate(new StepKey("Setup / Nodes", "Install", 1, "warmgr"));

        Assert.Equal(900, estimate.ExpectedSeconds);
    }

    [Fact]
    public void Estimate_Should_SayUnavailable_When_TheHostKeepsNoHistory()
        => Assert.Equal(EstimateSource.Unavailable, DurationEstimator.Unavailable.Estimate(new StepKey("", "Install", 1, "warmgr")).Source);

    // ---- forecaster -----------------------------------------------------------------------------

    [Fact]
    public void Forecast_Should_AddUpASequence_When_StepsWait()
    {
        var run = Forecast([Step("Prep"), Step("Install")], [Sample("Prep", 600, 1), Sample("Install", 300, 1)]);

        Assert.Equal(Now.AddSeconds(900), run.ExpectedFinishUtc);
        Assert.False(run.FinishIsLowerBound);
        Assert.Equal(Now.AddSeconds(600), run.Steps[1].StartUtc);
    }

    [Fact]
    public void Forecast_Should_EndAParallelGroupWithItsLongestBranch_When_BranchesDiffer()
    {
        var parallel = new ActionGroupConfig
        {
            Tag = "Nodes", ExecutionType = ExecutionMode.Parallel,
            Children = [Step("Install", "warmgr"), Step("Install", "warmbak")],
        };
        var samples = new[] { Sample("Install", 600, 1, "warmgr", "Nodes"), Sample("Install", 1200, 1, "warmbak", "Nodes"), Sample("Mail", 100, 1, "Controller") };

        var run = Forecast([parallel, Step("Mail", "")], samples);

        Assert.Equal(Now.AddSeconds(1300), run.ExpectedFinishUtc);
    }

    [Fact]
    public void Forecast_Should_ShowRemainingTime_When_AStepRunsWithinItsEstimate()
    {
        var step = Step("RDI");
        var run = Forecast([step], [Sample("RDI", 1440, 1)],
            new() { [(step.NodeId, 1)] = new StepActual(Now.AddMinutes(-8), null, false) });

        var forecast = run.Steps.Single();
        Assert.Equal(StepState.Running, forecast.State);
        Assert.Equal(960, forecast.RemainingSeconds(Now));
        Assert.Equal(Now.AddMinutes(16), run.ExpectedFinishUtc);
        Assert.Null(forecast.OverBySeconds(Now));
    }

    [Fact]
    public void Forecast_Should_ReportOverByAndNoNegativeRemaining_When_AStepRunsPastItsEstimate()
    {
        var step = Step("Install");
        var run = Forecast([step], [Sample("Install", 1000, 1)],
            new() { [(step.NodeId, 1)] = new StepActual(Now.AddSeconds(-1500), null, false) });

        var forecast = run.Steps.Single();
        Assert.Equal(0, forecast.RemainingSeconds(Now));
        Assert.Equal(500, forecast.OverBySeconds(Now));
        Assert.Equal(Now, forecast.EndUtc);
        Assert.Equal(Now, run.ExpectedFinishUtc);
    }

    [Fact]
    public void Forecast_Should_GiveALowerBoundNotAMadeUpTime_When_AStepHasNoHistory()
    {
        var run = Forecast([Step("Prep"), Step("Install")], [Sample("Prep", 600, 1)]);

        Assert.True(run.FinishIsLowerBound);
        Assert.Equal(1, run.StepsWithoutEstimate);
        Assert.Equal(Now.AddSeconds(600), run.ExpectedFinishUtc);
        Assert.Null(run.Steps[1].Estimate.ExpectedSeconds);
    }

    [Fact]
    public void Forecast_Should_CountASkippedStepAsZero_When_ItIsSkipped()
    {
        var run = Forecast([Step("Prep", skip: true), Step("Install")], [Sample("Prep", 600, 1), Sample("Install", 300, 1)]);

        Assert.Equal(StepState.Skipped, run.Steps[0].State);
        Assert.Equal(Now.AddSeconds(300), run.ExpectedFinishUtc);
    }

    [Fact]
    public void Forecast_Should_StopTheGroup_When_AStepFailsWithoutFailAndContinue()
    {
        var install = Step("Install");
        var group = new ActionGroupConfig { Tag = "G", FailAndContinue = false, Children = [install, Step("Tests")] };

        var run = Forecast([group], [Sample("Tests", 2400, 1, groupPath: "G")],
            new() { [(install.NodeId, 1)] = new StepActual(Now.AddMinutes(-15), Now.AddMinutes(-1), Failed: true) });

        Assert.Equal(StepState.Failed, run.Steps[0].State);
        Assert.Equal(StepState.NotRun, run.Steps[1].State);
        Assert.Equal(Now, run.ExpectedFinishUtc);
    }

    [Fact]
    public void Forecast_Should_KeepGoing_When_TheGroupHasFailAndContinue()
    {
        var install = Step("Install");
        var group = new ActionGroupConfig { Tag = "G", FailAndContinue = true, Children = [install, Step("Tests")] };

        var run = Forecast([group], [Sample("Tests", 2400, 1, groupPath: "G")],
            new() { [(install.NodeId, 1)] = new StepActual(Now.AddMinutes(-15), Now.AddMinutes(-1), Failed: true) });

        Assert.Equal(StepState.Waiting, run.Steps[1].State);
        Assert.Equal(Now.AddSeconds(2400), run.ExpectedFinishUtc);
    }

    [Fact]
    public void Forecast_Should_RunAnEachPatchGroupOncePerPatch_When_PatchesAreSelected()
    {
        var group = new ActionGroupConfig { Tag = "Patch", RunWhen = RunWhenValues.EachPatch, Children = [Step("InstallPatch")] };
        var samples = new[] { Sample("InstallPatch", 300, 1, groupPath: "Patch", occurrence: 1), Sample("InstallPatch", 200, 1, groupPath: "Patch", occurrence: 2) };

        var withTwo = Forecast([group], samples, patches: 2);
        var withNone = Forecast([group], samples, patches: 0);

        Assert.Equal(Now.AddSeconds(500), withTwo.ExpectedFinishUtc);
        Assert.Equal([1, 2], withTwo.Steps.Select(s => s.Occurrence));
        Assert.Equal(StepState.Skipped, withNone.Steps.Single().State);
    }

    [Fact]
    public void Forecast_Should_MatchEachUseOfATemplate_When_ItIsReferencedTwice()
    {
        var template = new TemplateConfig { ID = "Reboot", Children = [Step("Reboot", isReboot: true)] };
        var templates = new Dictionary<string, TemplateConfig>(StringComparer.OrdinalIgnoreCase) { ["Reboot"] = template };
        var id = template.Children[0].NodeId;

        var run = Forecast([new RefConfig { TemplateID = "Reboot" }, new RefConfig { TemplateID = "Reboot" }],
            [Sample("Other", 1, 1, reboot: 180)],
            new() { [(id, 1)] = new StepActual(Now.AddMinutes(-5), Now.AddMinutes(-2), false) },
            templates: templates);

        Assert.Equal([StepState.Done, StepState.Waiting], run.Steps.Select(s => s.State));
        Assert.Equal(EstimateSource.RebootMedian, run.Steps[1].Estimate.Source);
        Assert.Equal(Now.AddSeconds(180), run.ExpectedFinishUtc);
    }

    [Fact]
    public void Forecast_Should_ReportTheActualFinishAndNotRunSteps_When_TheRunIsOver()
    {
        var prep = Step("Prep");
        var run = Forecast([prep, Step("Install")], [Sample("Install", 300, 1)],
            new() { [(prep.NodeId, 1)] = new StepActual(Now.AddMinutes(-30), Now.AddMinutes(-20), false) },
            finished: true);

        Assert.Equal(Now.AddMinutes(-20), run.ExpectedFinishUtc);
        Assert.Equal(StepState.NotRun, run.Steps[1].State);
        Assert.False(run.FinishIsLowerBound);
    }

    [Fact]
    public void Progress_Should_WeighStepsByExpectedTime_When_EstimatesExist()
    {
        var prep = Step("Prep");
        var run = Forecast([prep, Step("Install"), Step("Tests")], [Sample("Prep", 600, 1), Sample("Install", 300, 1), Sample("Tests", 300, 1)],
            new() { [(prep.NodeId, 1)] = new StepActual(Now.AddMinutes(-10), Now, false) });

        Assert.Equal(50, run.ProgressPercent);
    }
}
