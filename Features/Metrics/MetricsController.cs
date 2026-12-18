using Management.Api.Data;
using Management.Api.DTOs;
using Management.Api.Features.Containers;
using Management.Api.Features.Shared;
using Management.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Management.Api.Features.Metrics;

// All numbers about the host and the containers (docs/api.md, section 5)
[ApiController]
[Route("api/metrics")]
[Authorize]
public class MetricsController(
    AppDbContext db,
    Broadcaster<HostSummary> host,
    Broadcaster<List<ContainerSummary>> containers,
    DockerClient docker,
    TimeProvider time) : ControllerBase
{
    private static readonly TimeSpan DefaultRange = TimeSpan.FromHours(1);

    public sealed record MetricUnit(string Metric, string Unit);

    // Every series that exists now, with its unit: the host's metrics and those of every container
    // Docker knows
    [HttpGet("units")]
    public async Task<ListResponse<MetricUnit>> Units([FromQuery] string[] metric, CancellationToken cancellationToken)
    {
        var selection = MetricSelection.From(metric);
        var names = new List<(string Full, string Metric)>();
        foreach (var name in host.Latest?.Metrics.Keys.Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>())
            names.Add((MetricNames.Host(name), name));
        foreach (var container in (await ContainersController.NamesAsync(docker, cancellationToken)).Order(StringComparer.Ordinal))
            foreach (var name in MetricNames.ContainerColumns.Keys)
                names.Add((MetricNames.Container(container, name), name));

        return new ListResponse<MetricUnit>(
            [.. names.Where(n => selection.Matches(n.Full)).Select(n => new MetricUnit(n.Full, MetricNames.Unit(n.Metric)))], null);
    }

    // History: ?metric=host.cpu.percent&metric=container.jellyfin.*&range=24h&step=5m
    [HttpGet]
    public async Task<IActionResult> History(
        [FromQuery] string[] metric,
        [FromQuery] string? range, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? step)
    {
        var errors = new Dictionary<string, string[]>();
        var selection = MetricSelection.From(metric);
        var now = time.GetUtcNow();
        var period = TimeWindow.Parse(range, from, to, DefaultRange, now, out var windowError);
        if (windowError is not null)
            errors["range"] = [windowError];
        TimeSpan? width = null;
        if (step is not null)
        {
            width = Durations.Parse(step);
            if (width is null)
                errors["step"] = [$"Invalid step '{step}', expected a number and a unit, e.g. 1m or 1h"];
        }
        HistoryWindow? window = null;
        if (period is { } p && !errors.ContainsKey("step"))
        {
            window = HistoryWindow.Resolve(p.From, p.To, width, now, out var stepError);
            if (stepError is not null)
                errors["step"] = [stepError];
        }
        if (window is null || errors.Count > 0)
            return Problems.InvalidInput(errors.Values.First()[0], errors).ToResult();

        return Ok(await MetricHistory.QueryAsync(db, selection, window));
    }

    // Live: every second the current values of the selection; the first message right away
    [HttpGet("stream")]
    public async Task Stream([FromQuery] string[] metric, CancellationToken cancellationToken)
    {
        var selection = MetricSelection.From(metric);
        await Sse.StartAsync(Response, cancellationToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        try
        {
            do
            {
                await Sse.WriteAsync(Response, "metrics", LiveMetrics.Select(host.Latest, containers.Latest, selection), cancellationToken);
            } while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // the browser closed the stream
        }
    }
}

// The current values, from the collectors' latest samples, by full name
public static class LiveMetrics
{
    public static Dictionary<string, Point[]> Select(HostSummary? host, List<ContainerSummary>? containers, MetricSelection selection)
    {
        var metrics = new Dictionary<string, Point[]>();

        void Add(string name, double? value, DateTime recordedAt)
        {
            if (value is { } v && selection.Matches(name))
                metrics[name] = [new Point(Point.Milliseconds(recordedAt), v, v, v)];
        }

        foreach (var (metric, value) in host?.Metrics ?? [])
            Add(MetricNames.Host(metric), value, host!.RecordedAt);

        foreach (var c in containers?.Where(c => c.Status == "running") ?? [])
        {
            Add(MetricNames.Container(c.ContainerName, "cpu.percent"), c.CpuPercent, c.RecordedAt);
            Add(MetricNames.Container(c.ContainerName, "memory.used"), c.MemoryBytes, c.RecordedAt);
            Add(MetricNames.Container(c.ContainerName, "net.rx"), c.NetworkRxBytesPerSecond, c.RecordedAt);
            Add(MetricNames.Container(c.ContainerName, "net.tx"), c.NetworkTxBytesPerSecond, c.RecordedAt);
            Add(MetricNames.Container(c.ContainerName, "file.read"), c.FileReadBytesPerSecond, c.RecordedAt);
            Add(MetricNames.Container(c.ContainerName, "file.write"), c.FileWriteBytesPerSecond, c.RecordedAt);
        }

        return metrics;
    }
}
