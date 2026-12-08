using Management.Api.Plugins.Language;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Storage;

namespace Management.Api.Tests.Storage;

public class ValueJsonTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 8, 12, 30, 15, 123, TimeSpan.Zero);

    [Fact]
    public void Every_kind_of_value_survives_a_round_trip()
    {
        var fields = new Dictionary<string, Value>
        {
            ["null"] = Value.Null,
            ["bool"] = Value.True,
            ["number"] = Value.Number(137.5),
            ["text"] = Value.String("health_status: \"unhealthy\""),
            ["duration"] = Value.Duration(TimeSpan.FromMinutes(-90)),
            ["time"] = Value.Time(At),
            ["list"] = Value.List([Value.Number(1), Value.String("a"), Value.Duration(TimeSpan.FromSeconds(5)), Value.Null]),
            ["record"] = Value.Record(new Dictionary<string, Value>
            {
                ["inner"] = Value.Number(1),
                ["when"] = Value.Time(At.AddDays(-1)),
            }),
        };

        var back = ValueJson.DeserializeFields(ValueJson.SerializeFields(fields));

        Assert.Equal(fields.Count, back.Count);
        foreach (var (name, value) in fields)
            Assert.Equal(value, back[name]);
    }

    [Fact]
    public void Durations_and_times_are_marked_in_json()
    {
        var json = ValueJson.SerializeFields(new Dictionary<string, Value>
        {
            ["d"] = Value.Duration(TimeSpan.FromSeconds(30)),
            ["t"] = Value.Time(At),
        });

        Assert.Equal("""{"d":{"$duration":30},"t":{"$time":"2026-12-08T12:30:15.1230000+00:00"}}""", json);
    }

    [Fact]
    public void Firings_survive_a_round_trip()
    {
        var firing = new Firing("docker.event", "jellyfin", At,
            new Dictionary<string, Value> { ["exit_code"] = Value.Number(1) }, OccurrenceId: 42);

        var back = ValueJson.DeserializeFiring(ValueJson.SerializeFiring(firing));

        Assert.Equal((firing.Name, firing.Key, firing.Time, firing.OccurrenceId), (back.Name, back.Key, back.Time, back.OccurrenceId));
        Assert.Equal(Value.Number(1), back.Fields["exit_code"]);

        var keyless = ValueJson.DeserializeFiring(ValueJson.SerializeFiring(firing with { Key = null, OccurrenceId = null }));
        Assert.Null(keyless.Key);
        Assert.Null(keyless.OccurrenceId);
    }
}
