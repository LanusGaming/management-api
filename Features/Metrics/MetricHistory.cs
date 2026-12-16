using Management.Api.Data;
using Management.Api.Features.Shared;
using Management.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Management.Api.Features.Metrics;

// GET /api/metrics: history of the host and the containers from the raw tables and their rollups
public static class MetricHistory
{
    // Container metric name → column in ContainerMetrics (rollups have <column>Avg/Min/Max)
    public static readonly IReadOnlyDictionary<string, string> ContainerColumns = new Dictionary<string, string>
    {
        ["cpu.percent"] = "CpuPercent",
        ["memory.used"] = "MemoryBytes",
        ["net.rx"] = "NetworkRxBytesPerSecond",
        ["net.tx"] = "NetworkTxBytesPerSecond",
        ["file.read"] = "FileReadBytesPerSecond",
        ["file.write"] = "FileWriteBytesPerSecond",
    };

    public sealed record Series(string Target, string Metric, List<object[]> Points);
    public sealed record Response(DateTimeOffset From, DateTimeOffset To, string Step, List<Series> Series);

    public static async Task<Response> QueryAsync(AppDbContext db, List<MetricGroup> groups,
        DateTimeOffset from, DateTimeOffset to, TimeSpan? step, DateTimeOffset now)
    {
        var hostWindow = HistoryWindow.Resolve("HostMetrics", from, to, step, now);
        var containerWindow = HistoryWindow.Resolve("ContainerMetrics", from, to, step, now);

        // One query per group; groups that overlap return the same series twice, which are merged
        var series = new Dictionary<(string Target, string Metric), Series>();
        foreach (var group in groups)
        {
            if (group.WantsHost)
                foreach (var row in await HostRowsAsync(db, hostWindow, group))
                    Add(series, MetricGroup.HostTarget, row);

            var names = group.ContainerNames; // null = all containers, empty = none
            if (names is not { Length: 0 })
            {
                var metrics = ContainerColumns.Keys.Where(m => Pattern.AnyMatches(group.Metrics, m)).ToList();
                if (metrics.Count > 0)
                    foreach (var row in await ContainerRowsAsync(db, containerWindow, names, metrics))
                        Add(series, MetricGroup.ContainerTarget(row.Series), row);
            }
        }

        return new Response(from, to, Durations.Format(hostWindow.Width),
            [.. series.Values.OrderBy(s => s.Target == MetricGroup.HostTarget ? "" : s.Target).ThenBy(s => s.Metric)]);
    }

    private static void Add(Dictionary<(string, string), Series> series, string target, HistoryRow row)
    {
        var key = (target, row.Metric);
        if (!series.TryGetValue(key, out var existing))
            series[key] = existing = new Series(target, row.Metric, []);
        else if (existing.Points.Count > 0 && (DateTime)existing.Points[^1][0] >= row.Bucket)
            return; // already added by another group
        existing.Points.Add([DateTime.SpecifyKind(row.Bucket, DateTimeKind.Utc), row.Value, row.Min, row.Max]);
    }

    // One row per metric and bucket; raw samples are aggregated directly, rollups combine their avg/min/max
    private static Task<List<HistoryRow>> HostRowsAsync(AppDbContext db, HistoryWindow window, MetricGroup group)
    {
        var aggregates = window.IsRaw
            ? """avg("Value") AS "Value", min("Value") AS "Min", max("Value") AS "Max" """
            : """avg("ValueAvg") AS "Value", min("ValueMin") AS "Min", max("ValueMax") AS "Max" """;
        var parameters = window.Parameters();
        var filter = "";
        if (group.Metrics.Length > 0)
        {
            parameters.Add(new NpgsqlParameter("metrics", group.Metrics.Select(m => m.ToLike()).ToArray()));
            filter = """AND "Metric" LIKE ANY(@metrics)""";
        }

        // Only table and column names from the fixed lists above go into the text; values are parameters
        var sql = $"""
            SELECT '' AS "Series", "Metric", time_bucket(@width, {window.TimeColumn}) AS "Bucket", {aggregates}
            FROM "{window.Table}"
            WHERE {window.TimeColumn} >= @from AND {window.TimeColumn} < @to {filter}
            GROUP BY 2, 3
            ORDER BY 2, 3
            """;
        return db.Database.SqlQueryRaw<HistoryRow>(sql, [.. parameters]).ToListAsync();
    }

    // The chosen columns become one row per metric (LATERAL VALUES), then the same re-bucketing. Buckets
    // without a value (metrics that didn't exist yet back then) are left out.
    private static Task<List<HistoryRow>> ContainerRowsAsync(AppDbContext db, HistoryWindow window, Pattern[]? names,
        List<string> metrics)
    {
        var values = string.Join(", ", metrics.Select(m =>
        {
            var c = ContainerColumns[m];
            return window.IsRaw
                ? $"('{m}', c.\"{c}\"::float8, c.\"{c}\"::float8, c.\"{c}\"::float8)"
                : $"('{m}', c.\"{c}Avg\"::float8, c.\"{c}Min\"::float8, c.\"{c}Max\"::float8)";
        }));
        var time = $"c.{window.TimeColumn}";
        var parameters = window.Parameters();
        var filter = "";
        if (names is not null)
        {
            parameters.Add(new NpgsqlParameter("names", names.Select(n => n.ToLike()).ToArray()));
            filter = """AND c."ContainerName" LIKE ANY(@names)""";
        }

        var sql = $"""
            SELECT c."ContainerName" AS "Series", m."Metric", time_bucket(@width, {time}) AS "Bucket",
                avg(m."Avg") AS "Value", min(m."Min") AS "Min", max(m."Max") AS "Max"
            FROM "{window.Table}" c
            CROSS JOIN LATERAL (VALUES {values}) AS m("Metric", "Avg", "Min", "Max")
            WHERE {time} >= @from AND {time} < @to AND m."Avg" IS NOT NULL {filter}
            GROUP BY 1, 2, 3
            ORDER BY 1, 2, 3
            """;
        return db.Database.SqlQueryRaw<HistoryRow>(sql, [.. parameters]).ToListAsync();
    }
}
