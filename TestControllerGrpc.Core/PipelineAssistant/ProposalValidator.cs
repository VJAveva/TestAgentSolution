using System.Text.RegularExpressions;
using System.Xml.Linq;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.PipelineAssistant;

/// <summary>
/// The knowledge-base rules the validator cannot know (patch support per release, tags against the target WatchList),
/// then Validate All on a copy holding the Library and the proposal. Only rule-backed findings are returned.
/// </summary>
public static class ProposalValidator
{
    public const int MaxTagLength = PipelineBuilder.PipelineTag.MaxLength;

    public static IReadOnlyList<AssistantProblem> Validate(
        IReadOnlyList<PipelinePlan> plans, KnowledgeBase kb, IReadOnlyList<TemplateConfig> library, string? paramsDir, string? watchListPath)
    {
        var problems = new List<AssistantProblem>();
        var existingTags = new HashSet<string>(StringComparer.Ordinal);
        var existingTriggers = new HashSet<(string, string)>();
        if (watchListPath is not null && File.Exists(watchListPath))
            foreach (var wi in XDocument.Load(watchListPath).Descendants("WatchItem"))
            {
                existingTags.Add((string?)wi.Attribute("Tag") ?? "");
                existingTriggers.Add((((string?)wi.Attribute("Path") ?? "").ToLowerInvariant(), ((string?)wi.Attribute("Filter") ?? "").ToLowerInvariant()));
            }

        var libraryIds = library.Select(t => t.ID).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var toValidate = new List<PipelinePlan>();
        foreach (var p in plans)
        {
            if (p.Patch && !kb.Releases.Releases.Single(r => r.Name == p.Release).Patch)
            {
                // one clear reason, not a cascade
                problems.Add(new("FAIL", RuleIds.ReleasePatchSupported, p.Tag, $"{p.Release} has no patch support - drop 'patch' or pick another release"));
                continue;
            }
            if (p.Tag.Length > MaxTagLength || !seen.Add(p.Tag))
                problems.Add(new("FAIL", RuleIds.TagUnique, p.Tag, "Tag too long or duplicated in this proposal"));
            if (existingTags.Contains(p.Tag))
                problems.Add(new("WARN", RuleIds.TagUnique, p.Tag, "Already in the WatchList - will be skipped"));
            else if (existingTriggers.Contains((p.TriggerPath.ToLowerInvariant(), p.TriggerFilter.ToLowerInvariant())))
                problems.Add(new("FAIL", RuleIds.TagUnique, p.Tag, $"Trigger {p.TriggerFilter} already used"));
            foreach (var (template, _) in p.Refs.Where(r => !libraryIds.Contains(r.Template)))
                problems.Add(new("FAIL", RuleIds.TemplateExists, p.Tag, $"Template {template} not in Library"));
            toValidate.Add(p);
        }

        if (paramsDir is null || toValidate.Count == 0) return problems;

        var copy = new WatchListConfig { Templates = library.ToList() };
        foreach (var p in toValidate)
        {
            // validated against the given Parameters folder; the proposal itself keeps the path used on the controller
            var xml = p.Xml.Replace(kb.Releases.ParamRoot.TrimEnd('\\') + @"\", paramsDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (WatchListXmlParser.DeserializeWatchItem(xml) is { } item) copy.WatchItems.Add(item);
        }

        foreach (var row in new PipelineValidator().ValidateAll(copy, ValidationMode.Quick).Pipelines)
            foreach (var x in row.Problems.Where(x => x.RuleId is not null && x.Severity is PreflightStatus.Fail or PreflightStatus.Warn))
            {
                var level = x.Severity == PreflightStatus.Fail ? "FAIL" : "WARN";
                if (problems.Any(e => e.Pipeline == row.Tag && e.Rule == x.RuleId && e.Level == level && e.Text == x.Message)) continue;
                problems.Add(new(level, x.RuleId!, row.Tag, x.Message));
            }
        return problems;
    }
}

/// <summary>Port of apply() in assistant-reference/pipeline_assistant.py: one change set, backups, text inserts only.</summary>
public static class ProposalApplier
{
    public static string Apply(IReadOnlyList<PipelinePlan> plans, KnowledgeBase kb, string? paramsDir, string watchListPath,
        IReadOnlyList<AssistantProblem> problems, bool force, DateTime now)
    {
        var fails = problems.Count(x => x.Level == "FAIL");
        if (fails > 0 && !force)
            return $"Not applied: {fails} FAIL problem(s). Fix them or use force to save as disabled drafts.";

        var stamp = now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var done = new List<string>();

        var xml = File.ReadAllText(watchListPath);
        var existing = Regex.Matches(xml, "<WatchItem\\b[^>]*\\bTag=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var newItems = plans.Where(p => !existing.Contains(p.Tag)).Select(p => p.Xml).ToList();
        if (newItems.Count > 0)
        {
            File.Copy(watchListPath, $"{watchListPath}.bak-{stamp}", overwrite: true);
            var templates = xml.IndexOf("<Templates", StringComparison.Ordinal);
            var anchor = templates >= 0 ? xml.LastIndexOf('\n', templates) + 1 : xml.LastIndexOf("</WatchList>", StringComparison.Ordinal);
            xml = xml[..anchor] + string.Join("\n", newItems) + "\n" + xml[anchor..];
            File.WriteAllText(watchListPath, xml);
            done.Add($"WatchList: +{newItems.Count} pipeline(s)");
        }

        // parameter files: add the pipeline entry only; every other line, passwords included, stays as is
        foreach (var p in plans)
        {
            var path = ParamFile(kb, p.Release, paramsDir);
            if (!File.Exists(path)) continue;
            var text = File.ReadAllText(path);
            if (HasEntry(text, p.Tag)) continue;
            var m = Regex.Match(text, "\"Pipelines\"\\s*:\\s*\\{");
            if (!m.Success) continue;
            var body = p.Patch ? "{\n      \"_PatchBuilds\": \"\",\n      \"_PatchDropLocation\": \"\"\n    }" : "{}";
            var empty = Regex.IsMatch(text[m.Index..][m.Length..], @"^\s*\}");
            var updated = text[..(m.Index + m.Length)] + $"\n    \"{p.Tag}\": {body}" + (empty ? "" : ",") + text[(m.Index + m.Length)..];
            using (System.Text.Json.JsonDocument.Parse(updated)) { }   // must still parse, else nothing is written
            File.Copy(path, $"{path}.bak-{stamp}", overwrite: true);
            File.WriteAllText(path, updated);
            done.Add($"{Path.GetFileName(path)}: + entry {p.Tag}");
        }
        return done.Count > 0 ? "Applied: " + string.Join("; ", done) : "Nothing new to apply (all pipelines already exist).";
    }

    internal static string ParamFile(KnowledgeBase kb, string release, string? paramsDir) =>
        Path.Combine(paramsDir ?? kb.Releases.ParamRoot, release, $"{release}-pipeline-config.json");

    private static bool HasEntry(string json, string tag)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("Pipelines", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Object
               && p.TryGetProperty(tag, out _);
    }
}
