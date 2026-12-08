using Management.Api.Data;
using Management.Api.DTOs;
using Management.Api.Notifier;
using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Sources;
using System.Text.Json;
using Management.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Controllers;

// A time window from `range` (back from `to`) or `from`/`to`; no parameters = no time limit
internal readonly record struct TimeFilter(DateTimeOffset? From, DateTimeOffset? To)
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 1000;

    public static TimeFilter? Parse(string? range, DateTimeOffset? from, DateTimeOffset? to, out string? error)
    {
        error = null;
        if (range is null)
            return new TimeFilter(from, to);
        if (from is not null)
        {
            error = "Use either range or from, not both";
            return null;
        }
        if (HistoryWindow.ParseRange(range) is not { } length)
        {
            error = $"Invalid range '{range}', expected a number and a unit (s, m, h, d, w), e.g. 90m or 7d";
            return null;
        }
        var end = to ?? DateTimeOffset.UtcNow;
        return new TimeFilter(end - length, end);
    }

    public static int Limit(int? limit) => Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
}

// GET /api/events: newest first, paged with `before` (an id); GET /api/events/stream: live
[ApiController]
[Route("api/events")]
[Authorize]
public class EventsController(AppDbContext db, Broadcaster<EventStreamItem> broadcaster) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? plugin, [FromQuery] string? name, [FromQuery] string? key, [FromQuery] string? severity,
        [FromQuery] string? range, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        [FromQuery] long? before, [FromQuery] int? limit)
    {
        if (TimeFilter.Parse(range, from, to, out var error) is not { } window)
            return BadRequest(new { message = error });

        var query = db.Events.AsNoTracking();
        if (plugin is not null) query = query.Where(e => e.Plugin == plugin);
        if (name is not null) query = query.Where(e => e.Event == name);
        if (key is not null) query = query.Where(e => e.Key == key);
        if (severity is not null)
        {
            if (!Enum.TryParse<Severity>(severity, ignoreCase: true, out var level))
                return BadRequest(new { message = "severity must be debug, info, warning or critical" });
            query = query.Where(e => e.Severity == level);
        }
        if (window.From is { } start) query = query.Where(e => e.Time >= start);
        if (window.To is { } end) query = query.Where(e => e.Time <= end);
        if (before is { } id) query = query.Where(e => e.Id < id);

        var events = await query.OrderByDescending(e => e.Id).Take(TimeFilter.Limit(limit)).ToListAsync();
        return Ok(events.Select(EventDto.From));
    }

    [HttpGet("stream")]
    public Task Stream(CancellationToken cancellationToken) =>
        ServerSentEvents.StreamAsync(Response, broadcaster, cancellationToken);
}

// GET /api/states: open and past states; POST /api/states/{id}/end: end one by hand
[ApiController]
[Route("api/states")]
[Authorize]
public class StatesController(AppDbContext db, PluginHost host) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] bool? open, [FromQuery] string? plugin, [FromQuery] string? name, [FromQuery] string? key,
        [FromQuery] string? range, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        [FromQuery] long? before, [FromQuery] int? limit)
    {
        if (TimeFilter.Parse(range, from, to, out var error) is not { } window)
            return BadRequest(new { message = error });

        var query = db.States.AsNoTracking();
        if (open is true) query = query.Where(s => s.EndedAt == null);
        if (open is false) query = query.Where(s => s.EndedAt != null);
        if (plugin is not null) query = query.Where(s => s.Plugin == plugin);
        if (name is not null) query = query.Where(s => s.Event == name);
        if (key is not null) query = query.Where(s => s.Key == key);
        // States overlapping the window
        if (window.To is { } end) query = query.Where(s => s.OpenedAt <= end);
        if (window.From is { } start) query = query.Where(s => s.EndedAt == null || s.EndedAt >= start);
        if (before is { } id) query = query.Where(s => s.Id < id);

        var states = await query.OrderByDescending(s => s.Id).Take(TimeFilter.Limit(limit)).ToListAsync();
        return Ok(states.Select(StateDto.From));
    }

    [HttpPost("{id:long}/end")]
    public async Task<IActionResult> End(long id) =>
        await host.EndStateAsync(id) is { } state
            ? Ok(StateDto.From(state))
            : NotFound(new { message = $"There is no open state {id}" });
}

// GET /api/plugins: what is loaded and what's wrong; POST /api/plugins/reload;
// POST /api/plugins/<plugin>/test/<source>/<output>: dry run of one input
[ApiController]
[Route("api/plugins")]
[Authorize]
public class PluginsController(PluginHost host, IEventStore store, TimeProvider time) : ControllerBase
{
    // Send exactly what the source would receive: for webhook sources the request itself (body, headers,
    // URL parameters), for other types the raw input as JSON. Nothing is stored or sent.
    [HttpPost("{plugin}/test/{source}/{output}")]
    [RequestSizeLimit(WebhookRequest.MaxBodyBytes)]
    public async Task<IActionResult> Test([FromRoute] string plugin, [FromRoute] string source, [FromRoute] string output,
        CancellationToken cancellationToken)
    {
        if (host.Definition(plugin) is not { } definition)
            return NotFound(new { message = $"Plugin {plugin} isn't loaded" });
        if (definition.Sources.GetValueOrDefault(source) is not { } sourceDefinition || !sourceDefinition.Outputs.ContainsKey(output))
            return NotFound(new { message = $"Plugin {plugin} has no output {source}.{output}" });

        Value raw;
        if (sourceDefinition.Type == "webhook")
            raw = await WebhookRequest.ReadAsync(Request, cancellationToken);
        else if (SourceTypes.All[sourceDefinition.Type].RawVariable is null)
            raw = Value.Null;
        else
        {
            try
            {
                using var document = await JsonDocument.ParseAsync(Request.Body, cancellationToken: cancellationToken);
                raw = Value.FromJson(document.RootElement);
            }
            catch (JsonException e)
            {
                return BadRequest(new { message = $"The body must be the raw input as JSON: {e.Message}" });
            }
        }

        return Ok(await PluginTester.RunAsync(definition, store, time, host.Zone, source, output, raw));
    }

    [HttpGet]
    public IActionResult Status() => Ok(Snapshot());

    [HttpPost("reload")]
    public async Task<IActionResult> Reload()
    {
        await host.ReloadAsync();
        await host.WhenIdleAsync();
        return Ok(Snapshot());
    }

    private PluginsDto Snapshot() => new()
    {
        Folder = host.Root,
        DockerConnected = host.DockerConnected,
        FolderErrors = host.FolderErrors,
        Plugins = host.Status(),
    };
}

// GET /api/notifications: what was sent, skipped or failed; POST /api/notifications/test?channel=ntfy|email
[ApiController]
[Route("api/notifications")]
[Authorize]
public class NotificationsController(AppDbContext db, NotificationService notifications) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? status, [FromQuery] string? channel, [FromQuery] string? plugin, [FromQuery] string? name,
        [FromQuery] string? range, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        [FromQuery] long? before, [FromQuery] int? limit)
    {
        if (TimeFilter.Parse(range, from, to, out var error) is not { } window)
            return BadRequest(new { message = error });

        var query = db.Notifications.AsNoTracking();
        if (status is not null)
        {
            if (!Enum.TryParse<NotificationStatus>(status, ignoreCase: true, out var parsed))
                return BadRequest(new { message = "status must be pending, sent, failed, suppressed or cancelled" });
            query = query.Where(n => n.Status == parsed);
        }
        if (channel is not null)
        {
            if (!Enum.TryParse<NotificationChannel>(channel, ignoreCase: true, out var parsed))
                return BadRequest(new { message = "channel must be ntfy or email" });
            query = query.Where(n => n.Channel == parsed);
        }
        if (plugin is not null) query = query.Where(n => n.Plugin == plugin);
        if (name is not null) query = query.Where(n => n.Event == name);
        if (window.From is { } start) query = query.Where(n => n.CreatedAt >= start);
        if (window.To is { } end) query = query.Where(n => n.CreatedAt <= end);
        if (before is { } id) query = query.Where(n => n.Id < id);

        var list = await query.OrderByDescending(n => n.Id).Take(TimeFilter.Limit(limit)).ToListAsync();
        return Ok(list.Select(NotificationDto.From));
    }

    [HttpPost("test")]
    public async Task<IActionResult> Test([FromQuery] string channel = "ntfy")
    {
        if (!Enum.TryParse<NotificationChannel>(channel, ignoreCase: true, out var parsed))
            return BadRequest(new { message = "channel must be ntfy or email" });
        return Ok(NotificationDto.From(await notifications.TestAsync(parsed)));
    }
}
