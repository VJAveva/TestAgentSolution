using System.IO;
using TestControllerGrpc.Core.Maintenance;
using TestControllerGrpc.ViewModels.AgentWorkspace;

namespace TestControllerGrpc.Tests.Maintenance;

public sealed class UpdateReportStoreTests : IDisposable
{
    private const string Node = "WARMGR";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "upd-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private string FilePath => Path.Combine(_dir, "update-reports.json");

    private static NodeMaintenanceEventDto Report(
        DateTimeOffset at, bool reboot = false, int pending = 0, DateTimeOffset? checkedUtc = null) => new()
    {
        NodeId = Node,
        Kind = reboot ? MaintenanceEventKind.RebootRequired : MaintenanceEventKind.RebootCleared,
        Source = MaintenanceEventSource.StartupSnapshot,
        DetectedUtc = at,
        Status = new WindowsUpdateStatusDto
        {
            RebootRequired = reboot,
            PendingCount = pending,
            ScanStatus = UpdateScanStatus.Ok,
            Details = new UpdateCheckDetails
            {
                CheckedUtc = checkedUtc ?? at,
                RebootReasons = reboot ? RebootReasons.From(new RebootSignals { CbsRebootPending = true }) : [],
            },
        },
    };

    [Fact]
    public void Apply_Should_UseTheAgentsCheckTime_When_TheReportCarriesOne()
    {
        var store = new NodeUpdateStatusStore();
        var checkedAt = new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero);

        store.Apply(Report(checkedAt.AddMinutes(1), checkedUtc: checkedAt));

        Assert.Equal(checkedAt, store.Get(Node)!.ProbeUtc);
    }

    [Fact]
    public void Apply_Should_AddHistoryOnlyWhenTheStateChanges_When_ReportsRepeat()
    {
        var store = new NodeUpdateStatusStore();
        var t = new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero);

        store.Apply(Report(t));
        store.Apply(Report(t.AddHours(1)));
        store.Apply(Report(t.AddHours(2)));
        store.Apply(Report(t.AddHours(3), reboot: true));

        var history = store.Get(Node)!.History;
        Assert.Equal([AgentUpdateKind.UpToDate, AgentUpdateKind.RebootRequired], history.Select(h => h.Kind));
        Assert.Equal(t.AddHours(3), history[^1].AtUtc);
        Assert.Contains("Windows servicing", history[^1].Reason);
    }

    [Fact]
    public void Apply_Should_KeepOnlyTheLatestChanges_When_HistoryOverflows()
    {
        var store = new NodeUpdateStatusStore();
        var t = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < NodeUpdateStatusStore.HistoryLimit + 10; i++)
            store.Apply(Report(t.AddMinutes(i), reboot: i % 2 == 0));

        var history = store.Get(Node)!.History;
        Assert.Equal(NodeUpdateStatusStore.HistoryLimit, history.Count);
        Assert.Equal(t.AddMinutes(NodeUpdateStatusStore.HistoryLimit + 9), history[^1].AtUtc);
    }

    [Fact]
    public void Store_Should_ShowTheLastReport_When_ReopenedAfterARestart()
    {
        var t = new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero);
        new NodeUpdateStatusStore(FilePath).Apply(Report(t, reboot: true));

        var reopened = new NodeUpdateStatusStore(FilePath).Get(Node);

        Assert.NotNull(reopened);
        Assert.Equal(WindowsUpdateState.RebootRequired, reopened!.State);
        Assert.Equal(t, reopened.ProbeUtc);
        Assert.Equal(RebootReasons.Cbs, Assert.Single(reopened.Details!.RebootReasons).Code);
        Assert.Single(reopened.History);
    }

    [Fact]
    public void Store_Should_StartEmptyAndSayWhy_When_TheSavedFileIsCorrupt()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not json");
        var warnings = new List<string>();

        var store = new NodeUpdateStatusStore(FilePath, warnings.Add);

        Assert.Empty(store.GetAll());
        Assert.Contains(FilePath, Assert.Single(warnings));
    }

    // ---- what the panel row shows ---------------------------------------------

    private static NodeUpdateStatus Reported(TimeSpan ago) => new()
    {
        NodeId = Node,
        State = WindowsUpdateState.UpToDate,
        LastSource = MaintenanceEventSource.StartupSnapshot,
        ScanStatus = UpdateScanStatus.Ok,
        PendingCount = 0,
        LastReportUtc = DateTimeOffset.UtcNow,
        ProbeUtc = DateTimeOffset.UtcNow - ago,
    };

    [Theory]
    [InlineData(2, false, "2 h ago")]
    [InlineData(23, false, "23 h ago")]
    [InlineData(25, true, "1 d ago")]
    public void Row_Should_FlagStaleOnlyAfterADay_When_JudgedOnTheAgentsCheckTime(int hoursAgo, bool stale, string age)
    {
        // Agents report hourly; the old 10-minute rule marked healthy agents "Not reporting" between reports.
        var row = new NodeUpdateRowVM(Node, Reported(TimeSpan.FromHours(hoursAgo)));

        Assert.Equal(stale, row.IsStale);
        Assert.Equal(age, row.LastReport);
    }

    [Fact]
    public void Row_Should_ShowOffline_When_TheAgentIsNotHealthy()
    {
        var row = new NodeUpdateRowVM(Node, Reported(TimeSpan.FromHours(1)), online: false);

        Assert.Equal(AgentUpdateKind.Offline, row.UpdateKind);
        Assert.Contains("offline", row.UpdateReason, StringComparison.OrdinalIgnoreCase);
    }
}
