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
                                                accepted INTEGER NOT NULL, problems INTEGER NOT NULL, ts TEXT NOT NULL);
            """);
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

    public void Record(string request, string slotsJson, IReadOnlyList<string> tags, bool accepted, int problems) =>
        Execute("INSERT INTO proposal(request, slots, tags, accepted, problems, ts) VALUES($r, $s, $g, $a, $p, $t)",
            ("$r", request), ("$s", slotsJson), ("$g", System.Text.Json.JsonSerializer.Serialize(tags)),
            ("$a", accepted ? 1 : 0), ("$p", problems), ("$t", Now()));

    public string? LastAcceptedSlotsJson()
    {
        using var db = new SqliteConnection(_connection);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT slots FROM proposal WHERE accepted = 1 ORDER BY id DESC LIMIT 1";
        return cmd.ExecuteScalar() as string;
    }
}
