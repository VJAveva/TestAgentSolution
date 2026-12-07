using TestControllerGrpc.Models;

namespace TestControllerGrpc.Core.PipelineAssistant;

/// <summary>One request to the assistant: the user's sentence plus answers to earlier questions.</summary>
public sealed record AssistantRequest(
    string Text,
    string? ParamsDir = null,
    string? WatchListPath = null,
    IReadOnlyDictionary<string, string>? Answers = null,
    bool Apply = false,
    bool Force = false);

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
    string? Applied);

/// <summary>What the assistant learns: words and structure only, never values, paths or secrets.</summary>
public interface ILearnStore
{
    void ObserveSynonym(string phrase, string slot, string value);
    IReadOnlyDictionary<string, string> Learned(string slot, int promoteAfter);
    void Record(string request, string slotsJson, IReadOnlyList<string> tags, bool accepted, int problems);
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

    public AssistantResult Run(AssistantRequest request) =>
        throw new NotImplementedException("Pipeline Assistant engine is built in Part 2.");
}

public static class LearnStores
{
    public static ILearnStore OpenSqlite(string path) =>
        throw new NotImplementedException("The learning store is built in a later part.");
}
