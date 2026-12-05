using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using TestControllerGrpc.Core.Maintenance;

namespace TestAgentGrpc.Services;

/// <summary>
/// Detects this node's Windows Update posture and hands it to <see cref="WindowsUpdateReporter"/> (spec Prompt 14).
/// Two detection paths feed one merge point: an event-log subscription for install activity, and a registry poller
/// for the authoritative reboot-required level state. Neither may ever take the agent down — if the event-log
/// subscription is unavailable (access denied, channel missing) the poller alone still reports posture.
/// </summary>
public sealed class WindowsUpdateDetector : BackgroundService
{
    private const string UpdateChannel = "Microsoft-Windows-WindowsUpdateClient/Operational";

    private const string UpdateQuery =
        "*[System[Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] " +
        "and (EventID=19 or EventID=20 or EventID=43 or EventID=44)]]";

    private readonly WindowsUpdateReporter _reporter;
    private readonly WindowsUpdateSettings _settings;
    private readonly ILogger<WindowsUpdateDetector> _logger;

    private readonly object _stateGate = new();
    private EventLogWatcher? _watcher;
    private bool? _lastRebootRequired;
    private DateTimeOffset? _lastInstallUtc;
    private WindowsUpdateStatusDto _current = new();

    public WindowsUpdateDetector(
        WindowsUpdateReporter reporter,
        IOptions<WindowsUpdateSettings> settings,
        ILogger<WindowsUpdateDetector> logger)
    {
        _reporter = reporter;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>The node's complete current posture — what a startup snapshot sends, changed or not.</summary>
    public WindowsUpdateStatusDto CurrentStatus
    {
        get { lock (_stateGate) return _current; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_settings.Enabled)
        {
            _logger.LogInformation("Windows Update detection disabled by configuration.");
            return;
        }

        try { await Task.Delay(TimeSpan.FromSeconds(_settings.StartupDelaySeconds), stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        if (_settings.WatchEventLog)
            TryStartEventLogWatcher();

        var lastSnapshot = DateTimeOffset.MinValue;
        var pollInterval = TimeSpan.FromSeconds(Math.Max(30, _settings.PollIntervalSeconds));
        var snapshotInterval = TimeSpan.FromSeconds(Math.Max(60, _settings.SnapshotIntervalSeconds));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var dueForSnapshot = DateTimeOffset.UtcNow - lastSnapshot >= snapshotInterval;
                await PollAsync(dueForSnapshot, stoppingToken).ConfigureAwait(false);
                if (dueForSnapshot) lastSnapshot = DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "Windows Update scan failed; will retry next interval."); }

            try { await Task.Delay(pollInterval, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public override void Dispose()
    {
        try { _watcher?.Dispose(); } catch { /* shutting down */ }
        base.Dispose();
    }

    private async Task PollAsync(bool forceSnapshot, CancellationToken ct)
    {
        var checkErrors = new List<string>();
        var renames = ReadPendingFileRenames(checkErrors);
        var reasons = RebootReasons.From(ReadRebootSignals(renames.Count, checkErrors));
        var rebootRequired = reasons.Count > 0;

        ScanOutcome scan = await ScanWithTimeoutAsync(ct).ConfigureAwait(false);

        var details = new UpdateCheckDetails
        {
            CheckedUtc = DateTimeOffset.UtcNow,
            Machine = ReadMachineInfo(checkErrors),
            RebootReasons = reasons,
            PendingFileRenames = renames.Count > 0 ? renames : null,
            UpdateSource = ReadUpdateSource(),
            LastInstalledUtc = scan.LastInstalledUtc,
            LastInstalledTitle = scan.LastInstalledTitle,
            LastInstalledKb = string.IsNullOrEmpty(scan.LastInstalledTitle) ? null : WindowsUpdateEventMapper.ExtractKb(scan.LastInstalledTitle),
            ScanHresult = scan.Hresult,
            CheckErrors = checkErrors,
        };

        WindowsUpdateStatusDto status;
        bool? previousReboot;
        lock (_stateGate)
        {
            status = new WindowsUpdateStatusDto
            {
                RebootRequired = rebootRequired,
                PendingCount = scan.Count,
                Items = scan.Items,
                LastInstallUtc = _lastInstallUtc,
                ScanStatus = scan.Status,
                LastScanUtc = scan.Status == UpdateScanStatus.Failed ? null : DateTimeOffset.UtcNow,
                WindowsLastSearchUtc = scan.WindowsLastSearchUtc,
                ScanError = scan.Error,
                Details = details,
            };
            _current = status;
            previousReboot = _lastRebootRequired;
            _lastRebootRequired = rebootRequired;
        }

        var items = scan.Items;

        if (forceSnapshot)
        {
            _reporter.Report(DeriveKind(status), MaintenanceEventSource.StartupSnapshot, status, items);
            return;
        }

        // Only a transition is news; the periodic snapshot above covers everything else.
        if (previousReboot == rebootRequired) return;

        var kind = rebootRequired ? MaintenanceEventKind.RebootRequired : MaintenanceEventKind.RebootCleared;
        _reporter.Report(kind, MaintenanceEventSource.RegistryPoll, status, items);
    }

    private static MaintenanceEventKind DeriveKind(WindowsUpdateStatusDto s) =>
        s.RebootRequired ? MaintenanceEventKind.RebootRequired
        : s.PendingCount > 0 ? MaintenanceEventKind.UpdatePending
        : MaintenanceEventKind.RebootCleared;

    // ── Registry path ────────────────────────────────────────────────
    // PendingFileRenameOperations is information only unless WindowsUpdateSettings says otherwise.
    private RebootSignals ReadRebootSignals(int pendingFileRenames, List<string> errors) => new()
    {
        WindowsUpdateRebootRequired = KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", errors),
        CbsRebootPending = KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", errors),
        ActiveComputerName = ReadValue(@"SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName", "ComputerName", errors) as string,
        PendingComputerName = ReadValue(@"SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName", "ComputerName", errors) as string,
        NetlogonJoinDomain = ReadValue(@"SYSTEM\CurrentControlSet\Services\Netlogon", "JoinDomain", errors) is not null,
        NetlogonAvoidSpnSet = ReadValue(@"SYSTEM\CurrentControlSet\Services\Netlogon", "AvoidSpnSet", errors) is not null,
        UpdateExeVolatile = ReadValue(@"SOFTWARE\Microsoft\Updates", "UpdateExeVolatile", errors) is int flag ? flag : null,
        ConfigMgrRebootPending = ReadConfigMgrRebootPending(errors),
        PendingFileRenameCount = pendingFileRenames,
        TreatPendingFileRenamesAsReboot = _settings.TreatPendingFileRenamesAsRebootRequired,
    };

    private static bool KeyExists(string path, List<string> errors)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            return key is not null;
        }
        catch (Exception ex)
        {
            errors.Add($@"HKLM\{path}: {ex.Message}");
            return false;
        }
    }

    private static object? ReadValue(string path, string name, List<string> errors)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            return key?.GetValue(name);
        }
        catch (Exception ex)
        {
            errors.Add($@"HKLM\{path}\{name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Entries come in pairs (source, target); an empty target means delete. Reports the sources.</summary>
    private static PendingFileRenames ReadPendingFileRenames(List<string> errors)
    {
        var entries = ReadValue(@"SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations", errors) as string[] ?? [];
        var sources = entries.Where((_, i) => i % 2 == 0)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.StartsWith(@"\??\", StringComparison.Ordinal) ? e[4..] : e)
            .ToList();
        return new PendingFileRenames(sources.Count, sources.Take(5).ToList());
    }

    /// <summary>Only asked when the ConfigMgr client service is installed; null when absent or unreadable.</summary>
    private static bool? ReadConfigMgrRebootPending(List<string> errors)
    {
        if (!KeyExists(@"SYSTEM\CurrentControlSet\Services\CcmExec", errors)) return null;
        try
        {
            System.Type? locatorType = System.Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is null) return null;
            dynamic locator = Activator.CreateInstance(locatorType)!;
            dynamic service = locator.ConnectServer(".", @"root\ccm\ClientSDK");
            dynamic utilities = service.Get("CCM_ClientUtilities");
            dynamic result = utilities.ExecMethod_("DetermineIfRebootPending");
            return (bool)result.RebootPending || (bool)result.IsHardRebootPending;
        }
        catch (Exception ex)
        {
            errors.Add($"ConfigMgr: {WindowsUpdateErrors.Describe(ex is COMException ? $"0x{ex.HResult:X8}" : null, ex.Message)}");
            return null;
        }
    }

    private static string ReadUpdateSource()
    {
        var none = new List<string>();
        var useWsus = ReadValue(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "UseWUServer", none) is int use && use == 1;
        var server = ReadValue(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "WUServer", none) as string;
        return useWsus && !string.IsNullOrWhiteSpace(server) ? $"WSUS {server}" : "Microsoft Update";
    }

    private static AgentMachineInfo? ReadMachineInfo(List<string> errors)
    {
        try
        {
            var cv = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
            var build = ReadValue(cv, "CurrentBuild", errors) as string ?? "";
            var ubr = ReadValue(cv, "UBR", errors) is int u ? $".{u}" : "";
            long? freeC = null;
            try { freeC = new DriveInfo("C").AvailableFreeSpace; }
            catch (Exception ex) { errors.Add($"Free disk C: {ex.Message}"); }

            return new AgentMachineInfo
            {
                OsCaption = ReadValue(cv, "ProductName", errors) as string ?? "",
                OsBuild = build + ubr,
                LastBootUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64),
                FreeDiskCBytes = freeC,
                AgentAccount = $@"{Environment.UserDomainName}\{Environment.UserName}",
                SessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId,
                AgentVersion = typeof(WindowsUpdateDetector).Assembly
                    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "",
            };
        }
        catch (Exception ex)
        {
            errors.Add($"Machine info: {ex.Message}");
            return null;
        }
    }

    // ── WUApi path ───────────────────────────────────────────────────
    /// <summary>What one cache read produced. A null <paramref name="Count"/> means "not known".</summary>
    internal sealed record ScanOutcome(
        int? Count,
        IReadOnlyList<UpdateItemDto> Items,
        UpdateScanStatus Status,
        DateTimeOffset? WindowsLastSearchUtc,
        string? Error)
    {
        public string? Hresult { get; init; }
        public DateTimeOffset? LastInstalledUtc { get; init; }
        public string? LastInstalledTitle { get; init; }
    }

    /// <summary>
    /// The WUApi COM search blocks, so it runs off the loop thread under a hard timeout.
    /// </summary>
    /// <remarks>
    /// The timeout is caught HERE, not left to the caller. Measured on JVGR2 on 2026-10-02: an
    /// <c>Online=false</c> search took 287s against the 180s budget, so the TimeoutException escaped
    /// <c>PollAsync</c> and the whole poll was abandoned - discarding the reboot-required state that had
    /// already been read successfully. The node then reported NO posture at all rather than a failed scan,
    /// which is indistinguishable from an agent that is not running.
    /// </remarks>
    private async Task<ScanOutcome> ScanWithTimeoutAsync(CancellationToken ct)
    {
        if (!_settings.ScanPendingUpdates)
            return new ScanOutcome(null, [], UpdateScanStatus.Unknown, null, null);

        var timeout = TimeSpan.FromSeconds(Math.Max(30, _settings.ScanTimeoutSeconds));
        try
        {
            return await Task.Run(SearchPending, ct).WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return ScanTimedOut(_logger, (int)timeout.TotalSeconds);
        }
    }

    /// <summary>What a timed-out scan reports: Failed with no count, never a fabricated zero.</summary>
    internal static ScanOutcome ScanTimedOut(ILogger logger, int timeoutSeconds)
    {
        logger.LogWarning(
            "WUApi pending-update search exceeded {Timeout}s; reporting ScanStatus=Failed. " +
            "A scan this slow usually means the local update cache is stale (NoAutoUpdate=1) or the " +
            "Windows Update service cannot reach its configured server.", timeoutSeconds);

        return new ScanOutcome(null, [], UpdateScanStatus.Failed, null,
            $"Scan did not complete within {timeoutSeconds}s. Check the node's Windows Update policy " +
            "(NoAutoUpdate / WUServer) - a stale local cache makes the offline search crawl.");
    }

    /// <summary>
    /// Windows' own last successful search. Null when the COM API does not expose it — which must read as
    /// "age unknown", never as "old", or every node without the property would be reported Stale.
    /// </summary>
    internal static DateTimeOffset? ReadWindowsLastSearchUtc()
    {
        try
        {
            System.Type? autoUpdateType = System.Type.GetTypeFromProgID("Microsoft.Update.AutoUpdate");
            if (autoUpdateType is null) return null;

            dynamic autoUpdate = Activator.CreateInstance(autoUpdateType)!;
            dynamic results = autoUpdate.Results;
            var last = (DateTime)results.LastSearchSuccessDate;
            return last == default ? null : new DateTimeOffset(DateTime.SpecifyKind(last, DateTimeKind.Utc));
        }
        catch
        {
            return null;   // property absent, never searched, or access denied
        }
    }

    /// <summary>Decides Ok vs Stale from Windows' own last search; unknown age is not old age.</summary>
    internal static UpdateScanStatus ClassifyFreshness(DateTimeOffset? windowsLastSearchUtc, DateTimeOffset now, int staleAfterDays)
        => windowsLastSearchUtc is { } last && (now - last).TotalDays > staleAfterDays
            ? UpdateScanStatus.Stale
            : UpdateScanStatus.Ok;

    /// <summary>
    /// What a failed scan reports. Debug level made a broken scan invisible, and returning 0 made it
    /// indistinguishable from a clean node, so this warns and reports NO count rather than a fabricated zero.
    /// </summary>
    internal static ScanOutcome ScanFailed(ILogger logger, Exception ex, DateTimeOffset? windowsLastSearchUtc)
    {
        logger.LogWarning(ex, "WUApi pending-update search failed; reporting ScanStatus=Failed.");
        var hresult = ex is COMException ? $"0x{ex.HResult:X8}" : null;
        return new ScanOutcome(null, [], UpdateScanStatus.Failed, windowsLastSearchUtc, WindowsUpdateErrors.Describe(hresult, ex.Message))
        {
            Hresult = hresult,
        };
    }

    // Late-bound search of the LOCAL cache (Online=false: no WU-server round-trip) for applicable, not-yet-installed
    // software updates. Late binding avoids a COM interop assembly reference.
    private ScanOutcome SearchPending()
    {
        var items = new List<UpdateItemDto>();
        DateTimeOffset? windowsLastSearchUtc = ReadWindowsLastSearchUtc();
        try
        {
            // Fully qualify: Google.Protobuf.WellKnownTypes (in scope agent-wide) also defines a Type.
            System.Type? sessionType = System.Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (sessionType is null)
                return new ScanOutcome(null, [], UpdateScanStatus.Failed, windowsLastSearchUtc, "Microsoft.Update.Session is not registered.");

            dynamic session = Activator.CreateInstance(sessionType)!;
            dynamic searcher = session.CreateUpdateSearcher();
            searcher.Online = false; // local update cache only — fast, no network call
            dynamic result = searcher.Search("IsInstalled=0 and IsHidden=0 and Type='Software'");
            dynamic updates = result.Updates;

            int count = (int)updates.Count;
            for (int i = 0; i < count && items.Count < _settings.MaxReportedItems; i++)
            {
                try
                {
                    dynamic update = updates.Item(i);
                    string title = (string)update.Title;
                    items.Add(new UpdateItemDto
                    {
                        KbId = WindowsUpdateEventMapper.ExtractKb(title),
                        Title = title,
                        Result = "Pending",
                        Classification = UpdateClassification.From(ClassificationNames((object)update)),
                        SizeBytes = TryGet(() => (long)(decimal)update.MaxDownloadSize),
                        RebootBehavior = UpdateClassification.RebootBehavior(TryGet(() => (int)update.InstallationBehavior.RebootBehavior) ?? -1),
                    });
                }
                catch { /* skip malformed entry */ }
            }

            var (installedUtc, installedTitle) = ReadLastInstall((object)searcher);
            var status = ClassifyFreshness(windowsLastSearchUtc, DateTimeOffset.UtcNow, _settings.StaleAfterDays);
            return new ScanOutcome(count, items, status, windowsLastSearchUtc, null)
            {
                LastInstalledUtc = installedUtc,
                LastInstalledTitle = installedTitle,
            };
        }
        catch (Exception ex)
        {
            return ScanFailed(_logger, ex, windowsLastSearchUtc);
        }
    }

    private static IEnumerable<string> ClassificationNames(object comUpdate)
    {
        var names = new List<string>();
        try
        {
            dynamic update = comUpdate;
            dynamic categories = update.Categories;
            for (int j = 0; j < (int)categories.Count; j++)
            {
                dynamic category = categories.Item(j);
                if ((string)category.Type == "UpdateClassification") names.Add((string)category.Name);
            }
        }
        catch { /* unclassified */ }
        return names;
    }

    private static T? TryGet<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch { return null; }
    }

    /// <summary>Newest successful install from Windows Update history (operation 1 = install, result 2/3 = succeeded).</summary>
    private static (DateTimeOffset? Utc, string? Title) ReadLastInstall(object comSearcher)
    {
        try
        {
            dynamic searcher = comSearcher;
            int total = (int)searcher.GetTotalHistoryCount();
            if (total == 0) return (null, null);
            dynamic history = searcher.QueryHistory(0, Math.Min(total, 50));
            for (int i = 0; i < (int)history.Count; i++)
            {
                dynamic entry = history.Item(i);
                int operation = (int)entry.Operation;
                int result = (int)entry.ResultCode;
                if (operation == 1 && result is 2 or 3)
                    return (new DateTimeOffset(DateTime.SpecifyKind((DateTime)entry.Date, DateTimeKind.Utc)), (string)entry.Title);
            }
        }
        catch { /* history unavailable */ }
        return (null, null);
    }

    // ── Event-log path ───────────────────────────────────────────────
    private void TryStartEventLogWatcher()
    {
        try
        {
            _watcher = new EventLogWatcher(new EventLogQuery(UpdateChannel, PathType.LogName, UpdateQuery));
            _watcher.EventRecordWritten += OnUpdateEvent;
            _watcher.Enabled = true;
            _logger.LogInformation("Subscribed to {Channel} for Windows Update activity.", UpdateChannel);
        }
        catch (Exception ex)
        {
            // Logged once, then never retried — registry polling alone is a complete reboot-required signal.
            _logger.LogWarning(ex,
                "Windows Update event-log subscription unavailable; continuing with registry polling only.");
            _watcher = null;
        }
    }

    private void OnUpdateEvent(object? sender, EventRecordWrittenEventArgs e)
    {
        if (e.EventRecord is null) return;
        try
        {
            using var record = e.EventRecord;
            var kind = MapEventId(record.Id);
            if (kind == MaintenanceEventKind.Unspecified) return;

            var item = BuildItem(record, kind);

            WindowsUpdateStatusDto status;
            lock (_stateGate)
            {
                if (kind == MaintenanceEventKind.UpdateInstalled)
                    _lastInstallUtc = record.TimeCreated ?? DateTime.UtcNow;

                status = _current with { LastInstallUtc = _lastInstallUtc };
                _current = status;
            }

            _reporter.Report(kind, MaintenanceEventSource.EventLog, status, item is null ? null : [item]);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to process a Windows Update event-log record.");
        }
    }

    private static MaintenanceEventKind MapEventId(int eventId) => eventId switch
    {
        44 => MaintenanceEventKind.UpdatePending,
        43 => MaintenanceEventKind.UpdateInstalling,
        19 => MaintenanceEventKind.UpdateInstalled,
        20 => MaintenanceEventKind.UpdateFailed,
        _ => MaintenanceEventKind.Unspecified,
    };

    // WindowsUpdateClient events carry the update title and (for 19/20) an HRESULT in their properties.
    private static UpdateItemDto? BuildItem(EventRecord record, MaintenanceEventKind kind)
    {
        try
        {
            var props = record.Properties;
            if (props.Count == 0) return null;

            var title = props.Select(p => p.Value as string)
                             .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
            if (title.Length == 0) return null;

            var code = kind == MaintenanceEventKind.UpdateFailed
                ? props.Select(p => p.Value).OfType<int>().Select(v => $"0x{v:X8}").FirstOrDefault() ?? ""
                : "";

            return new UpdateItemDto
            {
                KbId = WindowsUpdateEventMapper.ExtractKb(title),
                Title = title,
                Result = kind.ToString(),
                ResultCode = code,
            };
        }
        catch { return null; }
    }
}
