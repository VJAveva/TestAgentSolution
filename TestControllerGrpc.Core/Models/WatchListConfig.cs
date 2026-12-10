using System.Text.Json.Serialization;
using System.Xml.Linq;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Models;

// =============================================================================
// Root element: <WatchList>
// =============================================================================
public sealed class WatchListConfig
{
    public List<WatchItemConfig> WatchItems { get; set; } = new();
    public List<TemplateConfig> Templates { get; set; } = new();

    /// <summary>Path to the vocabulary XML file itself (for hot-reload).</summary>
    public string FilePath { get; set; } = "";

    /// <summary>
    /// Path to a global variables parameter file applied across all WatchItems.
    /// Tokens from this file are loaded first (before per-WatchItem Initialize files).
    /// </summary>
    public string GlobalVariablesFile { get; set; } = "";

    /// <summary>
    /// Non-fatal diagnostic messages produced during <c>WatchListXmlParser.Load</c>
    /// (e.g. deprecated attribute usage). UI hosts surface these via their
    /// log panel after a successful load. Empty for files that parse cleanly.
    /// </summary>
    public List<string> LoadWarnings { get; } = new();

    [JsonIgnore]
    internal XDocument? XmlSourceDocument { get; set; }
}

// =============================================================================
// <WatchItem Tag="ConsolidatedBuild" Path="C:\ManualTrigger\" Filter="Consolidated.txt">
// =============================================================================
public sealed class WatchItemConfig : ISkippableNode
{
    [JsonIgnore]
    internal XElement? XmlSourceElement { get; set; }

    public string Tag { get; set; } = "";
    public string Path { get; set; } = "";
    public string Filter { get; set; } = "*.*";
    public List<EventConfig> Events { get; set; } = new();

    public bool Skip { get; set; }
    public string? SkipReason { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset? SkippedAtUtc { get; set; }
    public string? SkippedBy { get; set; }

    /// <summary>Runtime: is this WatchItem currently enabled?</summary>
    public bool IsEnabled { get; set; } = true;

    // Trigger file metadata field names (configurable keys to extract from Filter file)
    public string BuildNumberField { get; set; } = "BuildNumber";
    public string DropLocationField { get; set; } = "DropLocation";

    /// <summary>Network base path for build browser (e.g., \\server\repl\Ado\SP\)</summary>
    public string BuildBasePath { get; set; } = "";

    /// <summary>This pipeline installs patches on top of the product build. Off keeps the other patch values.</summary>
    public bool PatchEnabled { get; set; }

    /// <summary>Parameter key holding the ordered patch folder list. Empty means <see cref="PatchKeys.Builds"/>.</summary>
    public string PatchBuildsField { get; set; } = "";

    /// <summary>Network base path the patch browser lists (e.g. \\server\repl\Ado\SP-Patch\).</summary>
    public string PatchBuildBasePath { get; set; } = "";

    [JsonIgnore]
    public string EffectivePatchBuildsField
        => string.IsNullOrWhiteSpace(PatchBuildsField) ? PatchKeys.Builds : PatchBuildsField;

    // Runtime-only: populated when trigger fires (not serialized to XML)
    [System.Xml.Serialization.XmlIgnore]
    public string? LastBuildNumber { get; set; }
    [System.Xml.Serialization.XmlIgnore]
    public string? LastDropLocation { get; set; }
}

// =============================================================================
// <Event Type="Renamed" ExecutionType="Sequential">
// =============================================================================
public sealed class EventConfig : ISkippableNode
{
    public string Type { get; set; } = "Renamed";         // Renamed, Created, Changed
    public ExecutionMode ExecutionType { get; set; } = ExecutionMode.Sequential;
    public List<IActionNode> Children { get; set; } = new();

    public bool Skip { get; set; }
    public string? SkipReason { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset? SkippedAtUtc { get; set; }
    public string? SkippedBy { get; set; }
}

// =============================================================================
// Polymorphic children: ActionGroup | Action | Initialize | Ref
// =============================================================================
[JsonPolymorphic(TypeDiscriminatorPropertyName = "nodeType")]
[JsonDerivedType(typeof(ActionGroupConfig), "ActionGroup")]
[JsonDerivedType(typeof(ActionConfig), "Action")]
[JsonDerivedType(typeof(InitializeConfig), "Initialize")]
[JsonDerivedType(typeof(RefConfig), "Ref")]
public interface IActionNode
{
    [JsonIgnore]
    string NodeType { get; }

    /// <summary>
    /// Stable identity that survives deep-clone (snapshot isolation).
    /// Used by the UI to match progress events back to tree nodes.
    /// </summary>
    [JsonIgnore]
    string NodeId { get; set; }

    /// <summary>
    /// Snapshot copy for execution isolation, preserving <see cref="NodeId"/>.
    /// </summary>
    /// <remarks>
    /// Implementations MUST use <c>MemberwiseClone</c> and then deep-copy only the mutable
    /// collection members. A hand-written field list silently drops every property nobody
    /// remembers to add - that is how <c>Skip</c> was lost (a skipped action ran), and again
    /// how <c>Initialize.Profile</c> was lost (the profiles layer never applied at run time).
    /// Living on the node type keeps the copy next to the data it has to copy.
    /// </remarks>
    IActionNode DeepClone();
}

// =============================================================================
// <ActionGroup Tag="..." ExecutionType="Sequential|Parallel" FailAndContinue="true">
// =============================================================================
public sealed class ActionGroupConfig : IActionNode, ISkippableNode
{
    [JsonIgnore]
    public string NodeType => "ActionGroup";
    [JsonIgnore]
    public string NodeId { get; set; } = Guid.NewGuid().ToString("N");
    public string Tag { get; set; } = "";
    public ExecutionMode ExecutionType { get; set; } = ExecutionMode.Sequential;
    public bool FailAndContinue { get; set; }
    public List<IActionNode> Children { get; set; } = new();

    /// <summary>Raw <c>RunWhen</c> value (see <see cref="RunWhenValues"/>); kept verbatim so a typo round-trips and is reported.</summary>
    public string RunWhen { get; set; } = "";

    public bool Skip { get; set; }
    public string? SkipReason { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset? SkippedAtUtc { get; set; }
    public string? SkippedBy { get; set; }

    /// <inheritdoc />
    public IActionNode DeepClone()
    {
        var copy = (ActionGroupConfig)MemberwiseClone();
        copy.Children = Children.Select(c => c.DeepClone()).ToList();
        return copy;
    }
}

// =============================================================================
// <Action Type="RunCommand|RunRemoteCommand|SendMail" ... />
// =============================================================================
public sealed class ActionConfig : IActionNode, ISkippableNode
{
    [JsonIgnore]
    public string NodeType => "Action";
    [JsonIgnore]
    public string NodeId { get; set; } = Guid.NewGuid().ToString("N");
    public ActionType Type { get; set; } = ActionType.RunCommand;
    public string AgentName { get; set; } = "";
    public string Command { get; set; } = "";
    public string Parameters { get; set; } = "";
    /// <summary>Timeout in seconds. 0 = no timeout (infinite). For installs, use 3600+ (1 hour).</summary>
    public int Timeout { get; set; }
    public int PollInterval { get; set; } = 1000;
    public bool FailAndContinue { get; set; }
    public bool IsReboot { get; set; }
    public string Order { get; set; } = "";

    /// <summary>
    /// Human-readable tag for this action, displayed in the Pipeline view as the
    /// action pill label. Resolution order: Tag → Order → generated short label.
    /// Example: "Install WSP", "Copy files", "Reboot".
    /// </summary>
    public string Tag { get; set; } = "";

    /// <summary>
    /// Returns the best available display tag for this action.
    /// Resolution: explicit Tag → explicit Order → generated short label from Command/Type.
    /// </summary>
    [JsonIgnore]
    public string ResolvedTag
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Tag)) return Tag;
            if (!string.IsNullOrWhiteSpace(Order)) return Order;
            return GenerateShortLabel();
        }
    }

    private string GenerateShortLabel()
    {
        if (Type == ActionType.SendMail)
            return !string.IsNullOrEmpty(To) ? $"Email: {To.Split(',')[0].Trim()}" : "SendMail";
        var cmd = Command;
        if (string.IsNullOrEmpty(cmd)) return Type.ToString();

        // Extract filename without extension from path-like commands
        if (cmd.Contains('\\') || cmd.Contains('/'))
            cmd = System.IO.Path.GetFileNameWithoutExtension(cmd);

        // Trim to reasonable length
        if (cmd.Length > 24)
            cmd = cmd[..22] + "..";

        return cmd;
    }

    /// <summary>
    /// Optional command to run after the main process exits to check if child processes (e.g. msiexec)
    /// have completed. The poll loop runs until this command returns exit code 1 or its output contains "DONE".
    /// Example: <c>cmd /c tasklist | findstr msiexec || echo DONE</c>
    /// </summary>
    public string CompletionCheckCommand { get; set; } = "";
    /// <summary>
    /// How often (in seconds) to run the CompletionCheckCommand. Default is 30 seconds.
    /// </summary>
    public int CompletionPollIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Semicolon-separated <c>NAME=value</c> pairs handed to the child process ENVIRONMENT instead of its
    /// command line, so a credential never appears in the process table. Values may contain [Tokens].
    /// Example: <c>RCLOUD_USER=[_RcloudUser];RCLOUD_PASSWORD=[_RcloudPassword]</c>
    /// </summary>
    public string SecretEnv { get; set; } = "";

    // Credentials (RunRemoteCommand)
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";

    // SendMail. To / Cc / Attachment / Embed hold several entries separated by ',' or ';' (see MailLists).
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Cc { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Attachment { get; set; } = "";
    public string Embed { get; set; } = "";
    public string LargeFilesShare { get; set; } = "";

    // Smart Retry
    /// <summary>Max retry attempts after initial failure. 0 = no retry (default).</summary>
    public int MaxRetries { get; set; }

    /// <summary>Initial delay in seconds before first retry. Default: 10.</summary>
    public int RetryDelaySeconds { get; set; } = 10;

    /// <summary>Backoff strategy: "Fixed" = same delay each time, "Exponential" = delay doubles. Default: Exponential.</summary>
    public string RetryBackoff { get; set; } = "Exponential";

    /// <summary>
    /// Comma-separated exit codes that trigger retry. Empty = retry on any non-zero exit.
    /// Example: "-1,1,2" retries only on those exit codes.
    /// </summary>
    public string RetryOnExitCodes { get; set; } = "";

    public bool Skip { get; set; }
    public string? SkipReason { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset? SkippedAtUtc { get; set; }
    public string? SkippedBy { get; set; }

    /// <summary>
    /// Field-for-field copy with a fresh <see cref="NodeId"/>.
    /// </summary>
    /// <remarks>
    /// MemberwiseClone rather than an explicit field list, so a newly added property is copied
    /// automatically; every member is a value type or an immutable string, so shallow is enough.
    /// The NodeId MUST differ - it is how progress events are matched to tree nodes within a run,
    /// so two copies sharing one id would report against the same node.
    /// </remarks>
    public ActionConfig Clone()
    {
        var copy = (ActionConfig)MemberwiseClone();
        copy.NodeId = Guid.NewGuid().ToString("N");
        return copy;
    }

    /// <inheritdoc />
    /// <remarks>Every member is a value type or an immutable string, so shallow is already deep.</remarks>
    public IActionNode DeepClone() => (ActionConfig)MemberwiseClone();
}

// =============================================================================
// <Initialize Tag="InitializeParams" ParameterFile="C:\...\Emails.txt" />
// =============================================================================
public sealed class InitializeConfig : IActionNode
{
    [JsonIgnore]
    public string NodeType => "Initialize";
    [JsonIgnore]
    public string NodeId { get; set; } = Guid.NewGuid().ToString("N");
    public string Tag { get; set; } = "";
    public string ParameterFile { get; set; } = "";

    /// <summary>Stage profile to apply when ParameterFile points at a layered JSON config.</summary>
    public string Profile { get; set; } = "";

    /// <inheritdoc />
    public IActionNode DeepClone() => (InitializeConfig)MemberwiseClone();
}

// =============================================================================
// <Ref TemplateID="UC152TCS" />
// =============================================================================
public sealed class RefConfig : IActionNode
{
    [JsonIgnore]
    public string NodeType => "Ref";
    [JsonIgnore]
    public string NodeId { get; set; } = Guid.NewGuid().ToString("N");
    public string TemplateID { get; set; } = "";

    /// <summary>Raw <c>RunWhen</c> value (see <see cref="RunWhenValues"/>); kept verbatim so a typo round-trips and is reported.</summary>
    public string RunWhen { get; set; } = "";

    /// <inheritdoc />
    public IActionNode DeepClone() => (RefConfig)MemberwiseClone();
}

// =============================================================================
// <Template ID="UC152ExecuteTCS"> ... </Template>
// =============================================================================
public sealed class TemplateConfig
{
    [JsonIgnore]
    internal XElement? XmlSourceElement { get; set; }

    public string ID { get; set; } = "";
    public List<IActionNode> Children { get; set; } = new();
}

// =============================================================================
// Enumerations
// =============================================================================
public enum ExecutionMode
{
    Sequential,
    Parallel
}

public enum ActionType
{
    RunCommand,
    RunRemoteCommand,
    SendMail
}

// =============================================================================
// Runtime execution context — carries token parameters during pipeline run
// =============================================================================
/// <summary>A parameter value from <paramref name="LosingRank"/> that a <paramref name="WinningRank"/> source overrode.</summary>
public sealed record ShadowedParameter(string Key, int LosingRank, int WinningRank);

public sealed class PipelineExecutionContext
{
    public string WatchItemPath { get; set; } = "";

    /// <summary>Tag of the WatchItem being run. Selects that pipeline's entry in the JSON config.</summary>
    public string WatchItemTag { get; set; } = "";

    /// <summary>
    /// Shared GlobalVariables.json for this run. Empty falls back to
    /// <see cref="Services.ParameterResolver.GlobalVariablesPath"/>; tests set it per context so a
    /// file that merely happens to exist on the machine can never leak into a test.
    /// </summary>
    public string GlobalVariablesFile { get; set; } = "";

    public string TriggerFileName { get; set; } = "";
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rank of the source that supplied each entry in <see cref="Parameters"/>. A lower-ranked
    /// source must not overwrite a value a higher-ranked one already set, so a build pinned to a
    /// pipeline survives the Initialize node that runs later in the same pipeline.
    /// </summary>
    public Dictionary<string, int> ParameterRanks { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Values a higher-ranked source replaced or kept out, so pre-flight can say what was ignored.</summary>
    public List<ShadowedParameter> ShadowedParameters { get; } = [];

    public CancellationToken CancellationToken { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Short session ID for log prefixing in concurrent execution.</summary>
    public string SessionId { get; set; } = "";

    /// <summary>
    /// Steps this run must not execute ("Run from here to end"). Per run, never written to the model, so the
    /// WatchList and every other run are unaffected. Matched by reference.
    /// </summary>
    public IReadOnlySet<IActionNode> RunSkips { get; set; } = new HashSet<IActionNode>();

    /// <summary>
    /// Per-acquisition pipeline-lock token set by the trigger path that acquired the
    /// single-run lock. The executor releases that exact lock when the run fully stops.
    /// Empty when the run was started without acquiring a pipeline lock.
    /// </summary>
    public string LockToken { get; set; } = "";

    /// <summary>Who triggered this run (attribution only — NOT an authorization input).</summary>
    public string UserId { get; set; } = "";

    /// <summary>Display name of the triggering user, surfaced as "by &lt;user&gt;" on every surface.</summary>
    public string UserDisplayName { get; set; } = "";

    /// <summary>Role of the triggering user at trigger time ("Admin" | "User" | "Anonymous" | "Default").</summary>
    public string UserRole { get; set; } = "";

    /// <summary>
    /// Set when an Initialize parameter source could not be loaded. Every remaining node is
    /// abandoned rather than run: without that layer the actions would carry literal [Token] text
    /// to a shell or a mailbox, and fail far from the real cause.
    /// </summary>
    public string? FatalError { get; set; }

    /// <summary>
    /// True when a Template is being run straight from the library, with no pipeline to borrow
    /// parameters from. Only changes the wording of an unresolved-token failure - a template has no
    /// settings of its own, so "the Initialize for this pipeline did not load" names a file the user
    /// cannot go and fix.
    /// </summary>
    public bool IsStandaloneTemplateRun { get; set; }

    /// <summary>The pipeline's patch settings. Null means "not loaded": the executor fills it from the WatchList.</summary>
    public PipelinePatchSettings? Patch { get; set; }

    /// <summary>Set only inside one pass of a <c>RunWhen="EachPatch"</c> step.</summary>
    public PatchPass? CurrentPatch { get; private set; }

    /// <summary>
    /// A copy for one patch pass, carrying that patch's tokens. The copy owns its own Parameters so passes never see
    /// each other's values and nothing per-patch is written back to the run.
    /// </summary>
    public PipelineExecutionContext ForPatch(PatchPass pass)
    {
        var copy = (PipelineExecutionContext)MemberwiseClone();
        copy.Parameters = new Dictionary<string, string>(Parameters, StringComparer.OrdinalIgnoreCase)
        {
            [PatchKeys.BuildNumber] = pass.Folder,
            [PatchKeys.DropLocation] = pass.DropLocation,
            [PatchKeys.Index] = pass.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [PatchKeys.Count] = pass.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrEmpty(pass.Setup)) copy.Parameters[PatchKeys.Setup] = pass.Setup;
        copy.CurrentPatch = pass;
        return copy;
    }
}

// =============================================================================
// Execution session — tracks per-action results during a pipeline run
// =============================================================================
public sealed class ExecutionSession
{
    public string SessionId { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string WatchItemTag { get; init; } = "";
    public string EventType { get; init; } = "";
    public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
    public SessionState State { get; set; } = SessionState.Running;

    /// <summary>Who triggered this session.</summary>
    public string UserId { get; set; } = "";

    /// <summary>Display name of the triggering user (for attribution). Falls back to UserId when unknown.</summary>
    public string UserDisplayName { get; set; } = "";

    /// <summary>Role of the triggering user at trigger time ("Admin" | "User" | "Anonymous"). Attribution only — NOT an authorization input.</summary>
    public string UserRole { get; set; } = "";

    /// <summary>Security identifier of the session owner (SID for Windows, token ID for token mode).</summary>
    public string OwnerSid { get; set; } = "";

    /// <summary>"WebClient" or "WPF".</summary>
    public string Source { get; set; } = "";

    /// <summary>Patch folders this run installs on top of the product build, in order ("P01, P02"); empty when none.</summary>
    public string Patches { get; set; } = "";

    /// <summary>Product build plus patches, as shown in mail, history and the dashboard.</summary>
    public string BuildLabel => Services.PatchPlan.LabelOf(
        ResolvedParameters.GetValueOrDefault(WatchListConstants.BuildNumberKey, ""), Patches);

    /// <summary>[_PatchBuildNumber] of a patch run (its last patch); empty for a non-patch run.</summary>
    public string PatchBuildNumber => Services.PatchPlan.LastOf(Patches);

    /// <summary>Agents locked by this session (resolved names).</summary>
    public string[] LockedAgents { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Cancellation token source for this session. Prefer using <see cref="CancellationToken"/>,
    /// <see cref="RequestCancellation"/>, and <see cref="DisposeCancellation"/> instead
    /// of accessing the CTS directly.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    [Obsolete("Use CancellationToken, IsCancellationRequested, RequestCancellation(), DisposeCancellation() instead.")]
    public CancellationTokenSource Cts => _cts;

    private readonly CancellationTokenSource _cts = new();

    /// <summary>Token that pipelines should observe for cancellation requests.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationToken CancellationToken => _cts.Token;

    /// <summary>Whether cancellation has been requested for this session.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCancellationRequested => _cts.IsCancellationRequested;

    /// <summary>Signals cancellation to the running pipeline.</summary>
    public void RequestCancellation() => _cts.Cancel();

    /// <summary>
    /// Disposes the internal CancellationTokenSource. Call only after the session
    /// is fully complete and no code references the token. Safe to call multiple times.
    /// </summary>
    public void DisposeCancellation()
    {
        try { _cts.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    // GAP 10 fix: Thread-safe collection for parallel action groups.
    // Parallel ExecuteChildrenAsync calls RecordResult from multiple threads
    // simultaneously. A plain List<T>.Add is not thread-safe and can corrupt
    // data (lost items, IndexOutOfRangeException). ConcurrentBag<T> is
    // lock-free for concurrent Add and safe for enumeration (snapshot).
    private readonly System.Collections.Concurrent.ConcurrentBag<ActionExecutionResult> _actionResults = new();

    /// <summary>Thread-safe access to all recorded action results.</summary>
    public IReadOnlyCollection<ActionExecutionResult> ActionResults => _actionResults;

    /// <summary>Thread-safe: adds a result from any thread during parallel execution.</summary>
    public void AddResult(ActionExecutionResult result) => _actionResults.Add(result);

    /// <summary>Frozen context for retry — same tokens, same Initialize params.</summary>
    public Dictionary<string, string> ResolvedParameters { get; init; } = new();

    /// <summary>Frozen action tree for retry.</summary>
    public List<IActionNode> SnapshotNodes { get; init; } = [];

    /// <summary>
    /// Templates needed to expand this run's Ref nodes for display. In-memory only - not persisted,
    /// because it exists to render the pipeline, not to reproduce it.
    /// </summary>
    public IReadOnlyDictionary<string, TemplateConfig> SnapshotTemplates { get; init; } =
        new Dictionary<string, TemplateConfig>(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ActionExecutionResult> FailedActions
        => _actionResults.Where(r => r.IsRetryable);

    public int TotalActions => _actionResults.Count;
    public int SucceededCount => _actionResults.Count(r => r.Outcome is ActionOutcome.Success or ActionOutcome.Warning);
    public int FailedCount => _actionResults.Count(r => r.IsRetryable);

    /// <summary>
    /// Skipped is a third state, so <see cref="SucceededCount"/> + <see cref="FailedCount"/> does NOT equal
    /// <see cref="TotalActions"/>. Reports that assume it do silently under-report.
    /// </summary>
    public int SkippedCount => _actionResults.Count(r => r.Outcome == ActionOutcome.Skipped);

    /// <summary>
    /// Elapsed wall time. Actions run in parallel, so summing their durations overstates this badly.
    /// </summary>
    public TimeSpan WallTime => (CompletedUtc ?? DateTime.UtcNow) - StartedUtc;

    /// <summary>
    /// True for a whole-pipeline run. Group, single-action and template runs reuse the same session type but
    /// prefix <see cref="EventType"/>, so reporting can tell a full run from a one-off without a new flag.
    /// </summary>
    public bool IsFullPipelineRun =>
        !EventType.StartsWith("Action:", StringComparison.OrdinalIgnoreCase)
        && !EventType.StartsWith("Group:", StringComparison.OrdinalIgnoreCase)
        && !EventType.StartsWith("Template:", StringComparison.OrdinalIgnoreCase);

    /// <summary>Distinct ActionGroup phases in first-execution order — the report's dynamic columns.</summary>
    public IReadOnlyList<string> GroupPhases => _actionResults
        .Where(r => r.TopGroup.Length > 0)
        .OrderBy(r => r.Sequence)
        .Select(r => r.TopGroup)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public string SummaryText => State switch
    {
        SessionState.Running => $"Running… ({SucceededCount}/{TotalActions} done)",
        SessionState.Completed => $"All {TotalActions} actions succeeded",
        SessionState.PartialFailure => $"{FailedCount} of {TotalActions} actions failed",
        SessionState.Failed => TotalActions == 0 ? "The run failed before any action ran"
            : FailedCount >= TotalActions ? $"All {TotalActions} actions failed"
            : $"{FailedCount} of {TotalActions} actions failed; the run stopped",
        _ => ""
    };

    // ── Per-agent tracking for dashboard ────────────────────────────
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AgentSessionSummary>
        _agentSummaries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Track a per-agent action result for dashboard rendering.</summary>
    public void TrackAgentAction(ActionExecutionResult result)
    {
        var agentName = result.AgentName ?? "Controller";
        _agentSummaries.AddOrUpdate(
            agentName,
            _ => new AgentSessionSummary
            {
                AgentName = agentName,
                Actions = new System.Collections.Concurrent.ConcurrentBag<ActionExecutionResult> { result },
            },
            (_, existing) =>
            {
                existing.Actions.Add(result);
                return existing;
            });
    }

    /// <summary>Returns per-agent summaries for dashboard API.</summary>
    public IReadOnlyList<AgentSessionSummary> GetAgentSummaries()
        => _agentSummaries.Values.ToList();

    // In memory only: "last output 12s ago" matters while a step runs, not afterwards.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _lastOutputUtc =
        new(StringComparer.OrdinalIgnoreCase);

    public void NoteOutput(string agentName, DateTime utc) => _lastOutputUtc[agentName] = utc;

    public DateTime? LastOutputUtc(string agentName)
        => _lastOutputUtc.TryGetValue(agentName, out var utc) ? utc : null;

    // Results only exist once a step ends; the timeline needs the steps still running, with their start time.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, ActionExecutionResult> _running = new();

    public void MarkRunning(ActionExecutionResult result) => _running[result.Sequence] = result;
    public void MarkFinished(ActionExecutionResult result) => _running.TryRemove(result.Sequence, out _);
    public IReadOnlyCollection<ActionExecutionResult> RunningActions => _running.Values.ToList();

    /// <summary>A failure was not tolerated: a stop-on-failure group gave up, or a fatal error ended the run.</summary>
    public bool FailureStoppedRun { get; private set; }

    public void MarkStoppedByFailure() => FailureStoppedRun = true;

    /// <summary>One-line root-cause verdict, set when the run is archived. Null when nothing failed.</summary>
    public string? FailureVerdict { get; set; }

    // ── Per-session log buffer for reconnection backfill ─────────────
    private readonly List<PipelineLogEntry> _logBuffer = new(500);
    private readonly object _logLock = new();

    /// <summary>Buffer a log entry for this session (used for reconnection backfill).</summary>
    public void AddLogEntry(PipelineLogEntry entry)
    {
        lock (_logLock)
        {
            _logBuffer.Add(entry);
            if (_logBuffer.Count > 500)
                _logBuffer.RemoveRange(0, 100);
        }
    }

    /// <summary>Returns recent buffered log entries for backfill.</summary>
    public IReadOnlyList<PipelineLogEntry> GetRecentLogs(int count)
    {
        lock (_logLock)
        {
            if (count <= 0) return _logBuffer.ToList();
            return _logBuffer.TakeLast(count).ToList();
        }
    }
}

public enum SessionState { Running, Completed, PartialFailure, Failed }

public sealed class ActionExecutionResult
{
    private static long _sequenceCounter;

    /// <summary>
    /// Monotonically-increasing creation order. Used by the dashboard to render
    /// pills in a stable, deterministic sequence even though they are stored
    /// in a <see cref="System.Collections.Concurrent.ConcurrentBag{T}"/>
    /// (which has no defined enumeration order).
    /// </summary>
    public long Sequence { get; init; } = System.Threading.Interlocked.Increment(ref _sequenceCounter);

    public string ActionTag { get; init; } = "";
    public string ActionType { get; init; } = "";
    public string? AgentName { get; init; }
    public string Command { get; init; } = "";

    /// <summary>The snapshot node this result belongs to. A template used twice repeats its NodeId; occurrence tells them apart.</summary>
    public string NodeId { get; init; } = "";

    /// <summary>When a reboot step's restart was accepted, and when the agent answered again. Null for other steps.</summary>
    public DateTime? RebootSentUtc { get; set; }
    public DateTime? BackOnlineUtc { get; set; }

    /// <summary>
    /// Ancestor ActionGroup tags, outermost first, joined by <see cref="GroupSeparator"/>. Stamped during
    /// dispatch because the WatchList tree has no parent pointers, so it cannot be recovered afterwards.
    /// Empty for an action that sits directly under an Event.
    /// </summary>
    public string GroupPath { get; init; } = "";

    public const string GroupSeparator = " / ";

    /// <summary>Outermost ActionGroup tag — the pipeline "phase" reports group by.</summary>
    public string TopGroup
    {
        get
        {
            if (GroupPath.Length == 0) return "";
            var i = GroupPath.IndexOf(GroupSeparator, StringComparison.Ordinal);
            return i < 0 ? GroupPath : GroupPath[..i];
        }
    }

    public ActionOutcome Outcome { get; set; } = ActionOutcome.Unknown;
    public int? ExitCode { get; set; }
    public TimeSpan Duration { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>Plain-language remark on a successful result, e.g. "installed - restart needed".</summary>
    public string? Note { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>For retry: the original frozen node.</summary>
    public IActionNode? OriginalNode { get; init; }

    public bool IsRetryable => Outcome is ActionOutcome.Failed
        or ActionOutcome.Terminated or ActionOutcome.TimedOut;

    public string StatusIcon => Outcome switch
    {
        ActionOutcome.Success => "✓",
        ActionOutcome.Warning => "⚠",
        ActionOutcome.Failed => "✗",
        ActionOutcome.Terminated => "⊘",
        ActionOutcome.TimedOut => "⏱",
        _ => "…"
    };

    public string DurationText => Duration.TotalSeconds < 1
        ? $"{Duration.TotalMilliseconds:F0}ms"
        : Duration.TotalMinutes < 1
            ? $"{Duration.TotalSeconds:F1}s"
            : Duration.ToString(@"mm\:ss");
}

/// <summary>
/// Outcome of one action. <see cref="Skipped"/> is a THIRD state, not a flavour of success — a skipped step
/// reported as passed is a lie that costs a debugging day. Values are explicit and appended only: this enum
/// is persisted in session state and crosses gRPC.
/// </summary>
public enum ActionOutcome
{
    Unknown = 0,
    Success = 1,
    Failed = 2,
    Terminated = 3,
    TimedOut = 4,
    Skipped = 5,

    /// <summary>The step did its job but something was missing (e.g. a mail attachment). Passed, never retried.</summary>
    Warning = 6,
}

/// <summary>
/// Well-known parameter keys used across the WatchList pipeline.
/// Centralized so dashboards, log writers, and the file watcher can't
/// silently disagree on the spelling.
/// </summary>
public static class WatchListConstants
{
    /// <summary>Underscore-prefixed key written by the file watcher so token
    /// substitution works as <c>[BuildNumber]</c>. The dashboard reads from
    /// this key when displaying the build number on a session card.</summary>
    public const string BuildNumberKey = "_BuildNumber";
}

/// <summary>Parameter keys for patch builds installed on top of the product build.</summary>
public static class PatchKeys
{
    /// <summary>Ordered, <c>;</c>-separated patch folder names - the only patch value that is saved.</summary>
    public const string Builds = "_PatchBuilds";

    // Set per pass of a RunWhen="EachPatch" step, never persisted.
    // [_PatchBuildNumber] outside a pass = the last patch folder (ParameterResolver.TryGetParameter).
    public const string BuildNumber = "_PatchBuildNumber";
    public const string DropLocation = "_PatchDropLocation";
    public const string Setup = "_PatchSetup";
    public const string Index = "_PatchIndex";
    public const string Count = "_PatchCount";

    /// <summary>Splits a <see cref="Builds"/> value into folder names, in order, blanks dropped.</summary>
    public static IReadOnlyList<string> SplitBuilds(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Values of the <c>RunWhen</c> attribute on <c>ActionGroup</c> and <c>Ref</c>.</summary>
public static class RunWhenValues
{
    public const string EachPatch = "EachPatch";
    public const string AnyPatch = "AnyPatch";

    /// <summary>Empty (always run) or one of the known values, case-insensitive.</summary>
    public static bool IsKnown(string? value)
        => string.IsNullOrWhiteSpace(value)
           || string.Equals(value, EachPatch, StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, AnyPatch, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Per-agent execution summary for dashboard rendering.</summary>
public sealed class AgentSessionSummary
{
    public string AgentName { get; set; } = "";

    /// <summary>
    /// Skipped is not a failure and must not hold an agent at "Executing" forever; Terminated/TimedOut are
    /// failures even though they are not <see cref="ActionOutcome.Failed"/>.
    /// </summary>
    public string Status => Actions.Any(a => a.IsRetryable) ? "Failed"
        : Actions.Count > 0 && Actions.All(a => a.Outcome is ActionOutcome.Success or ActionOutcome.Skipped or ActionOutcome.Warning) ? "Success"
        : "Executing";

    public System.Collections.Concurrent.ConcurrentBag<ActionExecutionResult> Actions { get; set; } = new();
    public int CompletedCount => Actions.Count(a => a.Outcome != ActionOutcome.Unknown);
    public int TotalCount => Actions.Count;

    /// <summary>Deterministic execution order. <see cref="Actions"/> is a bag and has no enumeration order.</summary>
    public IReadOnlyList<ActionExecutionResult> OrderedActions =>
        Actions.OrderBy(a => a.Sequence).ToList();

    public int SucceededCount => Actions.Count(a => a.Outcome is ActionOutcome.Success or ActionOutcome.Warning);
    public int FailedCount => Actions.Count(a => a.IsRetryable);
    public int SkippedCount => Actions.Count(a => a.Outcome == ActionOutcome.Skipped);

    /// <summary>
    /// Last finish minus first start. Summing action durations overstates this whenever an agent's actions
    /// overlap, which is the normal case inside a parallel ActionGroup.
    /// </summary>
    public TimeSpan WallTime
    {
        get
        {
            var ordered = OrderedActions;
            if (ordered.Count == 0) return TimeSpan.Zero;
            var start = ordered.Min(a => a.StartedUtc);
            var end = ordered.Max(a => a.StartedUtc + a.Duration);
            return end > start ? end - start : TimeSpan.Zero;
        }
    }
}

/// <summary>
/// Documents common Windows/MSI/PowerShell exit codes
/// for diagnostic display in the execution log.
/// </summary>
public static class ExitCodeReference
{
    public static string Describe(int code) => code switch
    {
        0 => "Success",
        1 => "General error",
        2 => "File not found",
        3 => "Path not found",
        5 => "Access denied",
        259 => "Process still running (timeout or waiting for input)",
        1603 => "MSI install fatal error",
        1618 => "Another MSI install in progress",
        1641 => "MSI: reboot initiated",
        3010 => "MSI: reboot required to complete",
        -1 => "Abnormal termination",
        -1073741510 => "Process killed (Ctrl+C or TaskKill)",
        -1073741819 => "Access violation (crash)",
        -532462766 => ".NET unhandled exception",
        _ => $"Unknown exit code {code}"
    };
}
