using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Core.PipelineAssistant;

/// <summary>One request to the assistant: the user's sentence plus answers to earlier questions.</summary>
public sealed record AssistantRequest(
    string Text,
    string? ParamsDir = null,
    string? WatchListPath = null,
    IReadOnlyDictionary<string, string>? Answers = null,
    bool Apply = false,
    bool Force = false,
    IReadOnlyList<ProposedPipeline>? Expected = null);

public sealed record AssistantQuestion(string Id, string Text, IReadOnlyList<string> Chips);

public sealed record ProposedPipeline(string Tag, string Summary, string Xml);

/// <summary>Level is FAIL or WARN; Rule is a Validate All rule id (<see cref="Preflight.RuleIds"/>).</summary>
public sealed record AssistantProblem(string Level, string Rule, string Pipeline, string Text);

public sealed record AssistantResult(
    string Request,
    IReadOnlyList<AssistantQuestion> Questions,
    IReadOnlyList<string> Confirmations,
    IReadOnlyList<string> Notes,
    IReadOnlyList<ProposedPipeline> Pipelines,
    IReadOnlyList<AssistantProblem> Problems,
    string? Applied)
{
    public ApplyStatus? Status { get; init; }
    public AssistantChangeSet? ChangeSet { get; init; }
}

/// <summary>Every answer behind one (phrase, slot, value): how often and when.</summary>
public sealed record SynonymEvidence(string Phrase, string Slot, string Value, int Count, DateTime First, DateTime Last);

/// <summary>One propose or apply: no request text, only what the metrics need.</summary>
public sealed record ProposalRecord(long Id, DateTime At, IReadOnlyList<string> Tags, bool Accepted, int Problems, int Questions);

/// <summary>What the assistant learns: words and structure only, never values, paths or secrets.</summary>
public interface ILearnStore
{
    void ObserveSynonym(string phrase, string slot, string value);
    IReadOnlyDictionary<string, string> Learned(string slot, int promoteAfter);
    void Record(string request, string slotsJson, IReadOnlyList<string> tags, bool accepted, int problems, int questions = 0);
    IReadOnlyList<SynonymEvidence> Synonyms();

    /// <summary>Forgets every answer for the phrase in that slot; returns how many were removed.</summary>
    int Forget(string phrase, string slot);

    IReadOnlyList<ProposalRecord> Proposals();

    /// <summary>Keeps the first run of a pipeline the assistant added; later runs and other pipelines are ignored.</summary>
    void RecordFirstRun(string tag, bool passed, DateTime startedLocal);

    IReadOnlyDictionary<string, bool> FirstRuns();
    string? LastAcceptedSlotsJson();
}

/// <summary>
/// Request text -> questions or proposed pipelines, checked by Validate All before anything is saved.
/// Behaviour follows the reference engine in PipelineAssistant-Working.zip (engine/pipeline_assistant.py).
/// </summary>
public sealed class PipelineAssistantEngine(KnowledgeBase kb, IReadOnlyList<TemplateConfig> library, ILearnStore? store = null)
{
    public KnowledgeBase Kb { get; } = kb;
    public IReadOnlyList<TemplateConfig> Library { get; } = library;
    public ILearnStore? Store { get; } = store;

    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;

    private static readonly Regex SameAsLastTime = new(@"\b(same as last time|again|like last time)\b");

    public AssistantResult Run(AssistantRequest request)
    {
        var answers = request.Answers ?? new Dictionary<string, string>();
        var text = request.Text;
        if (Store is not null && SameAsLastTime.IsMatch(text.ToLowerInvariant())
            && Store.LastAcceptedSlotsJson() is { } last
            && JsonNode.Parse(last)?["request"]?.GetValue<string>() is { } lastRequest)
            text = lastRequest + " " + text;

        var u = Understander.Understand(text, Kb, Store, answers);
        if (u.Questions.Count > 0)
        {
            Store?.Record(text, "{}", [], accepted: false, problems: 0, questions: u.Questions.Count);
            return new AssistantResult(text, u.Questions, u.Confirmations, u.Notes, [], [], null);
        }

        var plans = Assembler.Assemble(u, Kb);
        var problems = ProposalValidator.Validate(plans, Kb, Library, request.ParamsDir, request.WatchListPath);
        var proposed = plans.Select(p => new ProposedPipeline(p.Tag, p.Summary, p.Xml)).ToList();
        ApplyOutcome? outcome = null;
        if (request.Apply && request.WatchListPath is not null)
            outcome = request.Expected is { } expected && !expected.SequenceEqual(proposed)
                ? new(ApplyStatus.Stale, "Not applied: the proposal changed since it was shown (Library or parameter files were edited). Review it again.")
                : ProposalApplier.Apply(plans, Kb, request.ParamsDir, request.WatchListPath, problems, request.Force, Clock());
        var applied = outcome?.Message;

        if (Store is not null)
        {
            var slots = new JsonObject
            {
                ["request"] = text,
                ["pool"] = u.Pool,
                ["tests"] = u.Tests,
                ["variants"] = new JsonArray(u.Variants.Select(v => (JsonNode)new JsonArray(v.Release, v.Patch)).ToArray()),
            };
            Store.Record(text, slots.ToJsonString(), plans.Select(p => p.Tag).ToList(),
                accepted: outcome?.Status == ApplyStatus.Applied,
                problems: problems.Count(x => x.Level == "FAIL"));
        }

        return new AssistantResult(text, [], u.Confirmations, u.Notes, proposed, problems, applied)
        {
            Status = outcome?.Status,
            ChangeSet = outcome?.ChangeSet,
        };
    }
}
