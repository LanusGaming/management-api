using System.Text.Json;
using Management.Api.Notifier;
using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Storage;

namespace Management.Api.DTOs;

// Plugin events, states and notifications as the API returns them. Enums are lowercase text like in
// the plugin files; data is JSON in the stored format (durations and times marked, see ValueJson).
public sealed class EventDto
{
    public long Id { get; init; }
    public required string Plugin { get; init; }
    public required string Event { get; init; }
    public string? Key { get; init; }
    public DateTimeOffset Time { get; init; }
    public DateTimeOffset DecidedAt { get; init; }
    public string? Severity { get; init; }
    public required string Message { get; init; }
    public JsonElement Data { get; init; }
    public long? StateId { get; init; }
    public required string TriggeredBy { get; init; }

    public static EventDto From(Occurrence o) => new()
    {
        Id = o.Id, Plugin = o.Plugin, Event = o.Event, Key = o.Key, Time = o.Time, DecidedAt = o.DecidedAt,
        Severity = Lower(o.Severity), Message = o.Message, Data = Json(o.Data), StateId = o.StateId, TriggeredBy = o.TriggeredBy,
    };

    internal static string? Lower<T>(T? value) where T : struct, Enum => value?.ToString().ToLowerInvariant();

    internal static JsonElement Json(IReadOnlyDictionary<string, Value> data)
    {
        using var document = JsonDocument.Parse(ValueJson.SerializeFields(data));
        return document.RootElement.Clone();
    }
}

public sealed class StateDto
{
    public long Id { get; init; }
    public required string Plugin { get; init; }
    public required string Event { get; init; }
    public string? Key { get; init; }
    public string? Severity { get; init; }
    public DateTimeOffset OpenedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public double? DurationSeconds { get; init; }
    public bool Open { get; init; }
    public int Repeats { get; init; }
    public required string Message { get; init; }
    public string? EndMessage { get; init; }
    public string? EndReason { get; init; }
    public JsonElement Data { get; init; }

    public static StateDto From(State s) => new()
    {
        Id = s.Id, Plugin = s.Plugin, Event = s.Event, Key = s.Key, Severity = EventDto.Lower(s.Severity),
        OpenedAt = s.OpenedAt, EndedAt = s.EndedAt, DurationSeconds = s.Duration?.TotalSeconds, Open = s.IsOpen,
        Repeats = s.Repeats, Message = s.Message, EndMessage = s.EndMessage, EndReason = s.EndReason, Data = EventDto.Json(s.Data),
    };
}

public sealed class NotificationDto
{
    public long Id { get; init; }
    public required string Plugin { get; init; }
    public required string Event { get; init; }
    public string? Key { get; init; }
    public string? Severity { get; init; }
    public long? EventId { get; init; }
    public long? StateId { get; init; }
    public required string Kind { get; init; }
    public required string Channel { get; init; }
    public required string Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset DueAt { get; init; }
    public DateTimeOffset? SentAt { get; init; }
    public int Attempts { get; init; }
    public string? Reason { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public string? Priority { get; init; }

    public static NotificationDto From(OutgoingNotification n) => new()
    {
        Id = n.Id, Plugin = n.Plugin, Event = n.Event, Key = n.Key, Severity = EventDto.Lower(n.Severity),
        EventId = n.EventId, StateId = n.StateId, Kind = EventDto.Lower<NotificationKind>(n.Kind)!,
        Channel = EventDto.Lower<NotificationChannel>(n.Channel)!, Status = EventDto.Lower<NotificationStatus>(n.Status)!,
        CreatedAt = n.CreatedAt, DueAt = n.DueAt, SentAt = n.SentAt, Attempts = n.Attempts, Reason = n.Reason,
        Title = n.Title, Body = n.Body, Priority = EventDto.Lower(n.Priority),
    };
}

// One item of /api/events/stream: an event occurred, or a state ended
public sealed class EventStreamItem
{
    public required string Type { get; init; } // "occurred" or "ended"
    public EventDto? Event { get; init; }
    public StateDto? State { get; init; }
}

public sealed class PluginsDto
{
    public required string Folder { get; init; }
    public bool DockerConnected { get; init; }
    public required IReadOnlyList<PluginError> FolderErrors { get; init; }
    public required IReadOnlyList<PluginStatus> Plugins { get; init; }
}
