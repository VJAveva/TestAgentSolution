using System.Windows.Threading;
using Moq;
using TestControllerGrpc.Core.Maintenance;
using TestControllerGrpc.Services;
using TestControllerGrpc.ViewModels.AgentWorkspace;

namespace TestControllerGrpc.Tests.Maintenance;

public class UpdatesPanelTests
{
    private static NodeMaintenanceEventDto Event(string node, WindowsUpdateStatusDto status) => new()
    {
        NodeId = node,
        Kind = status.RebootRequired ? MaintenanceEventKind.RebootRequired : MaintenanceEventKind.UpdatePending,
        Source = MaintenanceEventSource.RegistryPoll,
        Status = status,
        DetectedUtc = DateTimeOffset.UtcNow,
    };

    private static WindowsUpdateStatusDto Reboot() => new() { RebootRequired = true, ScanStatus = UpdateScanStatus.Ok, PendingCount = 0 };

    private static UpdateItemDto Item(string kb, string cls) =>
        new() { KbId = kb, Title = kb + " title", Result = "Pending", Classification = cls };

    private static (FleetUpdatesVM Vm, Mock<IFleetMaintenanceService> Maintenance) Build(
        NodeUpdateStatusStore store, string[] agents, string[]? offline = null, Dictionary<string, string>? pipelines = null)
    {
        var dispatcher = new Mock<IAgentGrpcDispatcher>();
        dispatcher.Setup(d => d.RegisteredAgents).Returns(agents);
        dispatcher.Setup(d => d.GetAgentHealth(It.IsAny<string>())).Returns((string n) =>
            new AgentHealthState { AgentName = n, IsHealthy = offline?.Contains(n) != true });
        var maintenance = new Mock<IFleetMaintenanceService>();
        maintenance.Setup(m => m.StartRebootAsync(It.IsAny<RebootRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
        var vm = new FleetUpdatesVM(dispatcher.Object, Dispatcher.CurrentDispatcher, store, maintenance: maintenance.Object,
            startAgeTimer: false, pipelineOf: n => pipelines is not null && pipelines.TryGetValue(n, out var p) ? p : null);
        return (vm, maintenance);
    }

    private static NodeUpdateStatusStore Fleet()
    {
        var store = new NodeUpdateStatusStore();
        store.Apply(Event("REBOOT1", Reboot()));
        store.Apply(Event("PENDING1", new() { ScanStatus = UpdateScanStatus.Ok, PendingCount = 2, Items = [Item("KB1", "Security"), Item("KB2", "Other")] }));
        store.Apply(Event("CLEAN1", new() { ScanStatus = UpdateScanStatus.Ok, PendingCount = 0 }));
        store.Apply(Event("FAILED1", new() { ScanStatus = UpdateScanStatus.Failed, ScanError = "0x8024402C cannot reach update server" }));
        store.Apply(Event("OFF1", Reboot()));
        return store;
    }

    private static readonly string[] Agents = ["REBOOT1", "PENDING1", "CLEAN1", "FAILED1", "SILENT1", "OFF1"];

    [Fact]
    public void Tiles_Should_AddUpToTheAgentCount_When_AgentsAreInEveryState()
    {
        using var vm = Build(Fleet(), Agents, offline: ["OFF1"]).Vm;

        Assert.Equal(
            ["Up to date", "Updates pending", "Reboot required", "Scan failed", "Not reported", "Offline"],
            vm.Tiles.Select(t => t.Label));
        Assert.All(vm.Tiles, t => Assert.Equal(1, t.Count));
        Assert.Equal(vm.Rows.Count, vm.Tiles.Sum(t => t.Count));
    }

    [Fact]
    public void SelectTile_Should_FilterTheTableAndClearOnASecondClick_When_ATileIsClicked()
    {
        using var vm = Build(Fleet(), Agents, offline: ["OFF1"]).Vm;

        vm.SelectTileCommand.Execute(AgentUpdateKind.ScanFailed);

        Assert.Equal("FAILED1", Assert.Single(vm.FilteredRows).AgentName);
        Assert.True(vm.Tiles.Single(t => t.Kind == AgentUpdateKind.ScanFailed).IsSelected);

        vm.SelectTileCommand.Execute(AgentUpdateKind.ScanFailed);

        Assert.Equal(Agents.Length, vm.FilteredRows.Count);
        Assert.DoesNotContain(vm.Tiles, t => t.IsSelected);
    }

    [Theory]
    [InlineData(AgentUpdateKind.RebootRequired, true, null, null)]
    [InlineData(AgentUpdateKind.RebootRequired, true, "Sanity", "Busy: pipeline Sanity holds this agent")]
    [InlineData(AgentUpdateKind.RebootRequired, false, null, "Agent is offline")]
    [InlineData(AgentUpdateKind.UpToDate, true, null, "No restart is needed")]
    public void RebootBlockedReason_Should_NameWhyRebootIsNotOffered_When_ItIsNot(
        AgentUpdateKind kind, bool online, string? pipeline, string? expected) =>
        Assert.Equal(expected, AgentUpdateState.RebootBlockedReason(kind, online, pipeline));

    [Fact]
    public void Row_Should_DisableRebootWithThePipelineName_When_APipelineHoldsTheAgent()
    {
        var store = new NodeUpdateStatusStore();
        store.Apply(Event("REBOOT1", Reboot()));
        using var vm = Build(store, ["REBOOT1"], pipelines: new() { ["REBOOT1"] = "SP2026 Sanity" }).Vm;

        var row = Assert.Single(vm.Rows);
        Assert.False(row.CanReboot);
        Assert.Equal("Busy: pipeline SP2026 Sanity holds this agent", row.RebootToolTip);
        Assert.Equal("SP2026 Sanity", row.PipelineText);
        Assert.False(vm.CanRebootAllReady);
    }

    [Fact]
    public async Task RebootNode_Should_NotReboot_When_APipelineTookTheAgentAfterTheRowWasBuilt()
    {
        var store = new NodeUpdateStatusStore();
        store.Apply(Event("REBOOT1", Reboot()));
        var pipelines = new Dictionary<string, string>();
        var (vm, maintenance) = Build(store, ["REBOOT1"], pipelines: pipelines);
        using var _ = vm;
        Assert.True(vm.Rows[0].CanReboot);

        pipelines["REBOOT1"] = "Sanity";
        await vm.RebootNodeCommand.ExecuteAsync("REBOOT1");

        maintenance.Verify(m => m.StartRebootAsync(It.IsAny<RebootRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RebootAllReady_Should_RebootOnlyIdleOnlineAgentsThatNeedARestart_When_Confirmed()
    {
        var store = Fleet();
        store.Apply(Event("BUSY1", Reboot()));
        var (vm, maintenance) = Build(store, [.. Agents, "BUSY1"], offline: ["OFF1"], pipelines: new() { ["BUSY1"] = "Sanity" });
        using var _ = vm;
        string? asked = null;
        vm.Confirm = m => { asked = m; return true; };

        await vm.RebootAllReadyCommand.ExecuteAsync(null);

        Assert.Contains("REBOOT1", asked);
        Assert.DoesNotContain("BUSY1", asked);
        Assert.DoesNotContain("OFF1", asked);
        maintenance.Verify(m => m.StartRebootAsync(It.Is<RebootRequest>(r => r.NodeId == "REBOOT1"), It.IsAny<CancellationToken>()), Times.Once);
        maintenance.Verify(m => m.StartRebootAsync(It.IsAny<RebootRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RebootAllReady_Should_RebootNothing_When_TheOperatorDeclines()
    {
        var (vm, maintenance) = Build(Fleet(), Agents);
        using var _ = vm;
        vm.Confirm = _ => false;

        await vm.RebootAllReadyCommand.ExecuteAsync(null);

        maintenance.Verify(m => m.StartRebootAsync(It.IsAny<RebootRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Row_Should_OfferSnoozeOnlyAndShowSecurityCount_When_StatesDiffer()
    {
        using var vm = Build(Fleet(), Agents).Vm;

        Assert.True(vm.Rows.Single(r => r.AgentName == "REBOOT1").CanSnooze);
        var pending = vm.Rows.Single(r => r.AgentName == "PENDING1");
        Assert.False(pending.CanSnooze);
        Assert.Equal("2 (1 security)", pending.PendingText);
        Assert.Equal("Check now", pending.Action.Label);
    }

    [Fact]
    public void HistoryOrder_Should_PutFailuresFirstAndKeepTheirOrder_When_FailuresFirstIsOn()
    {
        static MaintenanceOperation Op(string node, MaintenanceOperationState state) => new()
        {
            Id = Guid.NewGuid(), NodeId = node, Kind = MaintenanceKind.Reboot, State = state, StartedUtc = DateTimeOffset.UtcNow,
            TriggerSource = MaintenanceTriggerSource.FleetPanel,
        };
        var rows = new[]
        {
            Op("A", MaintenanceOperationState.Succeeded), Op("B", MaintenanceOperationState.Failed),
            Op("C", MaintenanceOperationState.Succeeded), Op("D", MaintenanceOperationState.Cancelled),
        };

        Assert.Equal(["B", "D", "A", "C"], MaintenanceVM.Order(rows, failuresFirst: true).Select(r => r.NodeId));
        Assert.Equal(["A", "B", "C", "D"], MaintenanceVM.Order(rows, failuresFirst: false).Select(r => r.NodeId));
    }
}
