using Microsoft.Data.Sqlite;
using TestControllerGrpc.Core.PipelineAssistant;

namespace TestController.Persistence.PipelineAssistant;

/// <summary>
/// Data\pipeline-assistant.db: synonyms (promoted after N identical answers, never if contradicted) and proposals.
/// Holds words, slots and tags only - never parameter values, paths or secrets.
/// </summary>
public sealed class SqliteLearnStore : ILearnStore
{
    private readonly string _connection;

    public SqliteLearnStore(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        // Pooling off so the file is released after each call (deploy backups, test cleanup).
        _connection = $"Data Source={DatabasePath};Default Timeout=5;Pooling=False";
        Execute("""
            CREATE TABLE IF NOT EXISTS synonym(phrase TEXT NOT NULL, slot TEXT NOT NULL, value TEXT NOT NULL, ts TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS proposal(id INTEGER PRIMARY KEY, request TEXT, slots TEXT, tags TEXT,
                                                accepted INTEGER NOT NULL, problems INTEGER NOT NULL, ts TEXT NOT NULL,
                                                questions INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS first_run(tag TEXT PRIMARY KEY, passed INTEGER NOT NULL, ts TEXT NOT NULL);
            """);
        // a file from before the questions column
        if (!Columns("proposal").Contains("questions"))
            Execute("ALTER TABLE proposal ADD COLUMN questions INTEGER NOT NULL DEFAULT 0");
    }

    public string DatabasePath { get; }

    private static string Now() => DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture);

    private void Execute(string sql, params (string Name, object? Value)[] args)
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void ObserveSynonym(string phrase, string slot, string value) =>
        Execute("INSERT INTO synonym VALUES($p, $s, $v, $t)", ("$p", phrase), ("$s", slot), ("$v", value), ("$t", Now()));

    public IReadOnlyDictionary<string, string> Learned(string slot, int promoteAfter)
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT phrase, value, COUNT(*) FROM synonym WHERE slot = $s GROUP BY phrase, value";
        cmd.Parameters.AddWithValue("$s", slot);
        var byPhrase = new Dictionary<string, List<(string Value, long Count)>>(StringComparer.Ordinal);
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                if (!byPhrase.TryGetValue(r.GetString(0), out var list)) byPhrase[r.GetString(0)] = list = [];
                list.Add((r.GetString(1), r.GetInt64(2)));
            }
        return byPhrase
            .Where(p => p.Value.Count == 1 && p.Value[0].Count >= promoteAfter)
            .ToDictionary(p => p.Key, p => p.Value[0].Value, StringComparer.Ordinal);
    }

    public void Record(string request, string slotsJson, IReadOnlyList<string> tags, bool accepted, int problems, int questions = 0) =>
        Execute("INSERT INTO proposal(request, slots, tags, accepted, problems, ts, questions) VALUES($r, $s, $g, $a, $p, $t, $q)",
            ("$r", request), ("$s", slotsJson), ("$g", System.Text.Json.JsonSerializer.Serialize(tags)),
            ("$a", accepted ? 1 : 0), ("$p", problems), ("$t", Now()), ("$q", questions));

    public string? LastAcceptedSlotsJson()
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT slots FROM proposal WHERE accepted = 1 ORDER BY id DESC LIMIT 1";
        return cmd.ExecuteScalar() as string;
    }

    public IReadOnlyList<SynonymEvidence> Synonyms() => Query(
        "SELECT phrase, slot, value, COUNT(*), MIN(ts), MAX(ts) FROM synonym GROUP BY phrase, slot, value ORDER BY phrase, slot, value",
        r => new SynonymEvidence(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), Parse(r.GetString(4)), Parse(r.GetString(5))));

    public int Forget(string phrase, string slot)
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM synonym WHERE phrase = $p AND slot = $s";
        cmd.Parameters.AddWithValue("$p", phrase);
        cmd.Parameters.AddWithValue("$s", slot);
        return cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<ProposalRecord> Proposals() => Query(
        "SELECT id, ts, tags, accepted, problems, questions FROM proposal ORDER BY id",
        r => new ProposalRecord(r.GetInt64(0), Parse(r.GetString(1)),
            System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.IsDBNull(2) ? "[]" : r.GetString(2)) ?? [],
            r.GetInt32(3) == 1, r.GetInt32(4), r.GetInt32(5)));

    public void RecordFirstRun(string tag, bool passed, DateTime startedLocal)
    {
        var addedAt = Proposals().Where(p => p.Accepted && p.Tags.Contains(tag, StringComparer.Ordinal)).Select(p => (DateTime?)p.At).Min();
        if (addedAt is null || startedLocal < addedAt) return;
        Execute("INSERT OR IGNORE INTO first_run(tag, passed, ts) VALUES($g, $p, $t)",
            ("$g", tag), ("$p", passed ? 1 : 0), ("$t", startedLocal.ToString("s", System.Globalization.CultureInfo.InvariantCulture)));
    }

    public IReadOnlyDictionary<string, bool> FirstRuns() =>
        Query("SELECT tag, passed FROM first_run", r => (Tag: r.GetString(0), Passed: r.GetInt32(1) == 1))
            .ToDictionary(x => x.Tag, x => x.Passed, StringComparer.Ordinal);

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map)
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var rows = new List<T>();
        while (r.Read()) rows.Add(map(r));
        return rows;
    }

    private HashSet<string> Columns(string table) =>
        Query($"PRAGMA table_info({table})", r => r.GetString(1)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static DateTime Parse(string ts) =>
        DateTime.ParseExact(ts, "s", System.Globalization.CultureInfo.InvariantCulture);
}
