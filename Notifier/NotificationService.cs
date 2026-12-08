using System.Threading.Channels;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;

namespace Management.Api.Notifier;

// Turns events into pushes and emails (spec 6): schedules them per the event's settings, applies delay,
// end delay, cooldown and repeat, sends with retries and the email fallback. Everything runs on one
// queue, so the rules never race each other.
public sealed class NotificationService(
    INotificationStore store,
    IEnumerable<INotificationSender> senders,
    TimeProvider time,
    ILogger<NotificationService> logger) : BackgroundService, IEventSubscriber
{
    // ntfy (and email) are retried after these waits, then the notification has failed
    public static readonly IReadOnlyList<TimeSpan> RetryDelays =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>();
    private readonly Dictionary<NotificationChannel, INotificationSender> _senders = senders.ToDictionary(s => s.Channel);

    private DateTimeOffset Now => time.GetUtcNow();

    // From the plugin engines (any thread): queued, handled in order by ProcessAsync
    public void Occurred(EventDefinition definition, Occurrence occurrence, State? state, bool opened) =>
        _work.Writer.TryWrite(() => OnOccurredAsync(definition, occurrence, state, opened));

    public void Ended(EventDefinition? definition, State state, bool notify) =>
        _work.Writer.TryWrite(() => OnEndedAsync(definition, state, notify));

    // A test push or email through the real channel (the API's test endpoint)
    public Task<OutgoingNotification> TestAsync(NotificationChannel channel)
    {
        var done = new TaskCompletionSource<OutgoingNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Writer.TryWrite(async () =>
        {
            var notification = new OutgoingNotification
            {
                Plugin = "test",
                Event = "test",
                Kind = NotificationKind.Test,
                Channel = channel,
                CreatedAt = Now,
                DueAt = Now,
                Title = "Test notification",
                Body = $"Sent from management-api at {Now.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
                Priority = NtfyPriority.Default,
            };
            await store.AddAsync(notification);
            await SendAsync(notification);
            done.TrySetResult(notification);
        });
        return done.Task;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessAsync();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Processing notifications failed");
            }

            try
            {
                // Wake up for new work, or after a second for due notifications
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                tick.CancelAfter(TimeSpan.FromSeconds(1));
                await _work.Reader.WaitToReadAsync(tick.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // Handles queued events, then sends what is due
    public async Task ProcessAsync()
    {
        while (_work.Reader.TryRead(out var work))
            await work();

        foreach (var notification in await store.DueAsync(Now))
            await SendAsync(notification);
    }

    private async Task OnOccurredAsync(EventDefinition definition, Occurrence occurrence, State? state, bool opened)
    {
        if (definition.Notifications is not { } settings)
            return;
        if (state is not null && !opened)
            return; // a repeat of an open state never notifies

        // A state that opens again cancels the end push still waiting for its end delay
        if (state is not null)
            foreach (var pending in await store.PendingAsync(occurrence.Plugin, occurrence.Event, occurrence.Key, NotificationKind.End))
                await CloseAsync(pending, NotificationStatus.Cancelled, "the state opened again within the end delay");

        await ScheduleAsync(settings.OnTrigger, NotificationKind.Trigger, occurrence.Plugin, occurrence.Event, occurrence.Key,
            occurrence.Severity, occurrence.Time, occurrence.Message, occurrence.Id == 0 ? null : occurrence.Id, state?.Id);
    }

    private async Task OnEndedAsync(EventDefinition? definition, State state, bool notify)
    {
        // Start pushes still waiting for their delay, and reminders, are no longer needed
        foreach (var pending in await store.PendingAsync(state.Id, NotificationKind.Trigger, NotificationKind.Repeat))
            await CloseAsync(pending, NotificationStatus.Cancelled, pending.Kind == NotificationKind.Trigger
                ? "the state ended before the delay passed"
                : "the state ended");

        if (!notify || definition?.Notifications is not { } settings)
            return;
        if (!await store.AnySentAsync(state.Id, NotificationKind.Trigger))
            return; // nobody was told it started, so nobody needs to hear it ended

        await ScheduleAsync(settings.OnEnd, NotificationKind.End, state.Plugin, state.Event, state.Key,
            state.Severity, state.EndedAt ?? Now, state.EndMessage ?? $"{state.Event} ended", null, state.Id);
    }

    private async Task ScheduleAsync(PhaseSettings phase, NotificationKind kind, string plugin, string eventName, string? key,
        Severity? severity, DateTimeOffset at, string body, long? eventId, long? stateId)
    {
        var title = key is null ? $"{plugin}: {eventName}" : $"{plugin}: {eventName} ({key})";

        if (phase.Ntfy.Enabled)
            await store.AddAsync(new OutgoingNotification
            {
                Plugin = plugin, Event = eventName, Key = key, Severity = severity, EventId = eventId, StateId = stateId,
                Kind = kind, Channel = NotificationChannel.Ntfy, CreatedAt = Now, DueAt = at + phase.Ntfy.Delay,
                Title = title, Body = body,
                Priority = phase.Ntfy.Priority, Topic = phase.Ntfy.Topic, FallbackToEmail = phase.Ntfy.FallbackToEmail,
                Cooldown = phase.Ntfy.Cooldown, Repeat = phase.Ntfy.Repeat,
            });

        if (phase.Email.Enabled)
            await store.AddAsync(new OutgoingNotification
            {
                Plugin = plugin, Event = eventName, Key = key, Severity = severity, EventId = eventId, StateId = stateId,
                Kind = kind, Channel = NotificationChannel.Email, CreatedAt = Now, DueAt = at + phase.Email.Delay,
                Title = title, Body = body,
                Important = phase.Email.Important, Cooldown = phase.Email.Cooldown, Repeat = phase.Email.Repeat,
            });
    }

    private async Task SendAsync(OutgoingNotification notification)
    {
        if (notification.Kind == NotificationKind.Trigger && notification.Cooldown > TimeSpan.Zero
            && await store.LastSentAsync(notification.Plugin, notification.Event, notification.Key, notification.Channel) is { } last
            && Now - last < notification.Cooldown)
        {
            await CloseAsync(notification, NotificationStatus.Suppressed, $"cooldown: the last push was {Now - last:hh\\:mm\\:ss} ago");
            return;
        }

        try
        {
            if (!_senders.TryGetValue(notification.Channel, out var sender))
                throw new NotificationException($"no sender for {notification.Channel}", permanent: true);
            notification.Attempts++;
            await sender.SendAsync(notification, CancellationToken.None);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var failure = e as NotificationException ?? new NotificationException(e.Message, permanent: false);
            await FailedAttemptAsync(notification, failure);
            return;
        }

        notification.Status = NotificationStatus.Sent;
        notification.SentAt = Now;
        notification.Reason = null;
        await store.UpdateAsync(notification);
        logger.LogInformation("Sent {Kind} {Channel}: {Title}", notification.Kind, notification.Channel, notification.Title);

        // Reminders while the state stays open
        if (notification.Kind is NotificationKind.Trigger or NotificationKind.Repeat && notification.Repeat is { } repeat
            && notification.StateId is not null)
            await store.AddAsync(Copy(notification, NotificationKind.Repeat, notification.Channel, Now + repeat));
    }

    private async Task FailedAttemptAsync(OutgoingNotification notification, NotificationException failure)
    {
        notification.Reason = failure.Message;
        if (!failure.Permanent && notification.Attempts <= RetryDelays.Count)
        {
            notification.DueAt = Now + RetryDelays[notification.Attempts - 1];
            await store.UpdateAsync(notification);
            logger.LogWarning("{Channel} failed ({Reason}), retrying at {DueAt}", notification.Channel, failure.Message, notification.DueAt);
            return;
        }

        notification.Status = NotificationStatus.Failed;
        await store.UpdateAsync(notification);
        logger.LogError("{Channel} failed for good: {Reason} ({Title})", notification.Channel, failure.Message, notification.Title);

        if (notification.Channel == NotificationChannel.Ntfy && notification.FallbackToEmail)
        {
            var fallback = Copy(notification, NotificationKind.Fallback, NotificationChannel.Email, Now);
            await store.AddAsync(fallback);
            await SendAsync(fallback);
        }
    }

    private async Task CloseAsync(OutgoingNotification notification, NotificationStatus status, string reason)
    {
        notification.Status = status;
        notification.Reason = reason;
        await store.UpdateAsync(notification);
    }

    private OutgoingNotification Copy(OutgoingNotification source, NotificationKind kind, NotificationChannel channel, DateTimeOffset dueAt) => new()
    {
        Plugin = source.Plugin, Event = source.Event, Key = source.Key, Severity = source.Severity,
        EventId = source.EventId, StateId = source.StateId,
        Kind = kind, Channel = channel, CreatedAt = Now, DueAt = dueAt,
        Title = source.Title, Body = source.Body,
        Priority = source.Priority, Topic = source.Topic,
        // A fallback email for a critical event is marked important
        Important = channel == NotificationChannel.Email && (source.Important || source.Severity == Severity.Critical),
        FallbackToEmail = kind != NotificationKind.Fallback && source.FallbackToEmail,
        Repeat = kind == NotificationKind.Fallback ? null : source.Repeat,
    };
}
