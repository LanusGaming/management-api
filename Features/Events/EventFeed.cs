using System.Text.Json;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Sources;
using Management.Api.Services;

namespace Management.Api.Features.Events;

// Everything /api/events/stream sends goes through one broadcaster of EventItems, from two places:

// 1. The plugins: their events, and problems ending
public sealed class PluginEventFeed(Broadcaster<EventItem> events) : IEventSubscriber
{
    public void Occurred(EventDefinition definition, Occurrence occurrence, State? state, bool opened) =>
        events.Broadcast(EventItem.FromOccurrence(occurrence, state));

    public void Ended(EventDefinition? definition, State state, bool notify) =>
        events.Broadcast(EventItem.FromEnded(state));
}

// 2. Docker itself (source docker.docker): a container was created, started, stopped, removed, paused,
// renamed, updated or its health changed. Its own connection to Docker's event stream, separate from
// the plugins' one; reconnects by itself.
public sealed class ContainerChangeFeed(DockerClient docker, TimeProvider time, ILoggerFactory loggers, Broadcaster<EventItem> events)
    : BackgroundService
{
    // Not exec_* (every healthcheck run), kill, stop, attach, …: they don't change what /api/containers shows
    private static readonly HashSet<string> Changes =
        ["create", "start", "die", "destroy", "pause", "unpause", "rename", "update", "health_status"];

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        new DockerEventStream(docker, time, loggers.CreateLogger<DockerEventStream>())
            .RunAsync(message =>
            {
                if (ToEvent(message) is { } item)
                    events.Broadcast(item);
                return Task.CompletedTask;
            }, _ => { }, stoppingToken);

    public static EventItem? ToEvent(DockerMessage message)
    {
        // e.g. "start", or "health_status: unhealthy"; "state" is the stream's own summary after reconnecting
        if (Text(message.Raw.Field("Action")) is not { } full)
            return null;
        var action = full.Split(':')[0].Trim();
        if (!Changes.Contains(action))
            return null;

        var attributes = message.Raw.Field("Actor").Field("Attributes");
        var data = new Dictionary<string, object?> { ["image"] = Text(attributes.Field("image")) };
        var detail = "";
        switch (action)
        {
            case "health_status":
                data["health"] = full[(full.IndexOf(':') + 1)..].Trim();
                detail = $" ({data["health"]})";
                break;
            case "die":
                data["exitCode"] = int.TryParse(Text(attributes.Field("exitCode")), out var code) ? code : null;
                detail = $" (exit code {data["exitCode"]})";
                break;
            case "rename":
                data["oldName"] = Text(attributes.Field("oldName"))?.TrimStart('/');
                break;
        }

        return new EventItem(null, EventItem.DockerSource, action, message.Container, message.Time, null,
            $"{message.Container}: {action}{detail}", JsonSerializer.SerializeToElement(data), null);
    }

    private static string? Text(Value value) => value.Kind == ValueKind.String ? value.AsString : null;
}
