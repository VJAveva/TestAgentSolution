using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;
using TestControllerGrpc.Tests.Ui;
using TestControllerGrpc.ViewModels;
using TestControllerGrpc.ViewModels.Execution;
using TestControllerGrpc.Views;

namespace TestControllerGrpc.Tests.Timeline;

/// <summary>Timeline Part 2b: the WPF view's layout rules and view model.</summary>
public sealed class RunTimelineViewTests
{
    private static readonly DateTime S = new(2026, 12, 3, 23, 2, 10, DateTimeKind.Utc);
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private static TimelineBar Bar(StepState kind, DateTime? start, DateTime? end, double? expected = null,
        string step = "Execute RDI", string agent = "warmgr", int? exit = null, bool reboot = false,
        DateTime? rebootSent = null, DateTime? backOnline = null) =>
        new("n1#1", "n1", 1, agent, step, "", kind, start, end, expected, expected is null ? 0 : 5,
            expected is null ? EstimateSource.None : EstimateSource.SameAgent, expected is null && kind == StepState.Waiting,
            0, exit, null, reboot, rebootSent, backOnline, null);

    private static readonly TimelineScale OnePxPerSecond = new(S, S.AddHours(1), 1);

    // ── Geometry ─────────────────────────────────────────────────────

    [Fact]
    public void Geometry_Should_SplitElapsedAndExpectedRemaining_When_RunningUnderItsEstimate()
    {
        var g = TimelineLayout.Geometry(Bar(StepState.Running, S.AddSeconds(100), null, 600), OnePxPerSecond, S.AddSeconds(400));

        Assert.Equal((100d, 300d, 300d, 300d, 0d, 600d), (g.X, g.MainWidth, g.RemainX, g.RemainWidth, g.OverWidth, g.Width));
    }

    [Fact]
    public void Geometry_Should_ShowTheTimeOverTheEstimate_When_RunningPastIt()
    {
        var g = TimelineLayout.Geometry(Bar(StepState.Running, S.AddSeconds(100), null, 600), OnePxPerSecond, S.AddSeconds(900));

        Assert.Equal((600d, 600d, 200d, 0d, 800d), (g.MainWidth, g.OverX, g.OverWidth, g.RemainWidth, g.Width));
    }

    [Fact]
    public void Geometry_Should_KeepTheMinimumWidth_When_AStepIsTooShortToSee()
    {
        var scale = OnePxPerSecond with { PixelsPerSecond = 0.1 };

        var g = TimelineLayout.Geometry(Bar(StepState.Done, S, S.AddSeconds(1)), scale, S.AddHours(1));

        Assert.Equal(TimelineLayout.MinBarWidth, g.MainWidth);
        Assert.Equal(TimelineLayout.MinBarWidth, g.Width);
    }

    [Fact]
    public void Geometry_Should_DrawNothing_When_TheStepWasSkipped()
    {
        Assert.Equal(BarGeometry.None, TimelineLayout.Geometry(Bar(StepState.Skipped, S, S), OnePxPerSecond, S));
    }

    [Fact]
    public void Geometry_Should_MarkTheRebootWindow_When_TheAgentIsRebooting()
    {
        var bar = Bar(StepState.Running, S, null, 900, reboot: true, rebootSent: S.AddSeconds(60));

        var g = TimelineLayout.Geometry(bar, OnePxPerSecond, S.AddSeconds(300));

        Assert.Equal((60d, 240d), (g.RebootX, g.RebootWidth));
    }

    // ── Axis ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(900, 900, 5)]       // 15 min in 900 px: 1 min would be 60 px apart
    [InlineData(4 * 3600, 900, 30)] // 4 h in 900 px
    [InlineData(60, 1200, 1)]
    public void TickStepMinutes_Should_KeepLabelsAtLeast80PxApart_When_Zoomed(double visibleSeconds, double viewport, int expected)
    {
        Assert.Equal(expected, TimelineLayout.TickStepMinutes(viewport / visibleSeconds));
    }

    [Fact]
    public void Ticks_Should_LandOnWholeSteps_When_TheWindowStartsMidStep()
    {
        var ticks = TimelineLayout.Ticks(new TimelineScale(S, S.AddMinutes(20), 1), Utc);

        Assert.Equal(["23:05", "23:10", "23:15", "23:20"], ticks.Select(t => t.Label));
        Assert.Equal(170, ticks[0].X);
    }

    // ── Texts ────────────────────────────────────────────────────────

    [Fact]
    public void RowText_Should_DescribeTheRunningStep_When_TheAgentIsBusy()
    {
        var bar = Bar(StepState.Running, S, null, 24 * 60);
        var row = new TimelineRow("warmgr", false, true, RowState.Running, bar.Id);

        Assert.Equal("Execute RDI · 8m of ~24m · ~16m left", TimelineLayout.RowText(row, bar, S.AddMinutes(8), true, Utc));
        Assert.Equal("Execute RDI · 28m of ~24m · 4m over", TimelineLayout.RowText(row, bar, S.AddMinutes(28), true, Utc));
        Assert.Equal("Execute RDI · 8m · estimate unavailable", TimelineLayout.RowText(row, bar, S.AddMinutes(8), false, Utc));
    }

    [Fact]
    public void RowText_Should_NameTheNextStep_When_TheAgentIsWaiting()
    {
        var row = new TimelineRow("Controller", true, true, RowState.Waiting, "n1#1");

        var estimated = TimelineLayout.RowText(row, Bar(StepState.Waiting, S.AddMinutes(44), S.AddMinutes(45), 30, "Sending Email"), S, true, Utc);
        var unknown = TimelineLayout.RowText(row, Bar(StepState.Waiting, S.AddMinutes(44), S.AddMinutes(44), null, "Sending Email"), S, true, Utc);

        Assert.Equal("Idle · next: Sending Email ~23:46", estimated);
        Assert.Equal("Idle · next: Sending Email ≥ 23:46", unknown);
    }

    [Fact]
    public void RowText_Should_ShowTheExitCode_When_TheLastStepFailed()
    {
        var row = new TimelineRow("warmhist", false, true, RowState.Failed, "n1#1");

        Assert.Equal("Install build failed (exit 1603)",
            TimelineLayout.RowText(row, Bar(StepState.Failed, S, S.AddMinutes(15), step: "Install build", exit: 1603), S, true, Utc));
    }

    private static RunTimeline Model(bool running, bool lowerBound = false, int unestimated = 0, bool available = true,
        params TimelineBar[] bars) =>
        new(new TimelineHeader("s1", "WARM", running ? "Running" : "Succeeded", running, "Build 42", S,
                running ? null : S.AddMinutes(60), S.AddMinutes(65), lowerBound, unestimated, 3, 8, 1, 40,
                new ProgressSplit(30, 10, 20, 40)),
            [new TimelineRow("Controller", true, true, RowState.Waiting, null), new TimelineRow("warmgr", false, true, RowState.Running, "n1#1")],
            bars, available, S);

    [Fact]
    public void Header_Should_ShowALowerBound_When_StepsHaveNoEstimate()
    {
        var h = TimelineLayout.Header(Model(true, lowerBound: true, unestimated: 2), S.AddMinutes(10), Utc);

        Assert.Equal(("10:00", "≥ 00:07", "2 steps without estimate", "≥ ~55m"), (h.Elapsed, h.Finish, h.FinishNote, h.Remaining));
    }

    [Fact]
    public void Header_Should_SayEstimateUnavailable_When_TheHostHasNoHistory()
    {
        var h = TimelineLayout.Header(Model(true, available: false), S.AddMinutes(10), Utc);

        Assert.Equal(("—", "—", "estimate unavailable"), (h.Remaining, h.Finish, h.FinishNote));
    }

    [Fact]
    public void Header_Should_ShowTheActualFinish_When_TheRunIsOver()
    {
        var h = TimelineLayout.Header(Model(false), S.AddHours(5), Utc);

        Assert.Equal(("1:00:00", "—", "00:02", "finished"), (h.Elapsed, h.Remaining, h.Finish, h.FinishNote));
    }

    [Fact]
    public void OverBadge_Should_ShowTheOverrun_When_AFinishedStepTookLongerThanExpected()
    {
        Assert.Equal("+8m", TimelineLayout.OverBadge(Bar(StepState.Done, S, S.AddMinutes(32), 24 * 60)));
        Assert.Equal("", TimelineLayout.OverBadge(Bar(StepState.Done, S, S.AddMinutes(20), 24 * 60)));
        Assert.Equal("", TimelineLayout.OverBadge(Bar(StepState.Running, S, S.AddMinutes(32), 24 * 60)));
    }

    // ── View model ───────────────────────────────────────────────────

    private sealed class Fixture
    {
        public readonly ExecutionSessionManager Sessions = new();
        public readonly FixedClock Clock;
        public readonly ExecutionSession Running;
        public readonly ActionExecutionResult RunningStep;

        public Fixture()
        {
            Sessions.BeginSession("Finished", "Renamed", new(), [], "done");
            Sessions.CompleteSession("done");

            var prep = new ActionConfig { Tag = "Prep", Type = ActionType.RunRemoteCommand, AgentName = "agentA", Command = "cmd" };
            var mail = new ActionConfig { Tag = "Mail", Type = ActionType.SendMail };
            Running = Sessions.BeginSession("WARM", "Renamed", new(), [prep, mail], "live");
            Clock = new FixedClock(Running.StartedUtc.AddMinutes(5));
            RunningStep = new ActionExecutionResult
            {
                ActionTag = "Prep", AgentName = "agentA", NodeId = prep.NodeId, OriginalNode = prep, StartedUtc = Running.StartedUtc.AddMinutes(1),
            };
            Sessions.BeginAction("live", RunningStep);
        }

        public RunTimelineVM Vm() => new(
            new RunTimelineService(Sessions, new UnavailableDurationEstimator(), Clock), null,
            System.Windows.Threading.Dispatcher.CurrentDispatcher, () => ["agentA", "jvgr1"], Clock, Utc, startTimers: false);
    }

    [Fact]
    public async Task ReloadAsync_Should_SelectTheRunningRunAndListItsAgents_When_RunsExist()
    {
        var f = new Fixture();
        using var vm = f.Vm();

        await vm.ReloadAsync();

        Assert.Equal("live", vm.SelectedRun?.SessionId);
        Assert.Equal(["live", "done"], vm.Runs.Select(r => r.SessionId));
        Assert.Equal(["Controller", "agentA"], vm.Rows.Select(r => r.Agent));
        Assert.True(vm.HasRun);
        Assert.True(vm.ShowNow);
        Assert.NotEmpty(vm.Ticks);
        Assert.Equal("Prep", Assert.Single(vm.RunningNow).Step);
    }

    [Fact]
    public async Task OnlyAgentsInRun_Should_AddTheOtherRegisteredAgents_When_TurnedOff()
    {
        var f = new Fixture();
        using var vm = f.Vm();
        await vm.ReloadAsync();

        vm.OnlyAgentsInRun = false;
        await vm.ReloadAsync();

        Assert.Equal(["Controller", "agentA", "jvgr1"], vm.Rows.Select(r => r.Agent));
        Assert.Equal("Not in this run", vm.Rows[2].StatusText);
    }

    [Fact]
    public async Task Tick_Should_GrowTheRunningBarWithoutRebuildingRows_When_TimePasses()
    {
        var f = new Fixture();
        using var vm = f.Vm();
        vm.Zoom = TimelineZoom.Hours4;
        await vm.ReloadAsync();
        var row = vm.Rows[1];
        var bar = Assert.Single(row.Bars);
        var (width, elapsed) = (bar.MainWidth, vm.ElapsedText);

        f.Clock.Now = f.Clock.Now.AddMinutes(10);
        vm.Tick();

        Assert.Same(row, vm.Rows[1]);
        Assert.Same(bar, vm.Rows[1].Bars[0]);
        Assert.True(bar.MainWidth > width, $"{bar.MainWidth} should exceed {width}");
        Assert.NotEqual(elapsed, vm.ElapsedText);
    }

    [Fact]
    public async Task Layout_Should_HideTheNowLine_When_TheRunIsFinished()
    {
        var f = new Fixture();
        using var vm = f.Vm();
        await vm.ReloadAsync();

        vm.SelectedRun = vm.Runs.Single(r => r.SessionId == "done");
        await vm.ReloadAsync();

        Assert.False(vm.ShowNow);
        Assert.Equal("—", vm.RemainingText);
    }

    [Fact]
    public async Task Refresh_Should_KeepTheUsersPick_When_ANewRunStarts()
    {
        var f = new Fixture();
        using var vm = f.Vm();
        await vm.ReloadAsync();
        vm.SelectedRun = vm.Runs.Single(r => r.SessionId == "done");
        await vm.ReloadAsync();

        f.Sessions.BeginSession("Newer", "Renamed", new(), [], "newer");
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal("done", vm.SelectedRun?.SessionId);
        Assert.Contains(vm.Runs, r => r.SessionId == "newer");
    }

    [Fact]
    public void StepZoom_Should_MoveOneStepAndStopAtTheEnds_When_CtrlWheelIsUsed()
    {
        var f = new Fixture();
        using var vm = f.Vm();

        vm.StepZoom(-1);
        var afterIn = vm.Zoom;
        vm.StepZoom(-1); vm.StepZoom(-1); vm.StepZoom(-1);
        var floor = vm.Zoom;
        vm.StepZoom(+1);

        Assert.Equal((TimelineZoom.Hours4, TimelineZoom.Minutes15, TimelineZoom.Hour1), (afterIn, floor, vm.Zoom));
        vm.StepZoom(+1); vm.StepZoom(+1); vm.StepZoom(+1);
        Assert.Equal(TimelineZoom.Fit, vm.Zoom);
    }

    [Fact]
    public async Task ActivateBar_Should_RaiseBarActivatedWithTheRun_When_ABarIsClicked()
    {
        var f = new Fixture();
        using var vm = f.Vm();
        await vm.ReloadAsync();
        TimelineBarVM? activated = null;
        vm.BarActivated += b => activated = b;

        vm.ActivateBarCommand.Execute(vm.Rows[1].Bars[0]);

        Assert.Equal(("live", "agentA"), (activated?.SessionId, activated?.Bar.Agent));
    }

    // ── Smoke: the tab opens and renders the bars ────────────────────

    [Fact]
    public void TimelineTab_Should_OpenAndRenderOneButtonPerBar_When_ARunIsSelected()
    {
        var (bars, names) = WpfTestHost.Run(() =>
        {
            if (!Application.Current.Resources.Contains("BoolToVis"))
                Application.Current.Resources["BoolToVis"] = new BooleanToVisibilityConverter();
            if (!Application.Current.Resources.Contains("NullToCollapsed"))
                Application.Current.Resources["NullToCollapsed"] = new NullToCollapsedConverter();

            var f = new Fixture();
            var timeline = f.Vm();
            timeline.ReloadAsync().GetAwaiter().GetResult();
            var dashboard = ExecutionDashboardVM.CreateForFeed(System.Windows.Threading.Dispatcher.CurrentDispatcher);
            dashboard.Timeline = timeline;

            var window = new ExecutionDashboardWindow { DataContext = dashboard, ShowActivated = false, Left = -10000, Top = -10000 };
            window.Show();
            try
            {
                ((TabItem)window.FindName("TimelineTab")).IsSelected = true;
                window.UpdateLayout();
                var buttons = Descendants(window).OfType<Button>().Where(b => b.DataContext is TimelineBarVM).ToList();
                return (buttons.Count, buttons.Select(b => System.Windows.Automation.AutomationProperties.GetName(b)).ToList());
            }
            finally
            {
                window.AllowClose = true;
                window.Close();
                timeline.Dispose();
            }
        });

        Assert.Equal(2, bars);
        Assert.Contains("Prep on agentA, running", names);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }
}
