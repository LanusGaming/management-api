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

    public sealed record AvailableMetric(string Metric, string Unit);

    // Every series that exists now, with its unit: the host's metrics and those of every container
    // Docker knows
    [HttpGet("available")]
    public async Task<ListResponse<AvailableMetric>> Available([FromQuery] string[] metric, CancellationToken cancellationToken)
    {
        var selection = MetricSelection.From(metric);
        var names = new List<(string Full, string Metric)>();
        foreach (var name in host.Latest?.Metrics.Keys.Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>())
            names.Add((MetricNames.Host(name), name));
        foreach (var container in (await ContainersController.NamesAsync(docker, cancellationToken)).Order(StringComparer.Ordinal))
            foreach (var name in MetricNames.ContainerColumns.Keys)
                names.Add((MetricNames.Container(container, name), name));

        return new ListResponse<AvailableMetric>(
            [.. names.Where(n => selection.Matches(n.Full)).Select(n => new AvailableMetric(n.Full, MetricNames.Unit(n.Metric)))], null);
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
        var window = TimeWindow.Parse(range, from, to, DefaultRange, now, out var windowError);
        if (windowError is not null)
            errors["range"] = [windowError];
        TimeSpan? width = null;
        if (step is not null)
        {
            width = Durations.Parse(step);
            if (width is null)
                errors["step"] = [$"Invalid step '{step}', expected a number and a unit, e.g. 1m or 1h"];
        }
        if (errors.Count > 0)
            return Problems.InvalidInput("Some parameters are invalid", errors).ToResult();

        return Ok(await MetricHistory.QueryAsync(db, selection, window!.Value.From, window.Value.To, width, now));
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
    public sealed record Message(DateTimeOffset? Time, Dictionary<string, double> Values);

    public static Message Select(HostSummary? host, List<ContainerSummary>? containers, MetricSelection selection)
    {
        var values = new Dictionary<string, double>();

        void Add(string name, double? value)
        {
            if (value is { } number && selection.Matches(name))
                values[name] = number;
        }

        foreach (var (metric, value) in host?.Metrics ?? [])
            Add(MetricNames.Host(metric), value);

        foreach (var c in containers?.Where(c => c.Status == "running") ?? [])
        {
            Add(MetricNames.Container(c.ContainerName, "cpu.percent"), c.CpuPercent);
            Add(MetricNames.Container(c.ContainerName, "memory.used"), c.MemoryBytes);
            Add(MetricNames.Container(c.ContainerName, "net.rx"), c.NetworkRxBytesPerSecond);
            Add(MetricNames.Container(c.ContainerName, "net.tx"), c.NetworkTxBytesPerSecond);
            Add(MetricNames.Container(c.ContainerName, "file.read"), c.FileReadBytesPerSecond);
            Add(MetricNames.Container(c.ContainerName, "file.write"), c.FileWriteBytesPerSecond);
        }

        var times = new[] { host?.RecordedAt, containers?.FirstOrDefault()?.RecordedAt }.OfType<DateTime>().ToList();
        DateTimeOffset? newest = times.Count > 0 ? new DateTimeOffset(DateTime.SpecifyKind(times.Max(), DateTimeKind.Utc)) : null;
        return new Message(newest, values);
    }
}
