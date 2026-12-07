using System.Text.Json;
using TestControllerGrpc.Core.Preflight;

namespace TestControllerGrpc.Core.PipelineAssistant;

/// <summary>Every problem found in the knowledge base, each as "file line N: message".</summary>
public sealed class KbLoadException(IReadOnlyList<string> errors)
    : Exception("Pipeline Assistant knowledge base has errors:" + Environment.NewLine + string.Join(Environment.NewLine, errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>Loads pipelines/kb/*.json and refuses a knowledge base that names an unknown pool, template, test set or rule.</summary>
public static class KbLoader
{
    public static readonly string[] Files = ["pools.json", "releases.json", "blocks.json", "vocabulary.json", "defaults.json", "rules.json"];

    private static readonly JsonDocumentOptions DocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static KnowledgeBase Load(string folder)
    {
        var errors = new List<string>();
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var docs = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Files)
        {
            var path = Path.Combine(folder, file);
            if (!File.Exists(path)) { errors.Add($"{file}: missing from {folder}"); continue; }
            var text = File.ReadAllText(path);
            texts[file] = text;
            try
            {
                using var doc = JsonDocument.Parse(text, DocOptions);
                docs[file] = doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                errors.Add($"{file} line {(ex.LineNumber ?? 0) + 1}: not valid JSON - {ex.Message}");
            }
        }
        if (errors.Count > 0) throw new KbLoadException(errors);

        var r = new Reader(texts, errors);
        var kb = new KnowledgeBase
        {
            Folder = folder,
            Pools = r.Pools(docs["pools.json"]),
            Releases = r.Releases(docs["releases.json"]),
            Blocks = r.Blocks(docs["blocks.json"]),
            Vocabulary = r.Vocabulary(docs["vocabulary.json"]),
            Defaults = r.Defaults(docs["defaults.json"]),
            Rules = r.Rules(docs["rules.json"]),
        };
        if (errors.Count == 0) Check(kb, r);
        if (errors.Count > 0) throw new KbLoadException(errors);
        return kb;
    }

    /// <summary>Cross-file references: every name used must be defined, so a typo stops startup instead of a run.</summary>
    private static void Check(KnowledgeBase kb, Reader r)
    {
        var library = kb.Blocks.Library.ToHashSet(StringComparer.Ordinal);
        var pools = kb.Pools.Pools.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var tests = kb.Blocks.Tests.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var roles = kb.Pools.Roles.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var stages = kb.Blocks.Blocks.Select(b => b.Stage).Append("tests").ToHashSet(StringComparer.Ordinal);

        foreach (var pool in kb.Pools.Pools)
        {
            foreach (var block in kb.Blocks.Blocks)
            {
                var template = block.Template.Replace("{pool}", pool.Name, StringComparison.Ordinal);
                if (!library.Contains(template))
                    r.Error("blocks.json", block.Template, $"blocks.{block.Stage}.template gives '{template}' for pool {pool.Name}, which is not in library");
            }
            if (!tests.Contains(pool.DefaultTests))
                r.Error("pools.json", pool.DefaultTests, $"pools.{pool.Name}.default_tests '{pool.DefaultTests}' is not a tests entry in blocks.json");
            foreach (var (agent, role) in pool.Agents)
                if (!roles.Contains(role))
                    r.Error("pools.json", agent, $"pools.{pool.Name}.agents.{agent} has unknown role '{role}'");
        }

        foreach (var t in kb.Blocks.Tests)
        {
            foreach (var template in t.Templates.Where(x => !library.Contains(x)))
                r.Error("blocks.json", template, $"tests.{t.Name} names template '{template}', which is not in library");
            foreach (var pool in t.Pools.Where(x => !pools.Contains(x)))
                r.Error("blocks.json", pool, $"tests.{t.Name} names unknown pool '{pool}'");
        }

        foreach (var stage in kb.Blocks.StageOrder.Where(s => !stages.Contains(s)))
            r.Error("blocks.json", stage, $"stage_order names '{stage}', which has no block");

        foreach (var (pool, _) in kb.Vocabulary.Pool.Where(x => !pools.Contains(x.Key)))
            r.Error("vocabulary.json", pool, $"pool words for unknown pool '{pool}'");
        foreach (var (test, _) in kb.Vocabulary.Tests.Where(x => !tests.Contains(x.Key)))
            r.Error("vocabulary.json", test, $"tests words for unknown tests entry '{test}'");

        foreach (var rule in kb.Rules.Where(x => !RuleIds.All.Contains(x.Id)))
            r.Error("rules.json", rule.Id, $"rule id '{rule.Id}' is not a Validate All rule id ({string.Join(", ", RuleIds.All)})");

        foreach (var release in kb.Releases.Releases.Where(x => x.Aliases.Count == 0))
            r.Error("releases.json", release.Name, $"releases.{release.Name} has no aliases");
    }

    private sealed class Reader(IReadOnlyDictionary<string, string> texts, List<string> errors)
    {
        public void Error(string file, string near, string message)
        {
            var line = LineOf(texts.TryGetValue(file, out var t) ? t : "", near);
            errors.Add(line > 0 ? $"{file} line {line}: {message}" : $"{file}: {message}");
        }

        private static int LineOf(string text, string near)
        {
            var at = text.IndexOf($"\"{near}\"", StringComparison.Ordinal);
            return at < 0 ? 0 : text.AsSpan(0, at).Count('\n') + 1;
        }

        private string Str(string file, JsonElement obj, string name, string where, string? fallback = null)
        {
            if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString()!;
            if (fallback is not null) return fallback;
            Error(file, where, $"{where}.{name} is missing or not text");
            return "";
        }

        private static bool Bool(JsonElement obj, string name, bool fallback) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

        private static IReadOnlyList<string> List(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                : [];

        private JsonElement Obj(string file, JsonElement obj, string name)
        {
            if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object) return v;
            Error(file, name, $"'{name}' is missing or not an object");
            return default;
        }

        private static IEnumerable<JsonProperty> Props(JsonElement obj) =>
            obj.ValueKind == JsonValueKind.Object ? obj.EnumerateObject() : [];

        private static IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> Words(JsonElement obj) =>
            Props(obj).Select(p => new KeyValuePair<string, IReadOnlyList<string>>(
                p.Name, p.Value.ValueKind == JsonValueKind.Array
                    ? p.Value.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                    : [])).ToList();

        public PoolsKb Pools(JsonElement root)
        {
            const string F = "pools.json";
            var roles = Props(Obj(F, root, "roles")).Select(p => new KeyValuePair<string, RoleKb>(p.Name, new RoleKb(
                List(p.Value, "aliases"),
                p.Value.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : null,
                Bool(p.Value, "parallel", false),
                Bool(p.Value, "is_feature", false)))).ToList();
            var pools = Props(Obj(F, root, "pools")).Select(p => new PoolKb(
                p.Name,
                Str(F, p.Value, "profile", p.Name),
                Props(p.Value.TryGetProperty("agents", out var a) ? a : default)
                    .Select(x => new KeyValuePair<string, string>(x.Name, x.Value.GetString() ?? "")).ToList(),
                Str(F, p.Value, "pipeline_suffix", p.Name),
                Str(F, p.Value, "trigger_file", p.Name),
                Str(F, p.Value, "default_tests", p.Name),
                Str(F, p.Value, "mail_prefix", p.Name),
                Str(F, p.Value, "mail_pool_text", p.Name))).ToList();
            return new PoolsKb(Str(F, root, "controller", "controller"), roles, pools);
        }

        public ReleasesKb Releases(JsonElement root)
        {
            const string F = "releases.json";
            var releases = Props(Obj(F, root, "releases")).Select(p => new ReleaseKb(
                p.Name,
                Str(F, p.Value, "display", p.Name),
                List(p.Value, "aliases"),
                Str(F, p.Value, "build_share", p.Name),
                Bool(p.Value, "patch", false),
                Bool(p.Value, "smoke", true))).ToList();
            return new ReleasesKb(Str(F, root, "param_root", "param_root"), Str(F, root, "trigger_root", "trigger_root"), releases);
        }

        public BlocksKb Blocks(JsonElement root)
        {
            const string F = "blocks.json";
            var blocks = Props(Obj(F, root, "blocks")).Select(p => new BlockKb(
                p.Name,
                Str(F, p.Value, "template", p.Name),
                List(p.Value, "needs"),
                p.Value.TryGetProperty("run_when", out var rw) ? rw.GetString() : null)).ToList();
            var tests = Props(Obj(F, root, "tests")).Select(p => new TestsKb(
                p.Name,
                List(p.Value, "templates"),
                List(p.Value, "pools"),
                List(p.Value, "needs"),
                p.Value.TryGetProperty("mail_text", out var mt) ? mt.GetString() : null,
                Bool(p.Value, "pipeline_mail", true))).ToList();
            return new BlocksKb(List(root, "stage_order"), blocks, tests, List(root, "library"));
        }

        public VocabularyKb Vocabulary(JsonElement root)
        {
            const string F = "vocabulary.json";
            return new VocabularyKb(Words(Obj(F, root, "pool")), Words(Obj(F, root, "patch")), Words(Obj(F, root, "tests")), List(root, "all_releases"));
        }

        public DefaultsKb Defaults(JsonElement root)
        {
            const string F = "defaults.json";
            var mail = Obj(F, root, "mail");
            var wi = Obj(F, root, "watchitem");
            var learning = Obj(F, root, "learning");
            return new DefaultsKb(
                new MailDefaults(Str(F, mail, "from", "mail"), Str(F, mail, "to", "mail"), Str(F, mail, "title", "mail"), Str(F, mail, "tail", "mail")),
                new WatchItemDefaults(Str(F, wi, "build_number_field", "watchitem"), Str(F, wi, "drop_location_field", "watchitem"), Str(F, wi, "event", "watchitem")),
                new LearningDefaults(
                    learning.ValueKind == JsonValueKind.Object && learning.TryGetProperty("promote_after", out var pa) ? pa.GetInt32() : 3,
                    learning.ValueKind == JsonValueKind.Object && learning.TryGetProperty("fuzzy_threshold", out var ft) ? ft.GetDouble() : 0.85));
        }

        public IReadOnlyList<RuleKb> Rules(JsonElement root)
        {
            const string F = "rules.json";
            if (!root.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            {
                Error(F, "rules", "'rules' is missing or not a list");
                return [];
            }
            return rules.EnumerateArray().Select(x => new RuleKb(
                Str(F, x, "id", "rules"), Str(F, x, "text", "rules", ""), Str(F, x, "incident", "rules", ""))).ToList();
        }
    }
}
