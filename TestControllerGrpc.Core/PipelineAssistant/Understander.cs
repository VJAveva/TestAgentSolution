using System.Text.RegularExpressions;

namespace TestControllerGrpc.Core.PipelineAssistant;

/// <summary>What the sentence said: one (release, patch) per pipeline, the pool, the tests, and what is still missing.</summary>
public sealed class Understanding
{
    public List<(string Release, bool Patch)> Variants { get; } = [];
    public string? Pool { get; set; }
    public string? Tests { get; set; }
    public List<string> Confirmations { get; } = [];
    public List<AssistantQuestion> Questions { get; } = [];
    public List<string> UnknownWords { get; } = [];
    public List<string> Notes { get; } = [];
}

/// <summary>Port of understand() in assistant-reference/pipeline_assistant.py; keep the two in step.</summary>
public static class Understander
{
    private static readonly HashSet<string> Stop = new((
        "a an and the for on of with to in at by build builds create make set up setup pipeline pipelines " +
        "please run nodes node also me my our new four three two one all them it is are do").Split(' '), StringComparer.Ordinal);

    private const string NotAlnumBefore = "(?<![a-z0-9])";
    private const string NotAlnumAfter = "(?![a-z0-9])";

    private static Regex PhraseRegex(IEnumerable<string> phrases) =>
        new(NotAlnumBefore + "(" + string.Join("|", phrases.Distinct(StringComparer.Ordinal)
            .OrderByDescending(p => p.Length).Select(Regex.Escape)) + ")" + NotAlnumAfter);

    public static Understanding Understand(string text, KnowledgeBase kb, ILearnStore? store, IReadOnlyDictionary<string, string> answers)
    {
        var u = new Understanding();
        var t = " " + Regex.Replace(text.ToLowerInvariant(), "[_,;:/()]+", " ") + " ";
        t = Regex.Replace(t, @"\s+", " ");
        var consumed = new bool[t.Length];
        void Take(Match m) { for (var i = m.Index; i < m.Index + m.Length; i++) consumed[i] = true; }

        // releases (longest alias first), with an attached Pnn = patch variant of that release
        var alias = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in kb.Releases.Releases)
            foreach (var a in r.Aliases) alias[a] = r.Name;
        var relRe = new Regex(NotAlnumBefore + "(" + string.Join("|", alias.Keys.OrderByDescending(a => a.Length).Select(Regex.Escape))
                              + @")(\s?p0?\d{1,2})?" + NotAlnumAfter);
        var mentioned = new List<string>();
        var attached = new HashSet<string>(StringComparer.Ordinal);
        var bare = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in relRe.Matches(t))
        {
            var r = alias[m.Groups[1].Value];
            Take(m);
            if (m.Groups[2].Success) attached.Add(r); else bare.Add(r);
            if (!mentioned.Contains(r)) mentioned.Add(r);
        }
        if (PhraseRegex(kb.Vocabulary.AllReleases).IsMatch(t))
            foreach (var r in kb.Releases.Releases.Select(x => x.Name).Where(r => !mentioned.Contains(r)))
            {
                mentioned.Add(r);
                bare.Add(r);
            }

        // patch words
        Match? Find(string key)
        {
            var words = kb.Vocabulary.Patch.FirstOrDefault(p => p.Key == key).Value ?? [];
            if (words.Count == 0) return null;
            var m = PhraseRegex(words).Match(t);
            if (!m.Success) return null;
            Take(m);
            return m;
        }
        var both = Find("both");
        var no = Find("without");
        var withPatch = Regex.Match(t, @"with (patch|p0?\d{1,2})|on top");
        if (withPatch.Success) Take(withPatch);
        var loose = Regex.Matches(t, NotAlnumBefore + @"(p0?\d{1,2}|patch|hotfix)" + NotAlnumAfter).Where(m => !consumed[m.Index]).ToList();
        foreach (var m in loose) Take(m);

        var release = kb.Releases.Releases.ToDictionary(r => r.Name, StringComparer.Ordinal);
        var patchCapable = mentioned.Where(r => release[r].Patch).ToList();
        var variants = new List<(string, bool)>();
        foreach (var r in mentioned)
        {
            if (both is not null)
            {
                variants.Add((r, false));
                if (release[r].Patch) variants.Add((r, true));
            }
            else if (withPatch.Success && no is null)
            {
                variants.Add((r, true));
            }
            else
            {
                if (bare.Contains(r) || !attached.Contains(r)) variants.Add((r, false));
                if (attached.Contains(r)) variants.Add((r, true));
            }
        }
        if (loose.Count > 0 && both is null && !withPatch.Success)
        {
            var extra = patchCapable.Where(r => !variants.Contains((r, true))).ToList();
            if (mentioned.Count == 1 && extra.Count > 0)
            {
                variants.Add((extra[0], true));
            }
            else if (extra.Count > 1 || (extra.Count > 0 && mentioned.Count > 1))
            {
                if (answers.TryGetValue("patch_release", out var ans) && ans.Length > 0)
                {
                    foreach (var r in ans.Split('+'))
                        if (release.ContainsKey(r) && !variants.Contains((r, true))) variants.Add((r, true));
                }
                else
                {
                    u.Questions.Add(new AssistantQuestion("patch_release", "P01 for which release?", [.. extra, "None"]));
                }
            }
        }
        u.Variants.AddRange(variants);

        // pool: vocabulary, then learned synonyms, then node names (exact or fuzzy)
        var poolWords = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (pool, words) in kb.Vocabulary.Pool)
            foreach (var w in words) poolWords[w] = pool;
        if (store is not null)
            foreach (var (phrase, value) in store.Learned("pool", kb.Defaults.Learning.PromoteAfter)) poolWords[phrase] = value;
        if (poolWords.Count > 0 && PhraseRegex(poolWords.Keys).Match(t) is { Success: true } pm)
        {
            Take(pm);
            u.Pool = poolWords[pm.Groups[1].Value];
        }

        var agents = new List<KeyValuePair<string, string>>();
        foreach (var p in kb.Pools.Pools)
            foreach (var (agent, _) in p.Agents) agents.Add(new(agent, p.Name));
        var agentPool = agents.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);
        var nodePools = new List<string>();
        foreach (Match m in Regex.Matches(t, "[a-z][a-z0-9]{3,}"))
        {
            if (consumed[m.Index]) continue;
            var w = m.Value;
            if (agentPool.TryGetValue(w, out var exact))
            {
                nodePools.Add(exact);
                Take(m);
                continue;
            }
            if (Similarity.CloseMatch(w, agents.Select(a => a.Key), kb.Defaults.Learning.FuzzyThreshold) is { } best)
            {
                nodePools.Add(agentPool[best]);
                Take(m);
                u.Confirmations.Add($"\"{w}\" -> {best} (did you mean?)");
            }
        }
        if (nodePools.Count > 0 && u.Pool is null)
            u.Pool = nodePools.GroupBy(p => p).OrderByDescending(g => g.Count()).First().Key;
        else if (nodePools.Count > 0 && u.Pool is not null && nodePools.Any(p => p != u.Pool))
            u.Notes.Add($"Nodes belong to [{string.Join(", ", nodePools.Distinct().Order(StringComparer.Ordinal))}], pool words say {u.Pool}; using {u.Pool}.");

        // tests
        var testWords = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, words) in kb.Vocabulary.Tests)
            foreach (var w in words) testWords[w] = key;
        if (testWords.Count > 0 && PhraseRegex(testWords.Keys).Match(t) is { Success: true } tm)
        {
            Take(tm);
            u.Tests = testWords[tm.Groups[1].Value];
        }

        // what is left = words the KB does not know (learning candidates)
        var left = new string(t.Select((c, i) => consumed[i] ? ' ' : c).ToArray());
        u.UnknownWords.AddRange(Regex.Matches(left, "[a-z][a-z0-9]+").Select(m => m.Value).Where(w => !Stop.Contains(w)));

        // answers for gaps, then one combined question for what is still missing
        if (u.Pool is null && answers.TryGetValue("pool", out var poolAnswer) && poolAnswer.Length > 0)
        {
            u.Pool = poolAnswer;
            if (store is not null)
                foreach (var phrase in Phrases(u.UnknownWords)) store.ObserveSynonym(phrase, "pool", u.Pool);
        }
        if (u.Variants.Count == 0 && answers.TryGetValue("release", out var relAnswer) && relAnswer.Length > 0)
            u.Variants.AddRange(relAnswer.Split('+').Select(r => (r, false)));
        if (u.Variants.Count == 0)
            u.Questions.Insert(0, new AssistantQuestion("release", "Which release?", [.. kb.Releases.Releases.Select(r => r.Name), "All releases"]));
        if (u.Pool is null)
            u.Questions.Add(new AssistantQuestion("pool", "Which nodes?", kb.Pools.Pools.Select(p => $"{p.Name} ({p.Agents.Count} nodes)").ToList()));
        if (u.Pool is not null && u.Tests is null)
            u.Tests = kb.Pools.Pools.FirstOrDefault(p => p.Name == u.Pool)?.DefaultTests;
        return u;
    }

    /// <summary>Unknown words as learnable phrases: the whole run plus each 2-word pair.</summary>
    internal static IReadOnlyList<string> Phrases(IReadOnlyList<string> words)
    {
        var output = new List<string>();
        if (words.Count > 0) output.Add(string.Join(" ", words));
        for (var i = 0; i < words.Count - 1; i++) output.Add($"{words[i]} {words[i + 1]}");
        return output.Distinct(StringComparer.Ordinal).ToList();
    }
}

/// <summary>Python difflib's SequenceMatcher.ratio and get_close_matches(n=1), without junk heuristics (names are short).</summary>
public static class Similarity
{
    public static double Ratio(string a, string b) =>
        a.Length + b.Length == 0 ? 1.0 : 2.0 * Matches(a, 0, a.Length, b, 0, b.Length) / (a.Length + b.Length);

    /// <summary>Best candidate with ratio >= cutoff; ties go to the larger string, as heapq.nlargest does.</summary>
    public static string? CloseMatch(string word, IEnumerable<string> candidates, double cutoff) =>
        candidates.Select(c => (Score: Ratio(c, word), Name: c))
            .Where(x => x.Score >= cutoff)
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Name, StringComparer.Ordinal)
            .Select(x => x.Name).FirstOrDefault();

    private static int Matches(string a, int alo, int ahi, string b, int blo, int bhi)
    {
        var (i, j, k) = Longest(a, alo, ahi, b, blo, bhi);
        return k == 0 ? 0 : k + Matches(a, alo, i, b, blo, j) + Matches(a, i + k, ahi, b, j + k, bhi);
    }

    private static (int I, int J, int K) Longest(string a, int alo, int ahi, string b, int blo, int bhi)
    {
        var (besti, bestj, bestsize) = (alo, blo, 0);
        var j2len = new Dictionary<int, int>();
        for (var i = alo; i < ahi; i++)
        {
            var next = new Dictionary<int, int>();
            for (var j = blo; j < bhi; j++)
            {
                if (b[j] != a[i]) continue;
                var k = (j2len.TryGetValue(j - 1, out var prev) ? prev : 0) + 1;
                next[j] = k;
                if (k > bestsize) (besti, bestj, bestsize) = (i - k + 1, j - k + 1, k);
            }
            j2len = next;
        }
        return (besti, bestj, bestsize);
    }
}
