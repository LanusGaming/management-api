using Management.Api.Data;
using Management.Api.Features.Shared;
using Management.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Management.Api.Features.Metrics;

// GET /api/metrics: history of the host and the containers from the raw tables and their rollups
public static class MetricHistory
{
    public sealed record Series(string Metric, string Unit, List<object[]> Points);
    public sealed record Response(DateTimeOffset From, DateTimeOffset To, string Step, List<Series> Series);

    public static async Task<Response> QueryAsync(AppDbContext db, MetricSelection selection,
        DateTimeOffset from, DateTimeOffset to, TimeSpan? step, DateTimeOffset now)
    {
        var hostWindow = HistoryWindow.Resolve("HostMetrics", from, to, step, now);
        var containerWindow = HistoryWindow.Resolve("ContainerMetrics", from, to, step, now);
        var patterns = selection.Patterns.Select(p => p.ToLike()).ToArray();

        var series = new List<Series>();
        if (selection.CanMatchHost)
            AddAll(series, await HostRowsAsync(db, hostWindow, patterns), row => MetricNames.Host(row.Metric), row => row.Metric);

        var containerMetrics = selection.ContainerMetrics;
        if (containerMetrics.Count > 0)
            AddAll(series, await ContainerRowsAsync(db, containerWindow, containerMetrics, patterns),
                row => MetricNames.Container(row.Series, row.Metric), row => row.Metric);

        return new Response(from, to, Durations.Format(hostWindow.Width), series);
    }

    // Rows come sorted by series and time, so each series' rows follow each other
    private static void AddAll(List<Series> series, List<HistoryRow> rows, Func<HistoryRow, string> name, Func<HistoryRow, string> metric)
    {
        foreach (var row in rows)
        {
            var full = name(row);
            if (series.Count == 0 || series[^1].Metric != full)
                series.Add(new Series(full, MetricNames.Unit(metric(row)), []));
            series[^1].Points.Add([DateTime.SpecifyKind(row.Bucket, DateTimeKind.Utc), row.Value, row.Min, row.Max]);
        }
    }

    // One row per metric and bucket; raw samples are aggregated directly, rollups combine their avg/min/max
    private static Task<List<HistoryRow>> HostRowsAsync(AppDbContext db, HistoryWindow window, string[] patterns)
    {
        var aggregates = window.IsRaw
            ? """avg("Value") AS "Value", min("Value") AS "Min", max("Value") AS "Max" """
            : """avg("ValueAvg") AS "Value", min("ValueMin") AS "Min", max("ValueMax") AS "Max" """;
        var parameters = window.Parameters();
        var filter = "";
        if (patterns.Length > 0)
        {
            parameters.Add(new NpgsqlParameter("patterns", patterns));
            filter = """AND ('host.' || "Metric") LIKE ANY(@patterns)"""; // the full name, as in the patterns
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
    private static Task<List<HistoryRow>> ContainerRowsAsync(AppDbContext db, HistoryWindow window, List<string> metrics,
        string[] patterns)
    {
        var values = string.Join(", ", metrics.Select(m =>
        {
            var c = MetricNames.ContainerColumns[m];
            return window.IsRaw
                ? $"('{m}', c.\"{c}\"::float8, c.\"{c}\"::float8, c.\"{c}\"::float8)"
                : $"('{m}', c.\"{c}Avg\"::float8, c.\"{c}Min\"::float8, c.\"{c}Max\"::float8)";
        }));
        var time = $"c.{window.TimeColumn}";
        var parameters = window.Parameters();
        var filter = "";
        if (patterns.Length > 0)
        {
            parameters.Add(new NpgsqlParameter("patterns", patterns));
            filter = """AND ('container.' || c."ContainerName" || '.' || m."Metric") LIKE ANY(@patterns)""";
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
