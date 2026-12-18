using Management.Api.Features.Shared;
using Npgsql;

namespace Management.Api.Features.Metrics;

// Which tables a history request reads and how wide its buckets are. The raw tables (host and containers)
// have the same 1m/5m/15m rollups.
public sealed record HistoryWindow(DateTime From, DateTime To, string TableSuffix, bool IsRaw, TimeSpan Width)
{
    // Where history comes from, finest first: raw samples and the rollups from the HostAndFileMetrics
    // migration, each only reaching back as far as its retention policy.
    private static readonly (string Suffix, bool IsRaw, TimeSpan Resolution, TimeSpan Retention)[] Sources =
    [
        ("", true, TimeSpan.FromSeconds(1), TimeSpan.FromDays(1)),
        ("1m", false, TimeSpan.FromMinutes(1), TimeSpan.FromDays(30)),
        ("5m", false, TimeSpan.FromMinutes(5), TimeSpan.FromDays(365)),
        ("15m", false, TimeSpan.FromMinutes(15), TimeSpan.MaxValue),
    ];

    // Without a step: the finest source that covers `from`, at its own resolution. With one: the coarsest
    // source it's a multiple of (cheaper to read). A step no source can deliver is refused, never changed:
    // the answer doesn't say which step it has, so the client has to be able to rely on it.
    public static HistoryWindow? Resolve(DateTimeOffset from, DateTimeOffset to, TimeSpan? step, DateTimeOffset now, out string? error)
    {
        error = null;
        var covering = Sources.Where(s => s.Retention >= now - from).ToList();
        var finest = covering[0];
        var width = step ?? finest.Resolution;
        var source = covering.LastOrDefault(s => width > TimeSpan.Zero && width.Ticks % s.Resolution.Ticks == 0);
        if (source == default)
        {
            var available = Durations.Format(finest.Resolution);
            error = $"A step of {Durations.Format(width)} isn't available for this period: use {available} or a multiple of it";
            return null;
        }
        return new HistoryWindow(from.UtcDateTime, to.UtcDateTime, source.Suffix, source.IsRaw, width);
    }

    public string Table(string rawTable) => rawTable + TableSuffix;

    // Column holding a row's time in the chosen source
    public string TimeColumn => IsRaw ? "\"RecordedAt\"" : "\"Bucket\"";

    public List<NpgsqlParameter> Parameters() =>
    [
        new("width", Width),
        new("from", From),
        new("to", To),
    ];
}
