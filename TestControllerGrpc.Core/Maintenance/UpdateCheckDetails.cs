namespace TestControllerGrpc.Core.Maintenance;

/// <summary>
/// Extra facts the agent's update check sends with every report: machine state, every reboot reason found,
/// pending file renames (information only), the update source and the last install. Null from older agents.
/// </summary>
public sealed record UpdateCheckDetails
{
    public DateTimeOffset CheckedUtc { get; init; }
    public AgentMachineInfo? Machine { get; init; }

    /// <summary>Every reboot signal that is set; empty when no restart is needed.</summary>
    public IReadOnlyList<RebootReason> RebootReasons { get; init; } = [];

    /// <summary>Files queued for replacement at next boot. Shown in details; not a reboot reason by default.</summary>
    public PendingFileRenames? PendingFileRenames { get; init; }

    /// <summary>"WSUS http://server:8530" or "Microsoft Update".</summary>
    public string? UpdateSource { get; init; }

    public DateTimeOffset? LastInstalledUtc { get; init; }
    public string? LastInstalledTitle { get; init; }
    public string? LastInstalledKb { get; init; }

    /// <summary>"0x8024402C" when the search failed with a COM error; the plain meaning is in ScanError.</summary>
    public string? ScanHresult { get; init; }

    /// <summary>Signals that could not be read, e.g. "ConfigMgr: access denied (0x80041003)".</summary>
    public IReadOnlyList<string> CheckErrors { get; init; } = [];
}

public sealed record AgentMachineInfo
{
    public string OsCaption { get; init; } = "";
    public string OsBuild { get; init; } = "";
    public DateTimeOffset? LastBootUtc { get; init; }
    public long? FreeDiskCBytes { get; init; }
    public string AgentAccount { get; init; } = "";
    public int SessionId { get; init; }
    public string AgentVersion { get; init; } = "";

    /// <summary>Session 0 is the service session; anything else is an interactive logon.</summary>
    public bool Interactive => SessionId != 0;
}

public sealed record RebootReason(string Code, string Label, string Source);

public sealed record PendingFileRenames(int Count, IReadOnlyList<string> Sample);

/// <summary>Raw reboot signals as read from the registry and ConfigMgr. Null means "could not be read".</summary>
public sealed record RebootSignals
{
    public bool CbsRebootPending { get; init; }
    public bool WindowsUpdateRebootRequired { get; init; }
    public string? ActiveComputerName { get; init; }
    public string? PendingComputerName { get; init; }
    public bool NetlogonJoinDomain { get; init; }
    public bool NetlogonAvoidSpnSet { get; init; }
    public int? UpdateExeVolatile { get; init; }
    public bool? ConfigMgrRebootPending { get; init; }
    public int PendingFileRenameCount { get; init; }
    public bool TreatPendingFileRenamesAsReboot { get; init; }
}

public static class RebootReasons
{
    public const string Cbs = "Cbs";
    public const string WindowsUpdate = "WindowsUpdate";
    public const string ComputerRename = "ComputerRename";
    public const string DomainJoin = "DomainJoin";
    public const string UpdateExeVolatile = "UpdateExeVolatile";
    public const string ConfigMgr = "ConfigMgr";
    public const string PendingFileRenames = "PendingFileRenames";

    public static IReadOnlyList<RebootReason> From(RebootSignals s)
    {
        var reasons = new List<RebootReason>();
        if (s.WindowsUpdateRebootRequired)
            reasons.Add(new(WindowsUpdate, "Windows Update finished installing and needs a restart",
                @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"));
        if (s.CbsRebootPending)
            reasons.Add(new(Cbs, "Windows servicing finished a change and needs a restart",
                @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"));
        if (!string.IsNullOrEmpty(s.ActiveComputerName) && !string.IsNullOrEmpty(s.PendingComputerName)
            && !string.Equals(s.ActiveComputerName, s.PendingComputerName, StringComparison.OrdinalIgnoreCase))
            reasons.Add(new(ComputerRename, $"Computer rename to {s.PendingComputerName} takes effect after a restart",
                @"HKLM\SYSTEM\CurrentControlSet\Control\ComputerName (ActiveComputerName vs ComputerName)"));
        if (s.NetlogonJoinDomain || s.NetlogonAvoidSpnSet)
            reasons.Add(new(DomainJoin, "A domain join takes effect after a restart",
                @"HKLM\SYSTEM\CurrentControlSet\Services\Netlogon (JoinDomain / AvoidSpnSet)"));
        if (s.UpdateExeVolatile is { } flag && flag != 0)
            reasons.Add(new(UpdateExeVolatile, "An installer replaced files that are in use until a restart",
                @"HKLM\SOFTWARE\Microsoft\Updates\UpdateExeVolatile"));
        if (s.ConfigMgrRebootPending == true)
            reasons.Add(new(ConfigMgr, "Configuration Manager reports a pending restart",
                "CCM_ClientUtilities.DetermineIfRebootPending"));
        if (s.TreatPendingFileRenamesAsReboot && s.PendingFileRenameCount > 0)
            reasons.Add(new(PendingFileRenames, $"{s.PendingFileRenameCount} file(s) are queued for replacement at next boot",
                @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\PendingFileRenameOperations"));
        return reasons;
    }
}

public static class UpdateClassification
{
    public const string Security = "Security";
    public const string Critical = "Critical";
    public const string Other = "Other";

    /// <summary>Maps WUA "UpdateClassification" category names to Security / Critical / Other.</summary>
    public static string From(IEnumerable<string> classificationNames)
    {
        var names = classificationNames.ToList();
        if (names.Any(n => n.Contains("Security", StringComparison.OrdinalIgnoreCase))) return Security;
        if (names.Any(n => n.Contains("Critical", StringComparison.OrdinalIgnoreCase))) return Critical;
        return Other;
    }

    /// <summary>WUA InstallationBehavior.RebootBehavior: 0 never, 1 always, 2 can request.</summary>
    public static string RebootBehavior(int value) => value switch
    {
        0 => "No restart",
        1 => "Restart required",
        2 => "May need a restart",
        _ => "Unknown",
    };
}
