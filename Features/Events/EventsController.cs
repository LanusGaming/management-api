using Management.Api.Data;
using Management.Api.DTOs;
using Management.Api.Features.Shared;
using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Runtime;
using Management.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Features.Events;

// Events and problems (docs/api.md, section 6)
[ApiController]
[Route("api/events")]
[Authorize]
public class EventsController(AppDbContext db, Broadcaster<EventItem> events, TimeProvider time) : ControllerBase
{
    private static readonly TimeSpan DefaultRange = TimeSpan.FromHours(24);

    // Stored events (plugin events; docker.docker events are only live), newest first, paged
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string[] source, [FromQuery] string[] @event, [FromQuery] bool? state, [FromQuery] string[] key,
        [FromQuery] string[] severity, [FromQuery(Name = "match")] List<EventGroupQuery>? match,
        [FromQuery] string? range, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to,
        [FromQuery] string? after, [FromQuery] int? limit)
    {
        var errors = new Dictionary<string, string[]>();
        var groups = EventGroup.From(source, @event, state, key, severity, match, errors);
        var window = TimeWindow.Parse(range, from, to, DefaultRange, time.GetUtcNow(), out var windowError);
        if (windowError is not null)
            errors["range"] = [windowError];
        if (!Lists.TryReadCursor(after, out var afterId))
            errors["after"] = ["Not a cursor from a previous answer's next"];
        if (errors.Count > 0)
            return Problems.InvalidInput("Some parameters are invalid", errors).ToResult();

        var size = Lists.Limit(limit);
        var (start, end) = window!.Value;

        // One query per group, merged: newest first, each event once
        var found = new List<Occurrence>();
        foreach (var group in groups)
        {
            if (group.Plugins is { Length: 0 })
                continue; // only docker.docker: never stored
            var query = db.Events.AsNoTracking().Where(e => e.Time >= start && e.Time <= end);
            if (afterId is { } id)
                query = query.Where(e => e.Id < id);
            if (group.Plugins is { } plugins)
            {
                var likes = plugins.Select(p => p.ToLike()).ToArray();
                query = query.Where(e => likes.Any(p => EF.Functions.Like(e.Plugin, p)));
            }
            if (group.Events.Length > 0)
            {
                var likes = group.Events.Select(p => p.ToLike()).ToArray();
                query = query.Where(e => likes.Any(p => EF.Functions.Like(e.Event, p)));
            }
            if (group.Keys.Length > 0)
            {
                var likes = group.Keys.Select(p => p.ToLike()).ToArray();
                query = query.Where(e => e.Key != null && likes.Any(p => EF.Functions.Like(e.Key, p)));
            }
            if (group.Severities.Length > 0)
            {
                var levels = group.Severities.Cast<Plugins.Loading.Severity?>().ToList();
                query = query.Where(e => levels.Contains(e.Severity));
            }
            if (group.State is { } withState)
                query = withState ? query.Where(e => e.StateId != null) : query.Where(e => e.StateId == null);

            found.AddRange(await query.OrderByDescending(e => e.Id).Take(size + 1).ToListAsync());
        }

        var page = found.DistinctBy(e => e.Id).OrderByDescending(e => e.Id).Take(size + 1).ToList();
        var more = page.Count > size;
        page = page.Take(size).ToList();

        var stateIds = page.Where(e => e.StateId is not null).Select(e => e.StateId!.Value).Distinct().ToList();
        var states = await db.States.AsNoTracking().Where(s => stateIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id);
        var items = page.Select(e => EventItem.FromOccurrence(e, e.StateId is { } sid ? states.GetValueOrDefault(sid) : null)).ToList();

        return Ok(new ListResponse<EventItem>(items, more ? Lists.Cursor(page[^1].Id) : null));
    }

    // Everything as it happens; a ping every 15 s while nothing does
    [HttpGet("stream")]
    public async Task Stream(
        [FromQuery] string[] source, [FromQuery] string[] @event, [FromQuery] bool? state, [FromQuery] string[] key,
        [FromQuery] string[] severity, [FromQuery(Name = "match")] List<EventGroupQuery>? match,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var groups = EventGroup.From(source, @event, state, key, severity, match, errors);
        if (errors.Count > 0)
        {
            await Problems.InvalidInput("Some parameters are invalid", errors).ToResult().ExecuteResultAsync(ControllerContext);
            return;
        }

        var channel = events.Subscribe();
        try
        {
            await Sse.StartAsync(Response, cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(Sse.PingInterval);
                try
                {
                    if (!await channel.Reader.WaitToReadAsync(wait.Token))
                        break;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await Sse.PingAsync(Response, cancellationToken);
                    continue;
                }

                while (channel.Reader.TryRead(out var item))
                    if (groups.Any(g => g.Matches(item)))
                        await Sse.WriteAsync(Response, "event", item, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // the browser closed the stream
        }
        finally
        {
            events.Unsubscribe(channel);
        }
    }
}

[ApiController]
[Route("api/states")]
[Authorize]
public class StatesController(AppDbContext db, PluginHost host) : ControllerBase
{
    // Current problems, newest first. Closed ones (problem history) are WIP.
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] bool? open, [FromQuery] string[] source, [FromQuery] string[] @event, [FromQuery] string[] key,
        [FromQuery] string[] severity, [FromQuery(Name = "match")] List<EventGroupQuery>? match,
        [FromQuery] string? after, [FromQuery] int? limit)
    {
        var errors = new Dictionary<string, string[]>();
        if (open is not true)
            errors["open"] = ["Only open=true is supported for now"];
        var groups = EventGroup.From(source, @event, null, key, severity, match, errors);
        if (!Lists.TryReadCursor(after, out var afterId))
            errors["after"] = ["Not a cursor from a previous answer's next"];
        if (errors.Count > 0)
            return Problems.InvalidInput("Some parameters are invalid", errors).ToResult();

        var size = Lists.Limit(limit);
        var found = new List<State>();
        foreach (var group in groups)
        {
            if (group.Plugins is { Length: 0 })
                continue;
            var query = db.States.AsNoTracking().Where(s => s.EndedAt == null);
            if (afterId is { } id)
                query = query.Where(s => s.Id < id);
            if (group.Plugins is { } plugins)
            {
                var likes = plugins.Select(p => p.ToLike()).ToArray();
                query = query.Where(s => likes.Any(p => EF.Functions.Like(s.Plugin, p)));
            }
            if (group.Events.Length > 0)
            {
                var likes = group.Events.Select(p => p.ToLike()).ToArray();
                query = query.Where(s => likes.Any(p => EF.Functions.Like(s.Event, p)));
            }
            if (group.Keys.Length > 0)
            {
                var likes = group.Keys.Select(p => p.ToLike()).ToArray();
                query = query.Where(s => s.Key != null && likes.Any(p => EF.Functions.Like(s.Key, p)));
            }
            if (group.Severities.Length > 0)
            {
                var levels = group.Severities.Cast<Plugins.Loading.Severity?>().ToList();
                query = query.Where(s => levels.Contains(s.Severity));
            }
            found.AddRange(await query.OrderByDescending(s => s.Id).Take(size + 1).ToListAsync());
        }

        var page = found.DistinctBy(s => s.Id).OrderByDescending(s => s.Id).Take(size + 1).ToList();
        var more = page.Count > size;
        page = page.Take(size).ToList();
        return Ok(new ListResponse<StateDto>(page.Select(StateDto.From).ToList(), more ? Lists.Cursor(page[^1].Id) : null));
    }

    // Ends an open problem by hand (recorded as "manual", no push)
    [HttpPost("{id:long}/end")]
    public async Task<IActionResult> End(long id) =>
        await host.EndStateAsync(id) is { } state
            ? Ok(StateDto.From(state))
            : Problems.Create(404, $"There is no open problem {id}", new Dictionary<string, object?> { ["state"] = id }).ToResult();
}
