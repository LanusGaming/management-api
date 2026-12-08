using Management.Api.Plugins.Loading;

namespace Management.Api.Notifier;

public enum NotificationKind { Trigger, End, Repeat, Fallback, Test }

public enum NotificationChannel { Ntfy, Email }

public enum NotificationStatus { Pending, Sent, Failed, Suppressed, Cancelled }

// One push or email, from being scheduled to sent, skipped or failed (spec 6.4: every one is recorded)
public sealed class OutgoingNotification
{
    public long Id { get; set; }
    public required string Plugin { get; init; }
    public required string Event { get; init; }
    public string? Key { get; init; }
    public Severity? Severity { get; init; }

    // The occurrence or state it is about
    public long? EventId { get; init; }
    public long? StateId { get; init; }

    public required NotificationKind Kind { get; init; }
    public required NotificationChannel Channel { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    // When to send (or retry)
    public required DateTimeOffset DueAt { get; set; }
    public int Attempts { get; set; }
    public NotificationStatus Status { get; set; } = NotificationStatus.Pending;
    public DateTimeOffset? SentAt { get; set; }

    // The error, or why it was suppressed or cancelled
    public string? Reason { get; set; }

    public required string Title { get; init; }
    public required string Body { get; init; }

    // The channel settings at the time it was scheduled
    public NtfyPriority? Priority { get; init; }
    public string? Topic { get; init; }
    public bool Important { get; init; }
    public bool FallbackToEmail { get; init; }
    public TimeSpan Cooldown { get; init; }
    public TimeSpan? Repeat { get; init; }
}

// Storage for notifications; one implementation in memory (tests), one in the database
public interface INotificationStore
{
    Task AddAsync(OutgoingNotification notification);
    Task UpdateAsync(OutgoingNotification notification);

    // Pending notifications due at `now`, earliest first
    Task<IReadOnlyList<OutgoingNotification>> DueAsync(DateTimeOffset now);

    // Pending notifications of a state, or of an event and key, of the given kinds
    Task<IReadOnlyList<OutgoingNotification>> PendingAsync(long stateId, params NotificationKind[] kinds);
    Task<IReadOnlyList<OutgoingNotification>> PendingAsync(string plugin, string eventName, string? key, params NotificationKind[] kinds);

    // Whether any notification of the state was sent (an end push needs a start push first)
    Task<bool> AnySentAsync(long stateId, params NotificationKind[] kinds);

    // When the last start push for this event, key and channel was sent (for cooldowns)
    Task<DateTimeOffset?> LastSentAsync(string plugin, string eventName, string? key, NotificationChannel channel);
}

public sealed class MemoryNotificationStore : INotificationStore
{
    private readonly List<OutgoingNotification> _all = [];
    private long _nextId = 1;

    public IReadOnlyList<OutgoingNotification> All
    {
        get { lock (_all) return _all.ToList(); }
    }

    public Task AddAsync(OutgoingNotification notification)
    {
        lock (_all)
        {
            notification.Id = _nextId++;
            _all.Add(notification);
        }
        return Task.CompletedTask;
    }

    public Task UpdateAsync(OutgoingNotification notification) => Task.CompletedTask;

    public Task<IReadOnlyList<OutgoingNotification>> DueAsync(DateTimeOffset now) => Query(n =>
        n.Status == NotificationStatus.Pending && n.DueAt <= now);

    public Task<IReadOnlyList<OutgoingNotification>> PendingAsync(long stateId, params NotificationKind[] kinds) => Query(n =>
        n.Status == NotificationStatus.Pending && n.StateId == stateId && kinds.Contains(n.Kind));

    public Task<IReadOnlyList<OutgoingNotification>> PendingAsync(string plugin, string eventName, string? key, params NotificationKind[] kinds) =>
        Query(n => n.Status == NotificationStatus.Pending && n.Plugin == plugin && n.Event == eventName && n.Key == key && kinds.Contains(n.Kind));

    public Task<bool> AnySentAsync(long stateId, params NotificationKind[] kinds)
    {
        lock (_all)
            return Task.FromResult(_all.Any(n => n.StateId == stateId && n.Status == NotificationStatus.Sent && kinds.Contains(n.Kind)));
    }

    public Task<DateTimeOffset?> LastSentAsync(string plugin, string eventName, string? key, NotificationChannel channel)
    {
        lock (_all)
            return Task.FromResult(_all
                .Where(n => n.Status == NotificationStatus.Sent && n.Kind == NotificationKind.Trigger && n.Plugin == plugin
                            && n.Event == eventName && n.Key == key && n.Channel == channel)
                .Max(n => n.SentAt));
    }

    private Task<IReadOnlyList<OutgoingNotification>> Query(Func<OutgoingNotification, bool> predicate)
    {
        lock (_all)
            return Task.FromResult<IReadOnlyList<OutgoingNotification>>(
                _all.Where(predicate).OrderBy(n => n.DueAt).ThenBy(n => n.Id).ToList());
    }
}
