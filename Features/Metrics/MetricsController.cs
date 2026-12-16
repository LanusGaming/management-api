using Management.Api.Data;
using Management.Api.DTOs;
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
    TimeProvider time) : ControllerBase
{
    private static readonly TimeSpan DefaultRange = TimeSpan.FromHours(1);

    // History: ?target=host&metric=cpu.percent&range=24h&step=5m
    [HttpGet]
    public async Task<IActionResult> History(
        [FromQuery] string[] target, [FromQuery] string[] metric, [FromQuery(Name = "match")] List<MetricGroupQuery>? match,
        [FromQuery] string? range, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? step)
    {
        var errors = new Dictionary<string, string[]>();
        var groups = MetricGroup.From(target, metric, match, errors);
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

        return Ok(await MetricHistory.QueryAsync(db, groups, window!.Value.From, window.Value.To, width, now));
    }

    // Live: every second the current values of the selection; the first message right away
    [HttpGet("stream")]
    public async Task Stream(
        [FromQuery] string[] target, [FromQuery] string[] metric, [FromQuery(Name = "match")] List<MetricGroupQuery>? match,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var groups = MetricGroup.From(target, metric, match, errors);
        if (errors.Count > 0)
        {
            await Problems.InvalidInput("Some parameters are invalid", errors).ToResult().ExecuteResultAsync(ControllerContext);
            return;
        }

        await Sse.StartAsync(Response, cancellationToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        try
        {
            do
            {
                await Sse.WriteAsync(Response, "metrics", LiveMetrics.Select(host.Latest, containers.Latest, groups), cancellationToken);
            } while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // the browser closed the stream
        }
    }
}

// The current values, from the collectors' latest samples
public static class LiveMetrics
{
    public sealed record Message(DateTimeOffset? Time, Dictionary<string, Dictionary<string, double>> Targets);

    public static Message Select(HostSummary? host, List<ContainerSummary>? containers, List<MetricGroup> groups)
    {
        var targets = new Dictionary<string, Dictionary<string, double>>();

        void Add(string target, string metric, double? value)
        {
            if (value is not { } number || !groups.Any(g => g.Matches(target, metric)))
                return;
            if (!targets.TryGetValue(target, out var metrics))
                targets[target] = metrics = [];
            metrics[metric] = number;
        }

        foreach (var (metric, value) in host?.Metrics ?? [])
            Add(MetricGroup.HostTarget, metric, value);

        foreach (var c in containers?.Where(c => c.Status == "running") ?? [])
        {
            var target = MetricGroup.ContainerTarget(c.ContainerName);
            Add(target, "cpu.percent", c.CpuPercent);
            Add(target, "memory.used", c.MemoryBytes);
            Add(target, "net.rx", c.NetworkRxBytesPerSecond);
            Add(target, "net.tx", c.NetworkTxBytesPerSecond);
            Add(target, "file.read", c.FileReadBytesPerSecond);
            Add(target, "file.write", c.FileWriteBytesPerSecond);
        }

        var times = new[] { host?.RecordedAt, containers?.FirstOrDefault()?.RecordedAt }.OfType<DateTime>().ToList();
        DateTimeOffset? newest = times.Count > 0 ? new DateTimeOffset(DateTime.SpecifyKind(times.Max(), DateTimeKind.Utc)) : null;
        return new Message(newest, targets);
    }
}
