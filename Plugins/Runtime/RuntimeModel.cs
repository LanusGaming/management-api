using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;

namespace Management.Api.Plugins.Runtime;

// One occurrence of an event (spec 7.3)
public sealed class Occurrence
{
    public long Id { get; set; }
    public required string Plugin { get; init; }
    public required string Event { get; init; }
    public string? Key { get; init; }

    // Time of the trigger, not of the decision (spec 4.4)
    public required DateTimeOffset Time { get; init; }
    public required DateTimeOffset DecidedAt { get; init; }
    public Severity? Severity { get; init; }
    public required string Message { get; init; }
    public required IReadOnlyDictionary<string, Value> Data { get; init; }
    public long? StateId { get; set; }

    // The source output or event that triggered it, e.g. "docker.event" or "unexpected_die"
    public required string TriggeredBy { get; init; }

    // As seen by expressions: the data plus key and time
    public Value ToRecord() => Records.With(Data, Key, Time);
}

// An open or ended state (an event with `end`)
public sealed class State
{
    public long Id { get; set; }
    public required string Plugin { get; init; }
    public required string Event { get; init; }
    public string? Key { get; init; }
    public Severity? Severity { get; init; }
    public required DateTimeOffset OpenedAt { get; init; }
    public required IReadOnlyDictionary<string, Value> Data { get; init; }
    public required string Message { get; init; }
    public int Repeats { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? EndMessage { get; set; }

    // Why it ended when it wasn't its `end` clause: "manual", "removed"
    public string? EndReason { get; set; }

    public bool IsOpen => EndedAt is null;
    public TimeSpan? Duration => EndedAt - OpenedAt;
}

public enum CheckKind { Open, End }

// A decision waiting for its future windows to pass (spec 5.6)
public sealed class PendingCheck
{
    public long Id { get; set; }
    public required string Plugin { get; init; }
    public required string Event { get; init; }
    public required CheckKind Kind { get; init; }
    public required DateTimeOffset DueAt { get; init; }

    // A copy of the trigger, so the check can be decided even after a restart
    public required Firing Trigger { get; init; }

    // End checks: the state they would end
    public long? StateId { get; init; }

    // The event's hash when the check was made; checks of changed events are dropped (spec 7.4)
    public required string Hash { get; init; }
}

// Something that fired: a source output or an event occurrence, as a trigger for other events
public sealed record Firing(
    string Name,
    string? Key,
    DateTimeOffset Time,
    IReadOnlyDictionary<string, Value> Fields,
    long? OccurrenceId = null)
{
    public Value ToRecord() => Records.With(Fields, Key, Time);
}

internal static class Records
{
    public static Value With(IReadOnlyDictionary<string, Value> fields, string? key, DateTimeOffset time)
    {
        var all = new Dictionary<string, Value>(fields, StringComparer.Ordinal)
        {
            ["key"] = Value.String(key),
            ["time"] = Value.Time(time),
        };
        return Value.Record(all);
    }

    // Keys are text; other values are converted the way string() does
    public static string? KeyText(Value value) => value.Kind switch
    {
        ValueKind.Null => null,
        ValueKind.String => value.AsString,
        _ => Functions.ToText(value)
    };
}
