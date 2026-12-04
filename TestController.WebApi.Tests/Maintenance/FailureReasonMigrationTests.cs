using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using TestController.Api;
using TestController.Persistence;
using TestController.Persistence.Maintenance;
using TestControllerGrpc.Core.Maintenance;

namespace TestController.WebApi.Tests.Maintenance;

/// <summary>Part 2a item 4: the FailureReason column arrives through the normal startup migration, after a backup.</summary>
public sealed class FailureReasonMigrationTests : IDisposable
{
    private const string PreviousMigration = "20260904131727_AddMaintenanceOperations";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "failreason-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly DbContextOptions<OrchestratorDbContext> _options;

    public FailureReasonMigrationTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_dir, "orchestrator.db")}",
                s => s.MigrationsAssembly(typeof(OrchestratorDbContext).Assembly.GetName().Name))
            .Options;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private sealed class Factory(DbContextOptions<OrchestratorDbContext> options) : IDbContextFactory<OrchestratorDbContext>
    {
        public OrchestratorDbContext CreateDbContext() => new(options);
    }

    /// <summary>A database as JVGR22 has it today: migrated up to AddMaintenanceOperations, with one failed reboot.</summary>
    private async Task SeedTodaysDatabaseAsync()
    {
        await using var db = new OrchestratorDbContext(_options);
        await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO MaintenanceOperations (Id, NodeId, Kind, State, Phase, TriggerSource, StartedUtc) " +
            "VALUES ('11111111-1111-1111-1111-111111111111', 'JVHIST', 1, 3, 3, 0, '2026-12-05 01:38:12+00:00')");
    }

    [Fact]
    public async Task StartAsync_Should_BackUpThenAddTheColumn_When_TheDatabaseIsOneMigrationBehind()
    {
        await SeedTodaysDatabaseAsync();

        await new DatabaseInitializerService(new Factory(_options), NullLogger<DatabaseInitializerService>.Instance)
            .StartAsync(CancellationToken.None);

        var backup = Assert.Single(Directory.GetFiles(_dir, "orchestrator.db.bak-*"));
        Assert.EndsWith("_AddMaintenanceFailureReason", backup);
        await using (var copy = new SqliteConnection($"Data Source={backup};Mode=ReadOnly;Pooling=False"))
        {
            await copy.OpenAsync();
            await using var count = copy.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM MaintenanceOperations";
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
        }

        var store = new MaintenanceOperationStore(new Factory(_options));
        var old = await store.GetAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"), CancellationToken.None);
        Assert.NotNull(old);
        Assert.Null(old!.FailureReason);

        var op = new MaintenanceOperation
        {
            Id = Guid.NewGuid(), NodeId = "JVGR2", Kind = MaintenanceKind.Reboot, State = MaintenanceOperationState.Failed,
            TriggerSource = MaintenanceTriggerSource.FleetPanel,
            StartedUtc = DateTimeOffset.UtcNow, FailureReason = MaintenanceFailureReasons.AgentUnreachableBeforeReboot,
        };
        await store.SaveAsync(op, CancellationToken.None);
        Assert.Equal(MaintenanceFailureReasons.AgentUnreachableBeforeReboot,
            (await store.GetAsync(op.Id, CancellationToken.None))!.FailureReason);
    }

    [Fact]
    public async Task StartAsync_Should_NotBackUp_When_TheDatabaseIsNew()
    {
        await new DatabaseInitializerService(new Factory(_options), NullLogger<DatabaseInitializerService>.Instance)
            .StartAsync(CancellationToken.None);

        Assert.Empty(Directory.GetFiles(_dir, "orchestrator.db.bak-*"));
    }
}
