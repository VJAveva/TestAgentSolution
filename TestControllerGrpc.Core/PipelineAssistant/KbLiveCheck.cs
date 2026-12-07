using System.Text.Json;

namespace TestControllerGrpc.Core.PipelineAssistant;

/// <summary>
/// Compares the knowledge base with the live facts it only seeds: the WatchList Library and each release's
/// parameter file and profiles. Returns one plain line per mismatch; empty means the KB matches what is deployed.
/// </summary>
public static class KbLiveCheck
{
    public static IReadOnlyList<string> Run(KnowledgeBase kb, IEnumerable<string> liveTemplateIds, string paramRoot)
    {
        var problems = new List<string>();
        var live = liveTemplateIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var template in kb.Blocks.Library.Where(t => !live.Contains(t)))
            problems.Add($"Template '{template}' is in blocks.json library but not in the WatchList Library.");

        foreach (var release in kb.Releases.Releases)
        {
            var file = Path.Combine(paramRoot, release.Name, $"{release.Name}-pipeline-config.json");
            if (!File.Exists(file))
            {
                problems.Add($"{release.Name}: parameter file '{file}' not found.");
                continue;
            }

            HashSet<string> profiles;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                profiles = doc.RootElement.TryGetProperty("Profiles", out var p) && p.ValueKind == JsonValueKind.Object
                    ? p.EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : [];
            }
            catch (JsonException ex)
            {
                problems.Add($"{release.Name}: parameter file '{file}' is not valid JSON ({ex.Message}).");
                continue;
            }

            foreach (var pool in kb.Pools.Pools.Where(p => !profiles.Contains(p.Profile)))
                problems.Add($"{release.Name}: profile '{pool.Profile}' (pool {pool.Name}) is missing in '{Path.GetFileName(file)}'.");
        }
        return problems;
    }
}
