using System.Buffers.Text;
using System.Text;
using System.Text.Json.Serialization;

namespace Management.Api.Features.Shared;

// A page of a list (docs/api.md, section 2): the items, and a cursor for the next page, left out on the
// last one
public sealed record ListResponse<T>(
    IReadOnlyList<T> Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Next);

public static class Lists
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 1000;

    public static int Limit(int? limit) => Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

    // The cursor is an opaque text to clients; inside, it's the id the next page continues after
    public static string Cursor(long id) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"id:{id}"));

    public static bool TryReadCursor(string? cursor, out long? id)
    {
        id = null;
        if (cursor is null)
            return true;
        try
        {
            var text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
            if (text.StartsWith("id:") && long.TryParse(text[3..], out var value))
            {
                id = value;
                return true;
            }
        }
        catch (FormatException)
        {
        }
        return false;
    }
}

// A time window: `range` back from `to` (default now), or `from`/`to`; without either, the default range
public static class TimeWindow
{
    public static (DateTimeOffset From, DateTimeOffset To)? Parse(string? range, DateTimeOffset? from, DateTimeOffset? to,
        TimeSpan defaultRange, DateTimeOffset now, out string? error)
    {
        error = null;
        var end = to ?? now;
        if (from is not null)
        {
            if (range is not null)
            {
                error = "Use either range or from, not both";
                return null;
            }
            if (from >= end)
            {
                error = "from must be before to";
                return null;
            }
            return (from.Value, end);
        }

        var length = defaultRange;
        if (range is not null)
        {
            if (Durations.Parse(range) is not { } parsed)
            {
                error = $"Invalid range '{range}', expected a number and a unit (s, m, h, d, w), e.g. 90m or 7d";
                return null;
            }
            length = parsed;
        }
        return (end - length, end);
    }
}

// "<number><unit>" with s, m, h, d or w, as in range and step
public static class Durations
{
    public static TimeSpan? Parse(string text)
    {
        if (text.Length < 2 || !int.TryParse(text[..^1], out var value) || value <= 0)
            return null;
        return text[^1] switch
        {
            's' => TimeSpan.FromSeconds(value),
            'm' => TimeSpan.FromMinutes(value),
            'h' => TimeSpan.FromHours(value),
            'd' => TimeSpan.FromDays(value),
            'w' => TimeSpan.FromDays(value * 7),
            _ => null,
        };
    }

    // The largest unit that divides it: 300 s → "5m", 86400 s → "1d"
    public static string Format(TimeSpan span)
    {
        var seconds = (long)span.TotalSeconds;
        foreach (var (unit, size) in new[] { ('w', 604800L), ('d', 86400L), ('h', 3600L), ('m', 60L) })
            if (seconds >= size && seconds % size == 0)
                return $"{seconds / size}{unit}";
        return $"{seconds}s";
    }
}
