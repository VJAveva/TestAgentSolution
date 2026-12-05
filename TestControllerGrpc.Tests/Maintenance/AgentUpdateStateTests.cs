extern alias AgentAlias;

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using TestControllerGrpc.Core.Maintenance;
using Detector = AgentAlias::TestAgentGrpc.Services.WindowsUpdateDetector;

namespace TestControllerGrpc.Tests.Maintenance;

public sealed class AgentUpdateStateTests
{
    private const string Node = "WARMGR";

    // ---- reboot signals -> reasons ------------------------------------------

    [Theory]
    [InlineData(RebootReasons.WindowsUpdate, "Windows Update finished installing")]
    [InlineData(RebootReasons.Cbs, "Windows servicing")]
    [InlineData(RebootReasons.ComputerRename, "Computer rename to NEWNAME")]
    [InlineData(RebootReasons.DomainJoin, "domain join")]
    [InlineData(RebootReasons.UpdateExeVolatile, "in use until a restart")]
    [InlineData(RebootReasons.ConfigMgr, "Configuration Manager")]
    public void From_Should_GiveOnePlainReason_When_OneSignalIsSet(string code, string labelPart)
    {
        var signals = code switch
        {
            RebootReasons.WindowsUpdate => new RebootSignals { WindowsUpdateRebootRequired = true },
            RebootReasons.Cbs => new RebootSignals { CbsRebootPending = true },
            RebootReasons.ComputerRename => new RebootSignals { ActiveComputerName = "WARMGR", PendingComputerName = "NEWNAME" },
            RebootReasons.DomainJoin => new RebootSignals { NetlogonJoinDomain = true },
            RebootReasons.UpdateExeVolatile => new RebootSignals { UpdateExeVolatile = 1 },
            _ => new RebootSignals { ConfigMgrRebootPending = true },
        };

        var reason = Assert.Single(RebootReasons.From(signals));

        Assert.Equal(code, reason.Code);
        Assert.Contains(labelPart, reason.Label, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrEmpty(reason.Source));
    }

    [Fact]
    public void From_Should_ListEveryReason_When_SeveralSignalsAreSet()
    {
        var reasons = RebootReasons.From(new RebootSignals { WindowsUpdateRebootRequired = true, CbsRebootPending = true, NetlogonAvoidSpnSet = true });

        Assert.Equal([RebootReasons.WindowsUpdate, RebootReasons.Cbs, RebootReasons.DomainJoin], reasons.Select(r => r.Code));
    }

    [Fact]
    public void From_Should_IgnorePendingFileRenames_When_NotConfiguredAsAReason()
    {
        // WARMGR had 136 queued renames and no servicing reboot; they are information, not a restart reason.
        Assert.Empty(RebootReasons.From(new RebootSignals { PendingFileRenameCount = 136 }));

        var reason = Assert.Single(RebootReasons.From(new RebootSignals { PendingFileRenameCount = 136, TreatPendingFileRenamesAsReboot = true }));
        Assert.Contains("136", reason.Label);
    }

    [Fact]
    public void From_Should_GiveNoReason_When_NamesMatchAndVolatileFlagIsZero()
    {
        Assert.Empty(RebootReasons.From(new RebootSignals
        {
            ActiveComputerName = "WARMGR",
            PendingComputerName = "warmgr",
            UpdateExeVolatile = 0,
            ConfigMgrRebootPending = false,
        }));
    }

    // ---- HRESULT -> meaning -----------------------------------------------

    [Theory]
    [InlineData("0x8024402C", "proxy/DNS")]
    [InlineData("0x80244022", "busy")]
    [InlineData("0x8024401C", "did not answer in time")]
    [InlineData("0x80070005", "HRESULT 0x80070005 (see log)")]
    public void Describe_Should_GiveThePlainMeaning_When_GivenAnHresult(string hresult, string expected)
    {
        Assert.Contains(expected, WindowsUpdateErrors.Describe(hresult, "raw"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScanFailed_Should_KeepTheHresultAndItsMeaning_When_TheSearchThrowsACOMError()
    {
        var outcome = Detector.ScanFailed(NullLogger.Instance, new COMException("raw", unchecked((int)0x8024402C)), null);

        Assert.Equal("0x8024402C", outcome.Hresult);
        Assert.Contains("proxy/DNS", outcome.Error);
    }

    // ---- update classification --------------------------------------------

    [Theory]
    [InlineData("Security Updates", UpdateClassification.Security)]
    [InlineData("Critical Updates", UpdateClassification.Critical)]
    [InlineData("Definition Updates", UpdateClassification.Other)]
    public void Classification_Should_MapTheCategoryName_When_Given(string name, string expected)
    {
        Assert.Equal(expected, UpdateClassification.From([name]));
    }

    // ---- what reaches the controller ----------------------------------------

    [Fact]
    public void Payload_Should_CarryScanStatusAndDetailsToTheStore_When_TheAgentReports()
    {
        // The reporter used to drop ScanStatus/ScanError, so every agent showed "scan not proven".
        var status = new WindowsUpdateStatusDto
        {
            RebootRequired = true,
            PendingCount = 0,
            ScanStatus = UpdateScanStatus.Ok,
            LastScanUtc = DateTimeOffset.UtcNow,
            Details = new UpdateCheckDetails
            {
                RebootReasons = RebootReasons.From(new RebootSignals { CbsRebootPending = true }),
                PendingFileRenames = new PendingFileRenames(136, [@"C:\Windows\Temp\a.dll"]),
                UpdateSource = "WSUS http://devlkfwsusmag01:8530",
                Machine = new AgentMachineInfo { OsBuild = "20348.2849", SessionId = 1 },
            },
        };
        var payload = WindowsUpdatePayload.From(MaintenanceEventKind.RebootRequired, MaintenanceEventSource.StartupSnapshot,
            status, status.Items, DateTimeOffset.UtcNow);
        var json = System.Text.Json.JsonSerializer.Serialize(payload, WindowsUpdateEventMapper.JsonOptions);

        var store = new NodeUpdateStatusStore();
        store.Apply(WindowsUpdateEventMapper.TryMap(Node, json, DateTimeOffset.UtcNow)!);
        var stored = store.Get(Node)!;

        Assert.Equal(UpdateScanStatus.Ok, stored.ScanStatus);
        Assert.Equal(RebootReasons.Cbs, Assert.Single(stored.Details!.RebootReasons).Code);
        Assert.Equal(136, stored.Details.PendingFileRenames!.Count);
        Assert.Equal("WSUS http://devlkfwsusmag01:8530", stored.Details.UpdateSource);
        Assert.True(stored.Details.Machine!.Interactive);
    }

    // ---- derived state ------------------------------------------------------

    private static NodeUpdateStatus Status(
        WindowsUpdateState state = WindowsUpdateState.UpToDate, UpdateScanStatus scan = UpdateScanStatus.Ok,
        int? pending = 0, string? error = null, UpdateCheckDetails? details = null, params UpdateItemDto[] items) => new()
    {
        NodeId = Node,
        State = state,
        LastSource = MaintenanceEventSource.StartupSnapshot,
        ScanStatus = scan,
        PendingCount = pending,
        ScanError = error,
        Details = details ?? new UpdateCheckDetails(),
        Items = items,
    };

    private static UpdateCheckDetails Reasons(params RebootSignals[] signals) =>
        new() { RebootReasons = signals.SelectMany(RebootReasons.From).ToList() };

    public static TheoryData<string, NodeUpdateStatus?, bool, AgentUpdateKind, string> Table => new()
    {
        { "offline", Status(), false, AgentUpdateKind.Offline, "offline" },
        { "never reported", null, true, AgentUpdateKind.NotReported, "No report since the controller started" },
        { "older agent", Status(WindowsUpdateState.Unknown, UpdateScanStatus.Unknown, null) with { Details = null },
            true, AgentUpdateKind.NotReported, "older build" },
        { "scan failed", Status(scan: UpdateScanStatus.Failed, pending: null, error: "Cannot reach the update server (0x8024402C)."),
            true, AgentUpdateKind.ScanFailed, "Scan failed: Cannot reach the update server (0x8024402C)." },
        { "reboot", Status(WindowsUpdateState.RebootRequired, details: Reasons(new RebootSignals { CbsRebootPending = true })),
            true, AgentUpdateKind.RebootRequired, "Restart needed: Windows servicing" },
        { "reboot + failed scan", Status(WindowsUpdateState.RebootRequired, UpdateScanStatus.Failed, null,
                details: Reasons(new RebootSignals { WindowsUpdateRebootRequired = true })),
            true, AgentUpdateKind.RebootRequired, "(update search also failed)" },
        { "pending", Status(WindowsUpdateState.UpdatePending, pending: 3, items:
            [new UpdateItemDto { KbId = "KB1", Classification = UpdateClassification.Security }, new UpdateItemDto { KbId = "KB2", Classification = UpdateClassification.Other }]),
            true, AgentUpdateKind.UpdatesPending, "3 update(s) pending, 1 security/critical" },
        { "up to date", Status(), true, AgentUpdateKind.UpToDate, "No updates pending" },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Derive_Should_GiveOneStateWithAPlainReason_When_GivenAStatus(
        string _, NodeUpdateStatus? status, bool online, AgentUpdateKind expected, string reasonPart)
    {
        var verdict = AgentUpdateState.Derive(status, online);

        Assert.Equal(expected, verdict.Kind);
        Assert.Contains(reasonPart, verdict.Reason, StringComparison.OrdinalIgnoreCase);
    }
}
