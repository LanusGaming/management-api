using System.Text.Json;
using System.Text.Json.Serialization;
using Management.Api.DTOs;
using Management.Api.Features.Shared;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;

namespace Management.Api.Features.Events;

// One event as the API shows it (docs/api.md, section 6): a plugin event, a problem ending, or Docker
// reporting a container change. `source` is <type>.<name>: plugin.<plugin> or docker.docker.
public sealed record EventItem(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Id,
    string Source,
    string Event,
    string? Key,
    DateTimeOffset Time,
    string? Severity,
    string Message,
    JsonElement Data,
    StateDto? State)
{
    public const string PluginPrefix = "plugin.";
    public const string DockerSource = "docker.docker";

    public static EventItem FromOccurrence(Occurrence o, State? state) => new(
        o.Id, PluginPrefix + o.Plugin, o.Event, o.Key, o.Time, Lower(o.Severity), o.Message,
        EventDto.Json(o.Data), state is null ? null : StateDto.From(state));

    // A problem ended: an event too, with the state's endedAt set
    public static EventItem FromEnded(State s) => new(
        null, PluginPrefix + s.Plugin, s.Event, s.Key, s.EndedAt ?? s.OpenedAt, Lower(s.Severity),
        s.EndMessage ?? $"{s.Event} ended", EventDto.Json(s.Data), StateDto.From(s));

    private static string? Lower(Severity? severity) => severity?.ToString().ToLowerInvariant();
}

// One match[n] group as it arrives in the query string: ?match[0].source=plugin.docker&match[0].key=jellyfin
public sealed class EventGroupQuery
{
    public string[]? Source { get; set; }
    public string[]? Event { get; set; }
    public bool? State { get; set; }
    public string[]? Key { get; set; }
    public string[]? Severity { get; set; }
}

// Which events a request wants: within a group all listed fields must match (several values of one
// field: any of them); an event is wanted if any group wants it
public sealed record EventGroup(Pattern[] Sources, Pattern[] Events, bool? State, Pattern[] Keys, Severity[] Severities)
{
    public bool Matches(EventItem e) =>
        Pattern.AnyMatches(Sources, e.Source)
        && Pattern.AnyMatches(Events, e.Event)
        && (State is not { } withState || withState == (e.State is not null))
        && Pattern.AnyMatches(Keys, e.Key)
        && (Severities.Length == 0 || Severities.Any(s => s.ToString().Equals(e.Severity, StringComparison.OrdinalIgnoreCase)));

    // Patterns for the plugin names of stored events; null = all plugins, empty = none (e.g. only docker.docker)
    public Pattern[]? Plugins
    {
        get
        {
            if (Sources.Length == 0 || Sources.Any(s => s.Text is "*" or "plugin.*"))
                return null;
            return Sources.Where(s => s.Text.StartsWith(EventItem.PluginPrefix))
                .Select(s => Pattern.Parse(s.Text[EventItem.PluginPrefix.Length..]))
                .ToArray();
        }
    }

    public static List<EventGroup> From(string[] source, string[] @event, bool? state, string[] key, string[] severity,
        List<EventGroupQuery>? match, Dictionary<string, string[]> errors)
    {
        var queries = new List<EventGroupQuery>();
        if (source.Length > 0 || @event.Length > 0 || state is not null || key.Length > 0 || severity.Length > 0 || match is not { Count: > 0 })
            queries.Add(new EventGroupQuery { Source = source, Event = @event, State = state, Key = key, Severity = severity });
        queries.AddRange(match ?? []);

        var groups = new List<EventGroup>();
        foreach (var q in queries)
        {
            var severities = new List<Severity>();
            foreach (var text in q.Severity ?? [])
            {
                if (Enum.TryParse<Severity>(text, ignoreCase: true, out var level) && !int.TryParse(text, out _))
                    severities.Add(level);
                else
                    errors["severity"] = [$"'{text}' isn't a severity: use debug, info, warning or critical"];
            }
            groups.Add(new EventGroup(Pattern.ParseAll(q.Source), Pattern.ParseAll(q.Event), q.State,
                Pattern.ParseAll(q.Key), [.. severities]));
        }
        return groups;
    }
}
