using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using TestControllerGrpc.Core.Timeline;
using TestControllerGrpc.Services;

namespace TestController.Persistence.RunHistory;

/// <summary>Row of the ActionDurationSamples table.</summary>
public sealed class ActionDurationRow
{
    public string Id { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string Pipeline { get; set; } = "";
    public string GroupPath { get; set; } = "";
    public bool GroupPathKnown { get; set; }
    public string StepTag { get; set; } = "";
    public int Occurrence { get; set; }
    public string Agent { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public double DurationSeconds { get; set; }
    public int? ExitCode { get; set; }
    public double? RebootSeconds { get; set; }
}

/// <summary>
/// Run-history database (run-history.db), separate from orchestrator.db so it exists in every mode and never shares
/// RBAC migrations. Created with EnsureCreated: the data is append-only and capped per step.
/// </summary>
public sealed class RunHistoryDbContext : DbContext
{
    public RunHistoryDbContext(DbContextOptions<RunHistoryDbContext> options) : base(options) { }

    public DbSet<ActionDurationRow> ActionDurationSamples => Set<ActionDurationRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ActionDurationRow>(e =>
        {
            e.ToTable("ActionDurationSamples");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.SessionId, x.Pipeline, x.GroupPath, x.StepTag, x.Occurrence, x.Agent }).IsUnique();
            e.HasIndex(x => new { x.Pipeline, x.StepTag });
        });
    }
}

/// <summary>
/// SQLite-backed <see cref="IActionDurationHistory"/>. Enqueue never blocks; <see cref="FlushAsync"/> (driven by
/// <see cref="ActionDurationDrainWorker"/>) writes, skips duplicates and keeps the newest <see cref="KeepPerStep"/> per step and agent.
/// </summary>
public sealed class SqliteActionDurationHistory : IActionDurationHistory
{
    public const int KeepPerStep = 20;

    private readonly Channel<ActionDurationSample> _queue = Channel.CreateBounded<ActionDurationSample>(
        new BoundedChannelOptions(20_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly DbContextOptions<RunHistoryDbContext> _options;
    private readonly IAppLogger? _logger;
    private readonly SemaphoreSlim _createLock = new(1, 1);
    private bool _created;

    public SqliteActionDurationHistory(string databasePath, IAppLogger? logger = null)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        _logger = logger;
        // Pooling off: a pooled handle would keep the file open after use and block deploy backups and test cleanup.
        _options = new DbContextOptionsBuilder<RunHistoryDbContext>()
            .UseSqlite($"Data Source={DatabasePath};Default Timeout=5;Pooling=False")
            .Options;
    }

    public string DatabasePath { get; }

    internal ChannelReader<ActionDurationSample> Reader => _queue.Reader;

    public void Enqueue(IReadOnlyList<ActionDurationSample> samples)
    {
        foreach (var sample in samples) _queue.Writer.TryWrite(sample);
    }

    public async Task<IReadOnlyList<ActionDurationSample>> GetSamplesAsync(string pipeline, CancellationToken ct)
    {
        await EnsureCreatedAsync(ct).ConfigureAwait(false);
        await using var db = new RunHistoryDbContext(_options);
        var rows = await db.ActionDurationSamples.AsNoTracking()
            .Where(r => r.Pipeline == pipeline)
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.OrderByDescending(r => r.StartedUtc).Select(ToSample).ToList();
    }

    /// <summary>Writes everything queued so far. Returns the number of new rows.</summary>
    internal async Task<int> FlushAsync(CancellationToken ct)
    {
        var batch = new List<ActionDurationSample>();
        while (_queue.Reader.TryRead(out var sample)) batch.Add(sample);
        if (batch.Count == 0) return 0;

        await EnsureCreatedAsync(ct).ConfigureAwait(false);
        await using var db = new RunHistoryDbContext(_options);

        var sessionIds = batch.Select(s => s.SessionId).Distinct().ToList();
        var existing = (await db.ActionDurationSamples.AsNoTracking()
                .Where(r => sessionIds.Contains(r.SessionId))
                .Select(r => new { r.SessionId, r.Pipeline, r.GroupPath, r.StepTag, r.Occurrence, r.Agent })
                .ToListAsync(ct).ConfigureAwait(false))
            .Select(k => Key(k.SessionId, k.Pipeline, k.GroupPath, k.StepTag, k.Occurrence, k.Agent))
            .ToHashSet(StringComparer.Ordinal);

        var added = new List<ActionDurationRow>();
        foreach (var sample in batch)
        {
            var row = ToRow(sample);
            if (!existing.Add(Key(row.SessionId, row.Pipeline, row.GroupPath, row.StepTag, row.Occurrence, row.Agent))) continue;
            added.Add(row);
        }
        if (added.Count == 0) return 0;

        db.ActionDurationSamples.AddRange(added);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        foreach (var step in added.Select(r => new { r.Pipeline, r.GroupPath, r.GroupPathKnown, r.StepTag, r.Occurrence, r.Agent }).Distinct())
        {
            var surplus = await db.ActionDurationSamples
                .Where(r => r.Pipeline == step.Pipeline && r.GroupPath == step.GroupPath && r.GroupPathKnown == step.GroupPathKnown
                            && r.StepTag == step.StepTag && r.Occurrence == step.Occurrence && r.Agent == step.Agent)
                .OrderByDescending(r => r.StartedUtc)
                .Skip(KeepPerStep)
                .Select(r => r.Id)
                .ToListAsync(ct).ConfigureAwait(false);
            if (surplus.Count > 0)
                await db.ActionDurationSamples.Where(r => surplus.Contains(r.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
        return added.Count;
    }

    /// <summary>Drains the queue until cancelled, then flushes what is left.</summary>
    internal async Task DrainAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await _queue.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) break;
                await FlushAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.Error("RunHistory", $"Could not write duration samples to {DatabasePath}", ex);
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        try { await FlushAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _logger?.Error("RunHistory", "Final flush of duration samples failed", ex); }
    }

    private async Task EnsureCreatedAsync(CancellationToken ct)
    {
        if (_created) return;
        await _createLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_created) return;
            Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
            await using var db = new RunHistoryDbContext(_options);
            await db.Database.EnsureCreatedAsync(ct).ConfigureAwait(false);
            _created = true;
        }
        finally { _createLock.Release(); }
    }

    private static string Key(string session, string pipeline, string groupPath, string tag, int occurrence, string agent)
        => string.Join('\u0001', session, pipeline, groupPath, tag, occurrence, agent);

    private static ActionDurationRow ToRow(ActionDurationSample s) => new()
    {
        Id = Guid.NewGuid().ToString(),
        SessionId = s.SessionId,
        Pipeline = s.Pipeline,
        GroupPath = s.GroupPath ?? "",
        GroupPathKnown = s.GroupPath is not null,
        StepTag = s.StepTag,
        Occurrence = s.Occurrence,
        Agent = s.Agent,
        StartedUtc = DateTime.SpecifyKind(s.StartedUtc, DateTimeKind.Utc),
        DurationSeconds = s.DurationSeconds,
        ExitCode = s.ExitCode,
        RebootSeconds = s.RebootSeconds,
    };

    private static ActionDurationSample ToSample(ActionDurationRow r) => new(
        r.SessionId, r.Pipeline, r.GroupPathKnown ? r.GroupPath : null, r.StepTag, r.Occurrence, r.Agent,
        DateTime.SpecifyKind(r.StartedUtc, DateTimeKind.Utc), r.DurationSeconds, r.ExitCode, r.RebootSeconds);
}

/// <summary>Backfills the history once from the session file, then drains <see cref="SqliteActionDurationHistory"/>.</summary>
public sealed class ActionDurationDrainWorker : BackgroundService
{
    private readonly SqliteActionDurationHistory _history;
    private readonly ActionDurationRecorder _recorder;

    public ActionDurationDrainWorker(SqliteActionDurationHistory history, ActionDurationRecorder recorder)
    {
        _history = history;
        _recorder = recorder;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        _recorder.Backfill();
        await _history.DrainAsync(stoppingToken).ConfigureAwait(false);
    }
}
