namespace TestControllerGrpc.Core.PipelineAssistant;

/// <summary>pipelines/kb/*.json as loaded. Maps keep the file's order: release aliases match longest-first in that order.</summary>
public sealed class KnowledgeBase
{
    public required string Folder { get; init; }
    public required PoolsKb Pools { get; init; }
    public required ReleasesKb Releases { get; init; }
    public required BlocksKb Blocks { get; init; }
    public required VocabularyKb Vocabulary { get; init; }
    public required DefaultsKb Defaults { get; init; }
    public required IReadOnlyList<RuleKb> Rules { get; init; }
}

public sealed record RoleKb(IReadOnlyList<string> Aliases, int? Order, bool Parallel, bool IsFeature);

public sealed record PoolKb(
    string Name,
    string Profile,
    IReadOnlyList<KeyValuePair<string, string>> Agents,
    string PipelineSuffix,
    string TriggerFile,
    string DefaultTests,
    string MailPrefix,
    string MailPoolText);

public sealed record PoolsKb(
    string Controller,
    IReadOnlyList<KeyValuePair<string, RoleKb>> Roles,
    IReadOnlyList<PoolKb> Pools);

public sealed record ReleaseKb(string Name, string Display, IReadOnlyList<string> Aliases, string BuildShare, bool Patch, bool Smoke);

public sealed record ReleasesKb(string ParamRoot, string TriggerRoot, IReadOnlyList<ReleaseKb> Releases);

public sealed record BlockKb(string Stage, string Template, IReadOnlyList<string> Needs, string? RunWhen);

public sealed record TestsKb(
    string Name,
    IReadOnlyList<string> Templates,
    IReadOnlyList<string> Pools,
    IReadOnlyList<string> Needs,
    string? MailText,
    bool PipelineMail);

public sealed record BlocksKb(
    IReadOnlyList<string> StageOrder,
    IReadOnlyList<BlockKb> Blocks,
    IReadOnlyList<TestsKb> Tests,
    IReadOnlyList<string> Library);

public sealed record VocabularyKb(
    IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> Pool,
    IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> Patch,
    IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> Tests,
    IReadOnlyList<string> AllReleases);

public sealed record MailDefaults(string From, string To, string Title, string Tail);

public sealed record WatchItemDefaults(string BuildNumberField, string DropLocationField, string Event);

public sealed record LearningDefaults(int PromoteAfter, double FuzzyThreshold);

public sealed record DefaultsKb(MailDefaults Mail, WatchItemDefaults WatchItem, LearningDefaults Learning);

public sealed record RuleKb(string Id, string Text, string Incident);
