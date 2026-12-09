using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Preflight;

/// <summary>Quick = WatchList and parameter files only (no network). Full = Quick plus the live pre-flight checks.</summary>
public enum ValidationMode { Quick, Full }

public enum PipelineReadiness { Ok, Warn, Fail }

/// <summary>One finding for a pipeline, with the steps that hit it. Never carries a secret value.</summary>
public sealed record PipelineProblem(
    PreflightStatus Severity,
    string Message,
    IReadOnlyList<string> Steps,
    string? FixHint = null,
    string? Token = null,
    string? RuleId = null);

/// <summary>A token a pipeline uses: its (masked) value, the layer that supplied it and the steps that use it.</summary>
public sealed record PipelineTokenUse(string Token, string Value, string SourceLayer, IReadOnlyList<string> UsedBy);

public sealed class PipelineValidation
{
    public required string Tag { get; init; }

    /// <summary>"file.json/Profile" for each Initialize, or "(none)".</summary>
    public required string ParameterSource { get; init; }

    /// <summary>Where the build comes from when no trigger file is present.</summary>
    public string BuildNote { get; set; } = "";

    public List<PipelineProblem> Problems { get; } = [];
    public List<PipelineTokenUse> Tokens { get; } = [];

    public PipelineReadiness Status =>
        Problems.Any(p => p.Severity == PreflightStatus.Fail) ? PipelineReadiness.Fail
        : Problems.Any(p => p.Severity == PreflightStatus.Warn) ? PipelineReadiness.Warn
        : PipelineReadiness.Ok;

    /// <summary>The PROBLEMS column: the worst finding, plus how many more.</summary>
    public string ProblemSummary
    {
        get
        {
            var blocking = Problems
                .Where(p => p.Severity is PreflightStatus.Fail or PreflightStatus.Warn)
                .OrderBy(p => p.Severity == PreflightStatus.Fail ? 0 : 1)
                .ToList();
            if (blocking.Count == 0) return "-";
            return blocking.Count == 1 ? blocking[0].Message : $"{blocking[0].Message} (+{blocking.Count - 1})";
        }
    }
}

public sealed class ValidateAllResult
{
    public required ValidationMode Mode { get; init; }
    public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
    public TimeSpan Elapsed { get; set; }
    public List<PipelineValidation> Pipelines { get; } = [];

    /// <summary>Notes about the run itself, e.g. Full requested on a host without live checks.</summary>
    public List<string> Notes { get; } = [];

    public int Count(PipelineReadiness status) => Pipelines.Count(p => p.Status == status);

    public string Summary =>
        $"{Pipelines.Count} pipelines - {Count(PipelineReadiness.Ok)} ready - "
        + $"{Count(PipelineReadiness.Warn)} warning - {Count(PipelineReadiness.Fail)} blocked";

    /// <summary>0 = all OK, 1 = warnings only, 2 = anything blocked. The command line's exit code.</summary>
    public int ExitCode => Count(PipelineReadiness.Fail) > 0 ? 2 : Count(PipelineReadiness.Warn) > 0 ? 1 : 0;

    /// <summary>The saved report: summary table, then every problem and token per pipeline. Secrets are masked.</summary>
    public string ToMarkdown()
    {
        static string Cell(string s) => s.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
        static string Label(PipelineReadiness s) => s switch
        {
            PipelineReadiness.Fail => "FAIL",
            PipelineReadiness.Warn => "WARN",
            _ => "OK",
        };

        var sb = new StringBuilder();
        sb.AppendLine("# Validate All Pipelines");
        sb.AppendLine();
        sb.AppendLine($"{Summary} - {Mode} mode, {Elapsed.TotalSeconds:F1}s, {StartedUtc:yyyy-MM-dd HH:mm} UTC");
        foreach (var note in Notes) sb.AppendLine($"> {note}");
        sb.AppendLine();
        sb.AppendLine("| Status | Pipeline | Parameter file / profile | Problems |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var p in Pipelines)
            sb.AppendLine($"| {Label(p.Status)} | {Cell(p.Tag)} | {Cell(p.ParameterSource)} | {Cell(p.ProblemSummary)} |");

        foreach (var p in Pipelines)
        {
            sb.AppendLine();
            sb.AppendLine($"## {Label(p.Status)} - {p.Tag}");
            if (p.BuildNote.Length > 0) sb.AppendLine($"_{p.BuildNote}_");
            foreach (var problem in p.Problems)
            {
                sb.AppendLine($"- **{problem.Severity.ToString().ToUpperInvariant()}** {Cell(problem.Message)}");
                if (problem.Steps.Count > 1) sb.AppendLine($"  - steps: {Cell(string.Join(", ", problem.Steps))}");
                if (!string.IsNullOrWhiteSpace(problem.FixHint)) sb.AppendLine($"  - fix: {Cell(problem.FixHint)}");
            }
            if (p.Tokens.Count == 0) continue;
            sb.AppendLine();
            sb.AppendLine("| Token | Value | Source | Used by |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var t in p.Tokens)
                sb.AppendLine($"| [{Cell(t.Token)}] | {Cell(t.Value)} | {Cell(t.SourceLayer)} | {Cell(string.Join(", ", t.UsedBy))} |");
        }

        var text = sb.ToString();
        return SecurityRedactor.Redact(text) ?? text;
    }

    public string ToPlainText()
    {
        static string Label(PipelineReadiness s) => s switch
        {
            PipelineReadiness.Fail => "FAIL",
            PipelineReadiness.Warn => "WARN",
            _ => "OK",
        };

        var tagWidth = Math.Max("PIPELINE".Length, Pipelines.Select(p => p.Tag.Length).DefaultIfEmpty(0).Max());
        var srcWidth = Math.Max("PARAMETER FILE / PROFILE".Length, Pipelines.Select(p => p.ParameterSource.Length).DefaultIfEmpty(0).Max());

        var sb = new StringBuilder();
        sb.AppendLine($"Validate All Pipelines ({Mode}) - {Summary} (in {Elapsed.TotalSeconds:F1}s)");
        foreach (var note in Notes) sb.AppendLine($"Note: {note}");
        sb.AppendLine();
        sb.AppendLine($"{"STATUS",-7} {"PIPELINE".PadRight(tagWidth)}  {"PARAMETER FILE / PROFILE".PadRight(srcWidth)}  PROBLEMS");
        foreach (var p in Pipelines)
            sb.AppendLine($"{Label(p.Status),-7} {p.Tag.PadRight(tagWidth)}  {p.ParameterSource.PadRight(srcWidth)}  {p.ProblemSummary}");

        foreach (var p in Pipelines.Where(p => p.Problems.Count > 0 || p.BuildNote.Length > 0))
        {
            sb.AppendLine();
            sb.AppendLine($"== {p.Tag} ({Label(p.Status)}) ==");
            if (p.BuildNote.Length > 0) sb.AppendLine($"  {p.BuildNote}");
            foreach (var problem in p.Problems.OrderBy(x => x.Severity switch
                     {
                         PreflightStatus.Fail => 0,
                         PreflightStatus.Warn => 1,
                         _ => 2,
                     }))
            {
                var label = problem.Severity switch
                {
                    PreflightStatus.Fail => "FAIL",
                    PreflightStatus.Warn => "WARN",
                    _ => "INFO",
                };
                sb.AppendLine($"  [{label}] {problem.Message}");
                if (problem.Steps.Count > 1)
                    sb.AppendLine($"         steps: {string.Join(", ", problem.Steps.Select(s => $"'{s}'"))}");
                if (!string.IsNullOrWhiteSpace(problem.FixHint))
                    sb.AppendLine($"         fix: {problem.FixHint}");
            }
        }

        var text = sb.ToString();
        return SecurityRedactor.Redact(text) ?? text;
    }
}

/// <summary>Checks every pipeline in a WatchList at once. Never runs, contacts or writes anything in Quick mode.</summary>
public interface IPipelineValidator
{
    ValidateAllResult ValidateAll(WatchListConfig watchList, ValidationMode mode = ValidationMode.Quick);
}

/// <summary>
/// Runs the pre-flight engine for each pipeline and reshapes its findings per token and per step.
/// </summary>
/// <remarks>
/// No second rule set: settings, profiles, bad JSON, pipelines entries, patch selection and argument checks come
/// from <see cref="PreflightRunner"/>; structure (duplicate tags, trigger collisions, missing Refs, bracket text)
/// from <see cref="WatchListValidator.AnalyzeStructure"/>, run once for the whole WatchList. Only the checks no
/// engine had (release vs name, _AgentsGroup, empty and nested values) are added here.
/// </remarks>
public sealed partial class PipelineValidator : IPipelineValidator
{
    private readonly PreflightService? _live;

    public PipelineValidator(PreflightService? live = null) => _live = live;

    public int MaxParallel { get; init; } = 4;
    public TimeSpan PipelineTimeout { get; init; } = TimeSpan.FromSeconds(60);

    [GeneratedRegex(@"\[(?<name>[A-Za-z_][A-Za-z0-9_]*)\]")]
    private static partial Regex TokenInValue();

    public ValidateAllResult ValidateAll(WatchListConfig watchList, ValidationMode mode = ValidationMode.Quick)
    {
        var sw = Stopwatch.StartNew();
        var live = mode == ValidationMode.Full && _live is not null;
        var result = new ValidateAllResult { Mode = live ? ValidationMode.Full : ValidationMode.Quick };
        if (mode == ValidationMode.Full && !live)
            result.Notes.Add("Live checks are not available on this host; only the Quick checks ran.");

        var structure = WatchListValidator.AnalyzeStructure(watchList);
        var pipelines = watchList.WatchItems.ToList();
        var rows = new PipelineValidation[pipelines.Count];

        if (live)
            Parallel.For(0, pipelines.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, MaxParallel) },
                i => rows[i] = ValidateOne(watchList, pipelines[i], structure, live: true));
        else
            for (var i = 0; i < pipelines.Count; i++)
                rows[i] = ValidateOne(watchList, pipelines[i], structure, live: false);

        result.Pipelines.AddRange(rows);
        sw.Stop();
        result.Elapsed = sw.Elapsed;
        return result;
    }

    private PipelineValidation ValidateOne(
        WatchListConfig config, WatchItemConfig pipeline, IReadOnlyList<ValidationIssue> structure, bool live)
    {
        var problems = new List<PipelineProblem>();
        PreflightReport report;

        if (live)
        {
            var check = Task.Run(() => _live!.Check(config, pipeline));
            if (check.Wait(PipelineTimeout))
            {
                report = check.Result;
            }
            else
            {
                problems.Add(new(PreflightStatus.Fail,
                    $"Live checks did not finish within {PipelineTimeout.TotalSeconds:F0}s (a network path or agent is not answering).",
                    [], "Run Quick mode to see the parameter problems, then check the paths this pipeline uses."));
                report = RunStatic(config, pipeline);
            }
        }
        else
        {
            report = RunStatic(config, pipeline);
        }

        var ctx = report.ResolvedContext ?? new PipelineExecutionContext { WatchItemTag = pipeline.Tag };
        var row = new PipelineValidation { Tag = pipeline.Tag, ParameterSource = DescribeSource(pipeline) };

        // The runner's aggregate token check is replaced by the per-token rows below; live mode would repeat structure.
        foreach (var c in report.Checks)
        {
            if (c.Status == PreflightStatus.Pass) continue;
            if (c.Group == PreflightGroups.Settings && c.Name == "Token resolution") continue;
            if (c.Group == PreflightGroups.Structure) continue;
            problems.Add(new(c.Status, $"{c.Name}: {c.Detail}", [], c.FixHint, RuleId: c.RuleId));
        }

        AddStructureIssues(config, pipeline, structure, problems);

        var sourceFailed = report.Checks.Any(c => c.Group == PreflightGroups.Settings
            && c.Status == PreflightStatus.Fail
            && (c.Name.StartsWith("Parameter file", StringComparison.Ordinal)
                || c.Name.StartsWith("Initialize", StringComparison.Ordinal)
                || c.Name == "Parameter source"));

        var usage = TokenUsage(config, pipeline, ctx);
        var triggerKeys = TriggerKeys(pipeline);

        // A broken parameter file is one error, not one per token it would have supplied.
        if (!sourceFailed)
            AddTokenProblems(usage, ctx, triggerKeys, problems);
        AddManualPatchBuildNumberCheck(pipeline, ctx, problems);
        AddReleaseCheck(pipeline, ctx, problems);
        AddAgentsGroupCheck(config, pipeline, ctx, problems);

        foreach (var (token, steps) in usage.OrderBy(u => u.Key, StringComparer.OrdinalIgnoreCase))
        {
            var known = ParameterResolver.TryGetParameter(ctx, token, out var value);
            var layer = known && ctx.ParameterRanks.TryGetValue(token, out var rank)
                ? PreflightRunner.LayerName((ParameterRank)rank)
                : known ? "Computed" : "(not set)";
            row.Tokens.Add(new PipelineTokenUse(token, known ? Mask(token, value) : "", layer, steps.ToList()));
        }

        row.BuildNote = ParameterResolver.TryGetParameter(ctx, "_BuildNumber", out var build) && build.Trim().Length > 0
            ? $"No trigger - using saved build {build}."
            : "No trigger - no saved build; the trigger file must supply it.";

        // Last line of defence: a secret value registered by the resolver never leaves this method.
        row.Problems.AddRange(problems.Select(p => p with
        {
            Message = SecurityRedactor.Redact(p.Message) ?? p.Message,
            FixHint = p.FixHint is null ? null : SecurityRedactor.Redact(p.FixHint) ?? p.FixHint,
        }));
        return row;
    }

    private static PreflightReport RunStatic(WatchListConfig config, WatchItemConfig pipeline)
    {
        var runner = new PreflightRunner(new NoFileSystem(), PreflightAgentFacts.Unknown);
        return runner.Run(new PreflightRequest { Config = config, Pipeline = pipeline, StaticOnly = true });
    }

    private static string DescribeSource(WatchItemConfig pipeline)
    {
        var inits = ParameterResolver.CollectInitializeNodes(pipeline);
        if (inits.Count == 0) return "(none)";
        return string.Join("; ", inits.Select(i =>
            string.IsNullOrWhiteSpace(i.Profile)
                ? Path.GetFileName(i.ParameterFile)
                : $"{Path.GetFileName(i.ParameterFile)}/{i.Profile}"));
    }

    /// <summary>Token -> steps using it, Refs expanded. Per-patch tokens inside a RunWhen step are set by the pass itself.</summary>
    private static Dictionary<string, SortedSet<string>> TokenUsage(
        WatchListConfig config, WatchItemConfig pipeline, PipelineExecutionContext ctx)
    {
        var usage = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        var request = new PreflightRequest { Config = config, Pipeline = pipeline };
        foreach (var (action, runWhen) in PreflightRunner.ActionsWithRunWhen(request))
        {
            var step = StepName(action);
            foreach (var (name, _) in ParameterResolver.ReferencedTokens(action, ctx))
            {
                if (PreflightRunner.IsPerPassToken(name, runWhen.Length > 0)) continue;
                if (!usage.TryGetValue(name, out var steps))
                    usage[name] = steps = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                steps.Add(step);
            }
        }
        return usage;
    }

    /// <summary>Tokens the trigger file supplies at run time, so a missing saved value is a warning, not a failure.</summary>
    internal static HashSet<string> TriggerKeys(WatchItemConfig pipeline)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in new[] { pipeline.BuildNumberField, pipeline.DropLocationField })
            if (!string.IsNullOrWhiteSpace(field)) keys.Add("_" + field.TrimStart('_'));
        return keys;
    }

    private static void AddTokenProblems(
        Dictionary<string, SortedSet<string>> usage, PipelineExecutionContext ctx,
        HashSet<string> triggerKeys, List<PipelineProblem> problems)
    {
        foreach (var (token, steps) in usage.OrderBy(u => u.Key, StringComparer.OrdinalIgnoreCase))
        {
            // One cause, one error: the engine already named this token (e.g. patch selected but no patch build).
            if (problems.Any(p => p.Message.StartsWith($"[{token}]:", StringComparison.OrdinalIgnoreCase))) continue;
            if (token.Equals(PatchKeys.BuildNumber, StringComparison.OrdinalIgnoreCase)
                && problems.Any(p => p.RuleId == RuleIds.PatchBuildSet)) continue;

            var known = ParameterResolver.TryGetParameter(ctx, token, out var value);
            var stepList = steps.ToList();

            if (!known || value.Trim().Length == 0)
            {
                if (triggerKeys.Contains(token))
                {
                    problems.Add(new(PreflightStatus.Warn,
                        $"[{token}] has no saved value - supplied by the trigger file at run time{UsedBy(stepList)}",
                        stepList, "Drop a trigger file, or save a build with Browse Build / Save Build to All Pipelines.", token));
                    continue;
                }

                problems.Add(new(PreflightStatus.Fail,
                    $"[{token}] {(known ? "empty" : "unresolved")}{UsedBy(stepList)}",
                    stepList, "Define it in the parameter file's global, profile or pipelines layer.", token, RuleIds.TokenResolves));
                continue;
            }

            var nested = TokenInValue().Matches(value)
                .Select(m => "_" + m.Groups["name"].Value.TrimStart('_'))
                .Where(n => !ParameterResolver.TryGetParameter(ctx, n, out var v) || v.Trim().Length == 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (nested.Count > 0)
                problems.Add(new(PreflightStatus.Fail,
                    $"[{token}] value contains unresolved {string.Join(", ", nested.Select(n => $"[{n}]"))}{UsedBy(stepList)}",
                    stepList, $"Define {string.Join(", ", nested)} too, or replace the token inside [{token}]'s value.", token, RuleIds.TokenResolves));
        }
    }

    /// <summary>[_PatchBuildNumber] follows _PatchBuilds; a hand-set value that no longer matches it is stale.</summary>
    private static void AddManualPatchBuildNumberCheck(WatchItemConfig pipeline, PipelineExecutionContext ctx, List<PipelineProblem> problems)
    {
        if (!ctx.Parameters.TryGetValue(PatchKeys.BuildNumber, out var manual) || manual.Trim().Length == 0) return;
        if (PatchPlan.LastBuildNumber(PipelinePatchSettings.From(pipeline), ctx.Parameters) is not { } derived) return;
        if (string.Equals(manual.Trim(), derived, StringComparison.OrdinalIgnoreCase)) return;

        problems.Add(new(PreflightStatus.Warn,
            $"{PatchKeys.BuildNumber} set by hand ({manual.Trim()}) differs from the patch build ({derived}) - remove the manual value",
            [], $"Delete {PatchKeys.BuildNumber} from the parameter file; it follows {PatchKeys.Builds} on its own.", PatchKeys.BuildNumber));
    }

    private static string UsedBy(IReadOnlyList<string> steps) =>
        steps.Count == 0 ? ""
        : steps.Count == 1 ? $" - used by '{steps[0]}'"
        : $" - used by '{steps[0]}' (+{steps.Count - 1})";

    /// <summary>
    /// Pipelines are named <c>&lt;Release&gt;[Pnn]-&lt;description&gt;</c>; the release is the text before the first '-'
    /// without a trailing Pnn, and must equal _ReleaseName exactly (SP2026 never matches SP2026R2).
    /// </summary>
    internal static string? ReleaseFromName(string tag)
    {
        var dash = tag.IndexOf('-');
        if (dash <= 0) return null;
        var head = PatchSuffix().Replace(tag[..dash].Trim(), "");
        return ReleaseToken().IsMatch(head) ? head : null;
    }

    [GeneratedRegex(@"P\d{2}$")]
    private static partial Regex PatchSuffix();

    [GeneratedRegex(@"^[A-Za-z0-9]+$")]
    private static partial Regex ReleaseToken();

    /// <summary>The release a pipeline's name claims must be the release its parameter file loads.</summary>
    private static void AddReleaseCheck(WatchItemConfig pipeline, PipelineExecutionContext ctx, List<PipelineProblem> problems)
    {
        if (ReleaseFromName(pipeline.Tag) is not { } named)
        {
            problems.Add(new(PreflightStatus.Info,
                "Pipeline name does not follow <Release>[Pnn]-<description>, so its release is not checked.", []));
            return;
        }

        if (!ctx.Parameters.TryGetValue("_ReleaseName", out var release) || string.IsNullOrWhiteSpace(release)) return;
        release = release.Trim();
        if (string.Equals(named, release, StringComparison.OrdinalIgnoreCase)) return;

        problems.Add(new(PreflightStatus.Warn,
            $"Release in parameter file is '{release}' but the pipeline name says '{named}'.",
            [], "Point the Initialize at the right release's parameter file, or rename the pipeline before its first Save."));
    }

    /// <summary>When a profile declares _AgentsGroup, every remote step's agent should be in it.</summary>
    private static void AddAgentsGroupCheck(
        WatchListConfig config, WatchItemConfig pipeline, PipelineExecutionContext ctx, List<PipelineProblem> problems)
    {
        if (!ctx.Parameters.TryGetValue("_AgentsGroup", out var group) || string.IsNullOrWhiteSpace(group)) return;

        // Some configs store the list quoted ("\"warmgr,warmpri\"") so a batch file receives it as one argument.
        var members = group.Split([',', ';', ' ', '"'], StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outsiders = new SortedDictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (action, _) in PreflightRunner.ActionsWithRunWhen(new PreflightRequest { Config = config, Pipeline = pipeline }))
        {
            if (action.Type != ActionType.RunRemoteCommand) continue;
            var agent = ParameterResolver.Resolve(action.AgentName ?? "", ctx).Trim();
            if (agent.Length == 0 || agent.Contains('[') || members.Contains(agent)) continue;
            if (!outsiders.TryGetValue(agent, out var steps))
                outsiders[agent] = steps = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            steps.Add(StepName(action));
        }

        foreach (var (agent, steps) in outsiders)
        {
            var stepList = steps.ToList();
            problems.Add(new(PreflightStatus.Warn,
                $"Agent '{agent}' is not in [_AgentsGroup]{UsedBy(stepList)}",
                stepList, "Add the agent to the profile's _AgentsGroup, or point the step at a group member."));
        }
    }

    /// <summary>Structure issues for this pipeline or a template it Refs. Exact match: 'SP2026' must not claim 'SP2026R2'.</summary>
    private static void AddStructureIssues(
        WatchListConfig config, WatchItemConfig pipeline, IReadOnlyList<ValidationIssue> structure, List<PipelineProblem> problems)
    {
        var owners = new List<string> { $"WatchItem[{pipeline.Tag}]" };
        owners.AddRange(TemplatesUsed(config, pipeline).Select(id => $"Template[{id}]"));

        foreach (var issue in structure)
        {
            if (!owners.Any(o => NodePathOwner.Owns(issue.NodePath, o))) continue;
            var severity = issue.Severity switch
            {
                WatchIssueSeverity.Error => PreflightStatus.Fail,
                WatchIssueSeverity.Warning => PreflightStatus.Warn,
                _ => PreflightStatus.Info,
            };
            problems.Add(new(severity, issue.Message, [issue.NodePath], issue.FixHint, RuleId: issue.RuleId));
        }
    }

    private static HashSet<string> TemplatesUsed(WatchListConfig config, WatchItemConfig pipeline)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(pipeline.Events.SelectMany(e => e.Children));
        return used;

        void Walk(IEnumerable<IActionNode> nodes)
        {
            foreach (var node in nodes)
            {
                switch (node)
                {
                    case ActionGroupConfig group:
                        Walk(group.Children);
                        break;
                    case RefConfig reference when !string.IsNullOrWhiteSpace(reference.TemplateID):
                        if (!used.Add(reference.TemplateID)) break;
                        var template = config.Templates.FirstOrDefault(t =>
                            string.Equals(t.ID, reference.TemplateID, StringComparison.OrdinalIgnoreCase));
                        if (template is not null) Walk(template.Children);
                        break;
                }
            }
        }
    }

    private static string Mask(string token, string value) =>
        TokenDisplay.IsSecret(token) ? SecurityRedactor.Redacted : value;

    private static string StepName(ActionConfig action) =>
        string.IsNullOrWhiteSpace(action.Tag) ? action.ResolvedTag : action.Tag;

    /// <summary>Quick mode must never reach a disk or a share; any call here is a bug in the static switch.</summary>
    private sealed class NoFileSystem : IPreflightFileSystem
    {
        public string Identity => "quick validation";
        public PathAccess CheckFile(string path) => throw Touched(path);
        public PathAccess CheckDirectory(string path) => throw Touched(path);
        public double? FreeSpaceGb(string path) => throw Touched(path);
        public IReadOnlyList<string>? ListFiles(string folder, string pattern) => throw Touched(folder);

        private static InvalidOperationException Touched(string path) =>
            new($"Quick validation must not probe '{path}'.");
    }
}
