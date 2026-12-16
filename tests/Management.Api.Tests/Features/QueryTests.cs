using Management.Api.Features.Events;
using Management.Api.Features.Metrics;
using Management.Api.Models;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Tests.Runtime;
using Management.Api.Tests.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Management.Api.Tests.Features;

// The SQL of the history and event queries, against a throwaway TimescaleDB (MGMT_TEST_DB)
[Collection(DatabaseCollection.Name)]
public class MetricHistoryQueryTests(DatabaseFixture database)
{
    [DatabaseFact]
    public async Task Host_and_container_history_come_back_as_series()
    {
        var db = database.NewContext();
        await db.Database.ExecuteSqlRawAsync("""TRUNCATE "HostMetrics", "ContainerMetrics" """);
        var now = DateTimeOffset.UtcNow;
        var t0 = now.AddMinutes(-10).UtcDateTime;
        for (var i = 0; i < 3; i++)
        {
            db.HostMetrics.Add(new HostMetric { Metric = "cpu.percent", RecordedAt = t0.AddSeconds(i), Value = 10 * (i + 1) });
            db.HostMetrics.Add(new HostMetric { Metric = "net.br0.rx", RecordedAt = t0.AddSeconds(i), Value = 5 });
            foreach (var name in new[] { "jellyfin", "host" })
                db.ContainerMetrics.Add(new ContainerMetric
                {
                    ContainerName = name, RecordedAt = t0.AddSeconds(i), ContainerId = "x", CpuPercent = 1, MemoryBytes = 100,
                });
        }
        await db.SaveChangesAsync();

        var errors = new Dictionary<string, string[]>();
        var groups = MetricGroup.From([], [], [
            new MetricGroupQuery { Target = ["host"], Metric = ["cpu.*"] },
            new MetricGroupQuery { Target = ["container.host"], Metric = ["memory.used"] },
            new MetricGroupQuery { Target = ["host"], Metric = ["cpu.percent"] }, // overlaps the first
        ], errors);
        // No step: the raw 1-second samples (the 1-minute rollup is filled later by a TimescaleDB job)
        var result = await MetricHistory.QueryAsync(db, groups, now.AddHours(-1), now, null, now);

        Assert.Equal("1s", result.Step);
        Assert.Equal([("host", "cpu.percent"), ("container.host", "memory.used")], result.Series.Select(s => (s.Target, s.Metric)));
        Assert.Equal(3, result.Series[0].Points.Count);                        // not doubled by the overlap
        Assert.Equal([10.0, 10.0, 10.0], result.Series[0].Points[0][1..]);     // average, min, max
    }
}

[Collection(DatabaseCollection.Name)]
public class EventQueryTests(DatabaseFixture database)
{
    [DatabaseFact]
    public async Task Events_filter_by_source_state_and_page_with_a_cursor()
    {
        await database.ResetAsync();
        var store = new Management.Api.Plugins.Storage.DatabaseEventStore(database.Scopes);
        var time = DateTimeOffset.UtcNow.AddMinutes(-5);
        var state = new State
        {
            Plugin = "docker", Event = "down", Key = "jellyfin", Severity = Severity.Critical, OpenedAt = time,
            Data = new Dictionary<string, Value>(), Message = "jellyfin is down",
        };
        await store.AddStateAsync(state);
        for (var i = 0; i < 5; i++)
            await store.AddOccurrenceAsync(new Occurrence
            {
                Plugin = i < 3 ? "docker" : "backrest", Event = i == 0 ? "down" : "info", Key = "jellyfin",
                Time = time.AddSeconds(i), DecidedAt = time, Severity = i == 0 ? Severity.Critical : null, Message = $"m{i}",
                Data = new Dictionary<string, Value>(), TriggeredBy = "t", StateId = i == 0 ? state.Id : null,
            });

        using var scope = database.Scopes.CreateScope();
        var controller = new EventsController(scope.ServiceProvider.GetRequiredService<Management.Api.Data.AppDbContext>(),
            new Management.Api.Services.Broadcaster<EventItem>(), TimeProvider.System);

        async Task<Management.Api.Features.Shared.ListResponse<EventItem>> List(string[] source, bool? withState, string? after, int? limit) =>
            (Management.Api.Features.Shared.ListResponse<EventItem>)((Microsoft.AspNetCore.Mvc.OkObjectResult)
                await controller.List(source, [], withState, [], [], null, null, null, null, after, limit)).Value!;

        var docker = await List(["plugin.docker"], null, null, 2);
        Assert.Equal(["m2", "m1"], docker.Items.Select(e => e.Message));
        Assert.NotNull(docker.Next);
        var rest = await List(["plugin.docker"], null, docker.Next, 2);
        Assert.Equal(["m0"], rest.Items.Select(e => e.Message));
        Assert.Null(rest.Next);

        var problems = await List([], true, null, null);
        var down = Assert.Single(problems.Items);
        Assert.Equal(("plugin.docker", "critical", "jellyfin is down"), (down.Source, down.Severity, down.State!.Message));

        Assert.Equal(5, (await List(["plugin.*"], null, null, null)).Items.Count);
        Assert.Empty((await List(["docker.docker"], null, null, null)).Items);
    }
}
