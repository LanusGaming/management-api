using System.Text.Json;

namespace Management.Api.Plugins.Language;

public enum ValueKind { Null, Bool, Number, String, Duration, Time, Record, List }

// A runtime value of the plugin language. Records hold named fields: raw source input (e.g. a Docker
// event message), the declared data of a source output, or an event occurrence.
public sealed class Value : IEquatable<Value>
{
    private readonly object? _raw;

    private Value(ValueKind kind, object? raw)
    {
        Kind = kind;
        _raw = raw;
    }

    public ValueKind Kind { get; }

    public static readonly Value Null = new(ValueKind.Null, null);
    public static readonly Value True = new(ValueKind.Bool, true);
    public static readonly Value False = new(ValueKind.Bool, false);

    public static Value Bool(bool value) => value ? True : False;
    public static Value Number(double value) => double.IsFinite(value) ? new(ValueKind.Number, value) : Null;
    public static Value String(string? value) => value is null ? Null : new(ValueKind.String, value);
    public static Value Duration(TimeSpan value) => new(ValueKind.Duration, value);
    public static Value Time(DateTimeOffset value) => new(ValueKind.Time, value);
    public static Value Record(IReadOnlyDictionary<string, Value> fields) => new(ValueKind.Record, fields);
    public static Value List(IReadOnlyList<Value> items) => new(ValueKind.List, items);

    public bool IsNull => Kind == ValueKind.Null;

    // Only `true` counts as true; null and every other value count as false
    public bool IsTrue => Kind == ValueKind.Bool && (bool)_raw!;

    public bool AsBool => (bool)_raw!;
    public double AsNumber => (double)_raw!;
    public string AsString => (string)_raw!;
    public TimeSpan AsDuration => (TimeSpan)_raw!;
    public DateTimeOffset AsTime => (DateTimeOffset)_raw!;
    public IReadOnlyDictionary<string, Value> AsRecord => (IReadOnlyDictionary<string, Value>)_raw!;
    public IReadOnlyList<Value> AsList => (IReadOnlyList<Value>)_raw!;

    // Field of a record; null for missing fields and for anything that isn't a record
    public Value Field(string name) =>
        Kind == ValueKind.Record && AsRecord.TryGetValue(name, out var value) ? value : Null;

    // JSON objects become records, arrays lists
    public static Value FromJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => List(element.EnumerateArray().Select(FromJson).ToList()),
        JsonValueKind.Object => Record(element.EnumerateObject()
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => FromJson(g.Last().Value), StringComparer.Ordinal)),
        JsonValueKind.String => String(element.GetString()),
        JsonValueKind.Number => Number(element.GetDouble()),
        JsonValueKind.True => True,
        JsonValueKind.False => False,
        _ => Null
    };

    public bool Equals(Value? other)
    {
        if (other is null || Kind != other.Kind)
            return false;

        return Kind switch
        {
            ValueKind.Null => true,
            ValueKind.Record => RecordEquals(AsRecord, other.AsRecord),
            ValueKind.List => AsList.Count == other.AsList.Count && AsList.Zip(other.AsList).All(p => p.First.Equals(p.Second)),
            _ => Equals(_raw, other._raw)
        };
    }

    private static bool RecordEquals(IReadOnlyDictionary<string, Value> a, IReadOnlyDictionary<string, Value> b) =>
        ReferenceEquals(a, b)
        || (a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var other) && pair.Value.Equals(other)));

    public override bool Equals(object? obj) => obj is Value other && Equals(other);

    public override int GetHashCode() => Kind switch
    {
        ValueKind.Record => HashCode.Combine(Kind, AsRecord.Count),
        ValueKind.List => HashCode.Combine(Kind, AsList.Count),
        _ => HashCode.Combine(Kind, _raw)
    };

    public override string ToString() => Kind switch
    {
        ValueKind.Null => "null",
        ValueKind.String => $"\"{AsString}\"",
        ValueKind.Record => "{" + string.Join(", ", AsRecord.Select(p => $"{p.Key}: {p.Value}")) + "}",
        ValueKind.List => "[" + string.Join(", ", AsList.Select(v => v.ToString())) + "]",
        _ => ValueFormatter.Format(this, TimeZoneInfo.Utc, DateTimeOffset.MinValue)
    };
}
