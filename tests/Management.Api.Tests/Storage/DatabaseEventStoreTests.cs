using Management.Api.Data;
using Management.Api.Notifier;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Storage;
using Management.Api.Tests.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Management.Api.Tests.Storage;

// Runs only with MGMT_TEST_DB set to a connection string of a throwaway TimescaleDB, e.g. on the server:
// docker run … -e MGMT_TEST_DB="Host=…;Database=test;Username=test;Password=test" … dotnet test
public sealed class DatabaseFactAttribute : FactAttribute
{
    public DatabaseFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MGMT_TEST_DB") is null)
            Skip = "needs MGMT_TEST_DB (a throwaway TimescaleDB)";
    }
}

// One database for all database tests: migrated once, used by one test class at a time
[CollectionDefinition(Name)]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
    public const string Name = "Database";
}

public sealed class DatabaseFixture : IDisposable
{
    public ServiceProvider? Services { get; }

    public DatabaseFixture()
    {
        if (Environment.GetEnvironmentVariable("MGMT_TEST_DB") is not { } connectionString)
            return;

        Services = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString))
            .BuildServiceProvider();

        // All migrations, from an empty database
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        db.Database.Migrate();
    }

    public IServiceScopeFactory Scopes => Services!.GetRequiredService<IServiceScopeFactory>();

    public async Task ResetAsync()
    {
        using var scope = Services!.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database
            .ExecuteSqlRawAsync("""TRUNCATE "Events", "States", "PendingChecks", "Notifications" RESTART IDENTITY""");
    }

    public AppDbContext NewContext() => Services!.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();

    public void Dispose() => Services?.Dispose();
}

[Collection(DatabaseCollection.Name)]
public class DatabaseEventStoreTests(DatabaseFixture database)
{
    private async Task<(DatabaseEventStore Store, PluginEngine Engine)> StartAsync(ManualTime time, RecordingSink sink)
    {
        var store = new DatabaseEventStore(database.Scopes);
        await store.LoadAsync(time.Now, CancellationToken.None);
        return (store, new PluginEngine(EngineHarness.ShippedDocker(), store, sink, time, TimeZoneInfo.Utc));
    }

    [DatabaseFact]
    public async Task Events_states_and_checks_survive_a_restart()
    {
        await database.ResetAsync();
        var time = new ManualTime(EngineHarness.Start);
        var sink = new RecordingSink();

        var (_, engine) = await StartAsync(time, sink);
        await engine.OutputAsync("docker", "event", EngineHarness.DockerRaw("die", "jellyfin", exitCode: 1), time.Now);

        // The API restarts: everything comes back from the database
        var (store, restarted) = await StartAsync(time, sink);
        Assert.Single(store.DueChecks("docker", time.Now.AddSeconds(10))); // the die is decided 10 s later
        time.Now += TimeSpan.FromSeconds(10);
        await restarted.RunDueChecksAsync();

        var crashed = store.OpenState("docker", "crashed", "jellyfin");
        Assert.NotNull(crashed);
        Assert.Equal(Value.Number(1), crashed.Data["exit_code"]);
        Assert.Equal("jellyfin crashed (exit code 1)", crashed.Message);
        Assert.Single(store.History("docker", "die", "jellyfin", time.Now.AddMinutes(-1), true, time.Now));

        time.Now += TimeSpan.FromSeconds(51); // 61 s after the die
        await restarted.RunDueChecksAsync();
        Assert.NotNull(store.OpenState("docker", "down", "jellyfin"));

        time.Now += TimeSpan.FromSeconds(10);
        await restarted.OutputAsync("docker", "event", EngineHarness.DockerRaw("start", "jellyfin"), time.Now);

        await using var db = database.NewContext();
        var down = await db.States.SingleAsync(s => s.Event == "down");
        Assert.Equal(EngineHarness.Start, down.OpenedAt);
        Assert.Equal(EngineHarness.Start.AddSeconds(71), down.EndedAt);
        Assert.Equal("jellyfin is running again after 1 min 11 s", down.EndMessage);
        Assert.Equal(1, await db.States.CountAsync(s => s.EndedAt == null));      // crashed waits for 2 stable minutes
        Assert.Equal(1, await db.PendingChecks.CountAsync(c => c.Event == "crashed"));
        Assert.Equal("warning", await db.Database
            .SqlQueryRaw<string>("""SELECT "Severity" AS "Value" FROM "States" WHERE "Event" = 'crashed'""").SingleAsync());
    }

    [DatabaseFact]
    public async Task Only_one_open_state_per_event_and_key_even_without_a_key()
    {
        await database.ResetAsync();
        var store = new DatabaseEventStore(database.Scopes);
        State NewState() => new()
        {
            Plugin = "p", Event = "e", Key = null, OpenedAt = EngineHarness.Start,
            Data = new Dictionary<string, Value>(), Message = "m",
        };

        await store.AddStateAsync(NewState());

        await Assert.ThrowsAsync<DbUpdateException>(() => store.AddStateAsync(NewState()));
    }

    [DatabaseFact]
    public async Task Pruning_deletes_old_building_blocks_from_the_database()
    {
        await database.ResetAsync();
        var time = new ManualTime(EngineHarness.Start);
        var (_, engine) = await StartAsync(time, new RecordingSink());
        await engine.OutputAsync("docker", "event", EngineHarness.DockerRaw("kill", "jellyfin"), time.Now);
        await engine.OutputAsync("docker", "event", EngineHarness.DockerRaw("die", "vault", exitCode: 1), time.Now);
        time.Now += TimeSpan.FromSeconds(10);
        await engine.RunDueChecksAsync(); // unexpected_die is decided 10 s after the die

        time.Now += TimeSpan.FromHours(2);
        await engine.PruneAsync();

        await using var db = database.NewContext();
        Assert.Equal(["crashed"], await db.Events.Select(o => o.Event).Distinct().ToListAsync());
    }

    [DatabaseFact]
    public async Task The_notification_store_queries_work_in_postgres()
    {
        await database.ResetAsync();
        var store = new DatabaseNotificationStore(database.Scopes);
        OutgoingNotification New(NotificationKind kind, NotificationChannel channel, long? stateId) => new()
        {
            Plugin = "docker", Event = "down", Key = "jellyfin", Severity = Management.Api.Plugins.Loading.Severity.Critical,
            StateId = stateId, Kind = kind, Channel = channel, CreatedAt = EngineHarness.Start, DueAt = EngineHarness.Start,
            Title = "docker: down (jellyfin)", Body = "down", Priority = Management.Api.Plugins.Loading.NtfyPriority.Urgent,
            Repeat = TimeSpan.FromHours(6),
        };

        var trigger = New(NotificationKind.Trigger, NotificationChannel.Ntfy, 7);
        await store.AddAsync(trigger);
        await store.AddAsync(New(NotificationKind.End, NotificationChannel.Ntfy, 7));
        await store.AddAsync(New(NotificationKind.Trigger, NotificationChannel.Email, 8));

        Assert.Equal(3, (await store.DueAsync(EngineHarness.Start)).Count);
        Assert.Single(await store.PendingAsync(7, NotificationKind.Trigger, NotificationKind.Repeat));
        Assert.Single(await store.PendingAsync("docker", "down", "jellyfin", NotificationKind.End));
        Assert.False(await store.AnySentAsync(7, NotificationKind.Trigger));

        trigger.Status = NotificationStatus.Sent;
        trigger.SentAt = EngineHarness.Start.AddMinutes(1);
        await store.UpdateAsync(trigger);

        Assert.True(await store.AnySentAsync(7, NotificationKind.Trigger));
        Assert.Equal(EngineHarness.Start.AddMinutes(1), await store.LastSentAsync("docker", "down", "jellyfin", NotificationChannel.Ntfy));
        Assert.Null(await store.LastSentAsync("docker", "down", "vault", NotificationChannel.Ntfy));

        await using var db = database.NewContext();
        var stored = await db.Notifications.SingleAsync(n => n.Id == trigger.Id);
        Assert.Equal((NotificationStatus.Sent, TimeSpan.FromHours(6)), (stored.Status, stored.Repeat));
        Assert.Equal("urgent", await db.Database
            .SqlQueryRaw<string>("""SELECT "Priority" AS "Value" FROM "Notifications" WHERE "Id" = {0}""", trigger.Id).SingleAsync());
    }
}
