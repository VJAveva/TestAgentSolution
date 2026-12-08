namespace TestControllerGrpc.Core.PipelineAssistant;

public enum LearnedStatus { Learned, Candidate, Contradicted }

/// <summary>One phrase in one slot with what the answers were. Learned words are used without asking.</summary>
public sealed record LearnedWord(string Phrase, string Slot, LearnedStatus Status, string? Value, string Evidence);

/// <param name="QuestionsPerPipeline">Questions asked on the way to each pipeline that was added.</param>
/// <param name="EditsAfterProposal">Extra proposals shown before an Accept (0 = the first proposal was accepted).</param>
/// <param name="FirstRunPassRate">Share of added pipelines whose first run passed, among those that have run.</param>
/// <param name="MedianRequestToAccepted">From the first propose or question to Accept.</param>
public sealed record AssistantMetrics(
    int Requests,
    int Accepts,
    int PipelinesAdded,
    double? QuestionsPerPipeline,
    double? EditsAfterProposal,
    double? FirstRunPassRate,
    int FirstRunsKnown,
    TimeSpan? MedianRequestToAccepted);

/// <summary>The Admin card: learned words with their evidence, and how well the assistant is doing.</summary>
public static class AssistantAdmin
{
    public static IReadOnlyList<LearnedWord> LearnedWords(IReadOnlyList<SynonymEvidence> rows, int promoteAfter) =>
        rows.GroupBy(r => (r.Phrase, r.Slot))
            .Select(g =>
            {
                var values = g.OrderByDescending(v => v.Count).ThenBy(v => v.Value, StringComparer.Ordinal).ToList();
                var evidence = string.Join(", ", values.Select(v =>
                    $"{v.Value} x{v.Count} ({v.First:yyyy-MM-dd}{(v.Last.Date != v.First.Date ? $" to {v.Last:yyyy-MM-dd}" : "")})"));
                var status = values.Count > 1 ? LearnedStatus.Contradicted
                    : values[0].Count >= promoteAfter ? LearnedStatus.Learned
                    : LearnedStatus.Candidate;
                return new LearnedWord(g.Key.Phrase, g.Key.Slot, status, values.Count == 1 ? values[0].Value : null, evidence);
            })
            .OrderBy(w => w.Status).ThenBy(w => w.Slot, StringComparer.Ordinal).ThenBy(w => w.Phrase, StringComparer.Ordinal)
            .ToList();

    public static AssistantMetrics Metrics(IReadOnlyList<ProposalRecord> rows, IReadOnlyDictionary<string, bool> firstRuns)
    {
        var ordered = rows.OrderBy(r => r.Id).ToList();
        var segment = new List<ProposalRecord>();
        var questions = 0;
        var edits = new List<int>();
        var waits = new List<TimeSpan>();
        var added = new List<string>();
        foreach (var row in ordered)
        {
            if (!row.Accepted)
            {
                segment.Add(row);
                continue;
            }
            questions += segment.Sum(s => s.Questions);
            edits.Add(Math.Max(0, segment.Count(s => s.Tags.Count > 0) - 1));
            waits.Add(row.At - (segment.Count > 0 ? segment[0].At : row.At));
            added.AddRange(row.Tags);
            segment.Clear();
        }

        var known = added.Distinct(StringComparer.Ordinal).Where(firstRuns.ContainsKey).ToList();
        return new AssistantMetrics(
            Requests: ordered.Count(r => !r.Accepted),
            Accepts: edits.Count,
            PipelinesAdded: added.Count,
            QuestionsPerPipeline: added.Count == 0 ? null : (double)questions / added.Count,
            EditsAfterProposal: edits.Count == 0 ? null : edits.Average(),
            FirstRunPassRate: known.Count == 0 ? null : (double)known.Count(t => firstRuns[t]) / known.Count,
            FirstRunsKnown: known.Count,
            MedianRequestToAccepted: waits.Count == 0 ? null : waits.Order().ElementAt(waits.Count / 2));
    }
}
