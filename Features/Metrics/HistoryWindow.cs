using Npgsql;

namespace Management.Api.Features.Metrics;

// Which table a history request reads and how wide its buckets are. The raw tables (host and containers)
// have the same 1m/5m/15m rollups.
public sealed record HistoryWindow(DateTime From, DateTime To, string Table, bool IsRaw, TimeSpan Width)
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

    // Bucket widths a response can have. Fixed steps keep buckets lined up between requests, and only
    // multiples of the source's resolution are used, so every bucket combines the same number of rows.
    private static readonly TimeSpan[] Widths =
        [.. new[] { 1, 2, 5, 10, 15, 30 }.Select(s => TimeSpan.FromSeconds(s)),
         .. new[] { 1, 2, 5, 10, 15, 30 }.Select(m => TimeSpan.FromMinutes(m)),
         .. new[] { 1, 2, 3, 6, 12 }.Select(h => TimeSpan.FromHours(h)),
         .. new[] { 1, 2, 7 }.Select(d => TimeSpan.FromDays(d))];

    // Without a step: the finest source that covers `from`, at its own resolution. With one: the coarsest
    // source that still gives that much detail (cheaper), and the next fixed width at least that wide.
    public static HistoryWindow Resolve(string rawTable, DateTimeOffset from, DateTimeOffset to, TimeSpan? step, DateTimeOffset now)
    {
        var desired = step ?? TimeSpan.Zero;
        var covering = Sources.Where(s => s.Retention >= now - from).ToList();
        var source = covering.LastOrDefault(s => s.Resolution <= desired, covering.First());
        var width = Widths.FirstOrDefault(w => w >= desired && w >= source.Resolution && w.Ticks % source.Resolution.Ticks == 0);
        if (width == default)
            width = TimeSpan.FromDays(Math.Ceiling(desired.TotalDays));

        return new HistoryWindow(from.UtcDateTime, to.UtcDateTime, rawTable + source.Suffix, source.IsRaw, width);
    }

    // Column holding a row's time in the chosen source
    public string TimeColumn => IsRaw ? "\"RecordedAt\"" : "\"Bucket\"";

    public List<NpgsqlParameter> Parameters() =>
    [
        new("width", Width),
        new("from", From),
        new("to", To),
    ];
}
