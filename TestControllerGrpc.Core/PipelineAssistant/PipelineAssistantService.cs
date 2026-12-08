using System.Collections.Concurrent;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Identity;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Core.PipelineAssistant;

public enum AssistantActionStatus { Applied, NothingNew, Undone, Blocked, Stale, Expired, Busy, NothingToUndo, Denied, Failed }

public sealed record AssistantActionOutcome(AssistantActionStatus Status, string Message, IReadOnlyList<string> Tags);

/// <summary>
/// The assistant on the host that owns the WatchList and Parameters folder. A proposal is kept on the server, so Apply
/// takes only its id and re-runs it against the current files. The last change set is the one undo (in memory only).
/// </summary>
public sealed class PipelineAssistantService(
    KnowledgeBase kb,
    Func<WatchListConfig> live,
    string watchListPath,
    string paramsDir,
    ILearnStore? store,
    IAuthorizationService authorization,
    IAuditWriter audit)
{
    public static readonly TimeSpan ProposalLifetime = TimeSpan.FromMinutes(30);
    private const int MaxProposals = 100;

    private readonly ConcurrentDictionary<string, (AssistantRequest Request, IReadOnlyList<ProposedPipeline> Shown, DateTime At)> _proposals = new();
    private readonly object _write = new();
    private AssistantChangeSet? _last;

    public KnowledgeBase Kb => kb;
    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;

    /// <summary>Set by the WPF editor: a file write would reload the WatchList over its unsaved edits.</summary>
    public Func<bool>? HasUnsavedEdits { get; set; }

    public AssistantChangeSet? LastChange { get { lock (_write) return _last; } }

    private PipelineAssistantEngine Engine() => new(kb, live().Templates, store) { Clock = Clock };

    /// <summary>Questions, or pipelines with a proposal id when there is something to apply.</summary>
    public (string? ProposalId, AssistantResult Result) Propose(string text, IReadOnlyDictionary<string, string>? answers)
    {
        answers = answers?.ToDictionary(a => a.Key, a => AnswerValue(a.Key, a.Value));
        var request = new AssistantRequest(text, paramsDir, watchListPath, answers);
        var result = Engine().Run(request);
        if (result.Pipelines.Count == 0) return (null, result);

        var now = Clock();
        foreach (var old in _proposals.Where(p => now - p.Value.At > ProposalLifetime).Select(p => p.Key).ToList())
            _proposals.TryRemove(old, out _);
        foreach (var extra in _proposals.OrderBy(p => p.Value.At).Take(Math.Max(0, _proposals.Count - MaxProposals + 1)).Select(p => p.Key).ToList())
            _proposals.TryRemove(extra, out _);

        var id = Guid.NewGuid().ToString("N");
        _proposals[id] = (request with { Answers = answers is null ? null : new Dictionary<string, string>(answers) }, result.Pipelines, now);
        return (id, result);
    }

    /// <summary>A chip as the engine reads it: "Five Nodes (5 nodes)" is pool Five Nodes, "All releases" is every release.</summary>
    public string AnswerValue(string questionId, string chip) => questionId switch
    {
        "pool" => System.Text.RegularExpressions.Regex.Replace(chip, @"\s*\(\d+ nodes?\)$", ""),
        "release" when chip == "All releases" => string.Join("+", kb.Releases.Releases.Select(r => r.Name)),
        _ => chip,
    };

    /// <summary>What to do about a problem: the knowledge-base text of its rule.</summary>
    public string FixFor(string ruleId) => kb.Rules.FirstOrDefault(r => r.Id == ruleId)?.Text ?? "";

    public async Task<AssistantActionOutcome> ApplyAsync(string proposalId, IUserContext caller, CancellationToken ct = default)
    {
        if (await Deny(caller, ct) is { } denied) return denied;
        if (!_proposals.TryGetValue(proposalId, out var proposal) || Clock() - proposal.At > ProposalLifetime)
            return new(AssistantActionStatus.Expired, "This proposal has expired or was already applied. Describe the pipeline again.", []);
        if (HasUnsavedEdits?.Invoke() == true) return Busy();

        AssistantResult result;
        lock (_write)
        {
            result = Engine().Run(proposal.Request with { Apply = true, Expected = proposal.Shown });
            if (result.ChangeSet is { } change)
            {
                _last = change;
                _proposals.TryRemove(proposalId, out _);
            }
        }

        var tags = result.ChangeSet?.Tags ?? result.Pipelines.Select(p => p.Tag).ToList();
        var status = result.Status switch
        {
            ApplyStatus.Applied => AssistantActionStatus.Applied,
            ApplyStatus.NothingNew => AssistantActionStatus.NothingNew,
            ApplyStatus.Blocked => AssistantActionStatus.Blocked,
            ApplyStatus.Stale => AssistantActionStatus.Stale,
            _ => AssistantActionStatus.Failed,
        };
        if (status == AssistantActionStatus.Applied)
            foreach (var tag in tags) Audit(caller, tag, "pipeline-assistant-applied");
        return new(status, result.Applied ?? "Not applied.", tags);
    }

    public async Task<AssistantActionOutcome> UndoAsync(IUserContext caller, CancellationToken ct = default)
    {
        if (await Deny(caller, ct) is { } denied) return denied;
        if (HasUnsavedEdits?.Invoke() == true) return Busy();

        AssistantChangeSet change;
        lock (_write)
        {
            if (_last is null)
                return new(AssistantActionStatus.NothingToUndo, "There is no assistant change to undo.", []);
            change = _last;
            if (ProposalApplier.Undo(change) is { } refused)
                return new(AssistantActionStatus.Stale, refused, change.Tags);
            _last = null;
        }

        foreach (var tag in change.Tags) Audit(caller, tag, "pipeline-assistant-undone");
        return new(AssistantActionStatus.Undone, $"Undone: {string.Join(", ", change.Tags)} removed; {change.Files.Count} file(s) restored from backup.", change.Tags);
    }

    /// <summary>Learned words with evidence and the metrics; empty when there is no learning store.</summary>
    public (IReadOnlyList<LearnedWord> Words, AssistantMetrics Metrics) Admin() => store is null
        ? ([], AssistantAdmin.Metrics([], new Dictionary<string, bool>()))
        : (AssistantAdmin.LearnedWords(store.Synonyms(), kb.Defaults.Learning.PromoteAfter),
           AssistantAdmin.Metrics(store.Proposals(), store.FirstRuns()));

    /// <summary>Revert: the phrase is no longer read as that slot until it is answered again often enough.</summary>
    public async Task<AssistantActionOutcome> ForgetAsync(string phrase, string slot, IUserContext caller, CancellationToken ct = default)
    {
        if (await Deny(caller, ct) is { } denied) return denied;
        var removed = store?.Forget(phrase, slot) ?? 0;
        if (removed == 0)
            return new(AssistantActionStatus.NothingToUndo, $"Nothing learned for \"{phrase}\" ({slot}).", []);
        Audit(caller, $"{slot}:{phrase}", "pipeline-assistant-word-reverted");
        return new(AssistantActionStatus.Undone, $"Forgot \"{phrase}\" ({slot}): {removed} answer(s) removed.", []);
    }

    /// <summary>Called when a run is archived: the first run of a pipeline the assistant added is kept for the pass rate.</summary>
    public void OnRunArchived(ExecutionSession session)
    {
        if (store is null || session.IsCancellationRequested || string.IsNullOrEmpty(session.WatchItemTag)) return;
        store.RecordFirstRun(session.WatchItemTag, session.State == SessionState.Completed, session.StartedUtc.ToLocalTime());
    }

    private async Task<AssistantActionOutcome?> Deny(IUserContext caller, CancellationToken ct)
    {
        var decision = await authorization.CanAsync(caller, Permission.Pipeline_Author, resourceId: null, ct);
        return decision.Allowed ? null
            : new(AssistantActionStatus.Denied, decision.HumanReadable ?? "You do not have permission to author pipelines.", []);
    }

    private static AssistantActionOutcome Busy() => new(AssistantActionStatus.Busy,
        "The WatchList editor in the controller app has unsaved changes. Save or discard them, then try again.", []);

    private void Audit(IUserContext caller, string tag, string reason) => audit.Enqueue(new AuditEntry
    {
        UserId = caller.UserId,
        GuestId = caller.GuestId,
        RoleAtTime = Enum.TryParse<Role>(caller.Roles.FirstOrDefault(), ignoreCase: true, out var role) ? role : null,
        ActionName = nameof(Permission.Pipeline_Author),
        ResourceId = tag,
        Allowed = true,
        ReasonCode = reason,
        ClientKind = caller.ClientKind,
    });
}
