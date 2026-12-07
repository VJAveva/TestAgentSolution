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

public enum ApplyStatus { Applied, NothingNew, Blocked, Stale, Failed }

/// <summary>One file the change set wrote: its pre-change backup and the SHA-256 of what was written.</summary>
public sealed record ChangedFile(string Path, string BackupPath, string WrittenSha256);

public sealed record AssistantChangeSet(string Id, DateTime At, IReadOnlyList<string> Tags, IReadOnlyList<ChangedFile> Files);

public sealed record ApplyOutcome(ApplyStatus Status, string Message, AssistantChangeSet? ChangeSet = null);

/// <summary>
/// Port of apply() in assistant-reference/pipeline_assistant.py as one change set: every new text is built and
/// parsed first, then each file is backed up and replaced. A failed write restores what was already written.
/// </summary>
public static class ProposalApplier
{
    public static ApplyOutcome Apply(IReadOnlyList<PipelinePlan> plans, KnowledgeBase kb, string? paramsDir, string watchListPath,
        IReadOnlyList<AssistantProblem> problems, bool force, DateTime now)
    {
        var fails = problems.Count(x => x.Level == "FAIL");
        if (fails > 0 && !force)
            return new(ApplyStatus.Blocked, $"Not applied: {fails} FAIL problem(s). Fix them or use force to save as disabled drafts.");

        var writes = new List<(string Path, string Text)>();
        var done = new List<string>();
        var tags = new List<string>();

        var xml = File.ReadAllText(watchListPath);
        var existing = Regex.Matches(xml, "<WatchItem\\b[^>]*\\bTag=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var newPlans = plans.Where(p => !existing.Contains(p.Tag)).ToList();
        if (newPlans.Count > 0)
        {
            var templates = xml.IndexOf("<Templates", StringComparison.Ordinal);
            var anchor = templates >= 0 ? xml.LastIndexOf('\n', templates) + 1 : xml.LastIndexOf("</WatchList>", StringComparison.Ordinal);
            xml = xml[..anchor] + Lines(string.Join("\n", newPlans.Select(p => p.Xml)) + "\n", xml) + xml[anchor..];
            try { XDocument.Parse(xml); }
            catch (System.Xml.XmlException ex) { return new(ApplyStatus.Failed, $"Not applied: the WatchList would not parse ({ex.Message}). Nothing was written."); }
            writes.Add((watchListPath, xml));
            done.Add($"WatchList: +{newPlans.Count} pipeline(s)");
            tags.AddRange(newPlans.Select(p => p.Tag));
        }

        // parameter files: add the pipeline entry only; every other line, passwords included, stays as is
        foreach (var p in plans)
        {
            var path = ParamFile(kb, p.Release, paramsDir);
            if (!File.Exists(path)) continue;
            var pending = writes.FindIndex(w => string.Equals(w.Path, path, StringComparison.OrdinalIgnoreCase));
            var text = pending >= 0 ? writes[pending].Text : File.ReadAllText(path);
            if (HasEntry(text, p.Tag)) continue;
            var m = Regex.Match(text, "\"Pipelines\"\\s*:\\s*\\{");
            if (!m.Success) continue;
            var body = p.Patch ? "{\n      \"_PatchBuilds\": \"\",\n      \"_PatchDropLocation\": \"\"\n    }" : "{}";
            var empty = Regex.IsMatch(text[m.Index..][m.Length..], @"^\s*\}");
            var updated = text[..(m.Index + m.Length)] + Lines($"\n    \"{p.Tag}\": {body}", text) + (empty ? "" : ",") + text[(m.Index + m.Length)..];
            try { using (System.Text.Json.JsonDocument.Parse(updated, JsonRead)) { } }
            catch (System.Text.Json.JsonException ex)
            { return new(ApplyStatus.Failed, $"Not applied: {Path.GetFileName(path)} would not parse ({ex.Message}). Nothing was written."); }
            if (pending >= 0) writes[pending] = (path, updated); else writes.Add((path, updated));
            done.Add($"{Path.GetFileName(path)}: + entry {p.Tag}");
            if (!tags.Contains(p.Tag)) tags.Add(p.Tag);
        }
        if (writes.Count == 0)
            return new(ApplyStatus.NothingNew, "Nothing new to apply (all pipelines already exist).");

        var files = new List<ChangedFile>();
        try
        {
            foreach (var (path, text) in writes)
            {
                // the WatchList keeps the editor's rolling backups; parameter files keep the parameter grid's naming
                var backup = string.Equals(path, watchListPath, StringComparison.OrdinalIgnoreCase)
                    ? WatchListXmlParser.BackupExisting(path)
                    : BackupParameterFile(path, now);
                if (backup is null) throw new IOException($"could not back up {Path.GetFileName(path)}");
                WriteAtomic(path, text);
                files.Add(new ChangedFile(path, backup, Sha256(path)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var f in files) File.Copy(f.BackupPath, f.Path, overwrite: true);
            return new(ApplyStatus.Failed, $"Not applied: {ex.Message}. Nothing was changed.");
        }

        var changeSet = new AssistantChangeSet(Guid.NewGuid().ToString("N"), now, tags, files);
        return new(ApplyStatus.Applied, "Applied: " + string.Join("; ", done), changeSet);
    }

    /// <summary>Restores every backup of the change set, or nothing when any file changed after the assistant wrote it.</summary>
    public static string? Undo(AssistantChangeSet changeSet)
    {
        foreach (var f in changeSet.Files)
        {
            if (!File.Exists(f.Path) || Sha256(f.Path) != f.WrittenSha256)
                return $"{Path.GetFileName(f.Path)} changed after the assistant wrote it. Nothing was undone.";
            if (!File.Exists(f.BackupPath))
                return $"The backup {Path.GetFileName(f.BackupPath)} is missing. Nothing was undone.";
        }
        foreach (var f in changeSet.Files)
            WriteAtomic(f.Path, File.ReadAllBytes(f.BackupPath));
        return null;
    }

    private static readonly System.Text.Json.JsonDocumentOptions JsonRead = new()
    {
        CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static string BackupParameterFile(string path, DateTime now)
    {
        var backup = $"{path}.bak-{now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}";
        for (var i = 1; File.Exists(backup); i++)
            backup = $"{path}.bak-{now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}-{i}";
        File.Copy(path, backup);
        return backup;
    }

    private static string Lines(string inserted, string file) =>
        file.Contains("\r\n", StringComparison.Ordinal) ? inserted.Replace("\r\n", "\n").Replace("\n", "\r\n") : inserted;

    private static void WriteAtomic(string path, string text)
    {
        var original = File.ReadAllBytes(path);
        var bom = original.Length >= 3 && original[0] == 0xEF && original[1] == 0xBB && original[2] == 0xBF;
        WriteAtomic(path, [.. (bom ? (byte[])[0xEF, 0xBB, 0xBF] : []), .. new System.Text.UTF8Encoding(false).GetBytes(text)]);
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string Sha256(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    internal static string ParamFile(KnowledgeBase kb, string release, string? paramsDir) =>
        Path.Combine(paramsDir ?? kb.Releases.ParamRoot, release, $"{release}-pipeline-config.json");

    private static bool HasEntry(string json, string tag)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json, JsonRead);
        return doc.RootElement.TryGetProperty("Pipelines", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Object
               && p.TryGetProperty(tag, out _);
    }
}
