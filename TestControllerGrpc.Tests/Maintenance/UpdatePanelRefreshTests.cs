using System.Text.Json;
using System.Windows.Threading;
using Moq;
using TestAgentGrpc;
using TestControllerGrpc.Core.Maintenance;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels.AgentWorkspace;

namespace TestControllerGrpc.Tests.Maintenance;

/// <summary>Part 2a item 1: a report that keeps the same state must still reach the panel.</summary>
public class UpdatePanelRefreshTests
{
    private static NodeMaintenanceEventDto Report(string node, DateTimeOffset at, UpdateScanStatus scan = UpdateScanStatus.Unknown)
        => new()
        {
            NodeId = node,
            Kind = MaintenanceEventKind.RebootCleared,
            Source = MaintenanceEventSource.RegistryPoll,
            Status = new WindowsUpdateStatusDto { PendingCount = 0, ScanStatus = scan },
            DetectedUtc = at,
        };

    /// <summary>Pumps the dispatcher until the condition holds (the VM coalesces through a 250 ms timer).</summary>
    private static bool PumpUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, _) =>
        {
            if (condition() || DateTime.UtcNow > deadline) frame.Continue = false;
        }, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        return condition();
    }

    [Fact]
    public void Apply_Should_RaiseReportedEveryTime_When_TheStateDoesNotChange()
    {
        var store = new NodeUpdateStatusStore();
        var changed = 0;
        var reported = 0;
        store.Changed += (_, _) => changed++;
        store.Reported += (_, _) => reported++;

        var now = DateTimeOffset.UtcNow;
        store.Apply(Report("WARMGR", now));
        store.Apply(Report("WARMGR", now.AddMinutes(5)));

        Assert.Equal(0, changed);
        Assert.Equal(2, reported);
    }

    [Fact]
    public void Rows_Should_ShowTheReport_When_ItKeepsTheUnknownState()
    {
        var store = new NodeUpdateStatusStore();
        var dispatcher = new Mock<IAgentGrpcDispatcher>();
        dispatcher.Setup(d => d.RegisteredAgents).Returns(["WARMGR"]);
        using var vm = new FleetUpdatesVM(dispatcher.Object, Dispatcher.CurrentDispatcher, store, startAgeTimer: false);
        Assert.Equal("never", vm.Rows.Single().LastReport);

        store.Apply(Report("warmgr", DateTimeOffset.UtcNow));

        Assert.True(PumpUntil(() => vm.Rows.Single().HasReported), "the row never picked up the report");
        Assert.NotEqual("never", vm.Rows.Single().LastReport);
        Assert.Equal(1, vm.ReportingCount);
    }

    [Fact]
    public void Relay_Should_LogTheScanStatus_When_APostureArrives()
    {
        var logger = new Mock<IAppLogger>();
        var relay = new NodeUpdateStatusRelay(Mock.Of<IEventAggregator>(), new NodeUpdateStatusStore(), logger.Object);
        var payload = new WindowsUpdatePayload
        {
            PendingCount = null, ScanStatus = UpdateScanStatus.Failed, ScanError = "0x8024402C", DetectedUtc = DateTimeOffset.UtcNow,
        };

        relay.OnAgentEvent(new ExecutionEventReceivedEvent(new ExecutionEvent
        {
            EventType = ExecutionEventType.EventWindowsUpdate,
            AgentName = "warmgr",
            Detail = JsonSerializer.Serialize(payload, WindowsUpdateEventMapper.JsonOptions),
        }));

        logger.Verify(l => l.Info("WindowsUpdate", It.Is<string>(m =>
            m.Contains("Posture for warmgr") && m.Contains("pending=-") && m.Contains("scan=Failed") && m.Contains("0x8024402C"))));
    }
}
