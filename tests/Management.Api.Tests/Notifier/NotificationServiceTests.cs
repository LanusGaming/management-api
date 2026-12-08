using Management.Api.Notifier;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Tests.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using static Management.Api.Tests.Loading.LoadingHelpers;

namespace Management.Api.Tests.Notifier;

internal sealed class FakeSender(NotificationChannel channel, ManualTime time) : INotificationSender
{
    public NotificationChannel Channel => channel;
    public List<(DateTimeOffset At, OutgoingNotification Notification)> Sent { get; } = [];
    public Func<OutgoingNotification, NotificationException?> Fail { get; set; } = _ => null;

    public Task SendAsync(OutgoingNotification notification, CancellationToken cancellationToken)
    {
        if (Fail(notification) is { } failure)
            throw failure;
        Sent.Add((time.Now, notification));
        return Task.CompletedTask;
    }
}

public class NotificationServiceTests
{
    private const string Plugin = """
        sources:
          docker:
            type: docker
            emits:
              event:
                key: container
                data:
                  container: event.Actor.Attributes.name
        events:
          outage: |
            critical on docker.event
            message "outage"
            end on docker.event message "up again"
          down: |
            critical on docker.event
            message "down"
            end on docker.event message "down is over"
          hot: |
            warning on docker.event
            message "hot"
            end on docker.event message "cool"
          news: |
            info on docker.event
            message "news"
          quiet: |
            debug on docker.event
            message "quiet"
          block: on docker.event
        notifications:
          hot:
            on_trigger: { ntfy: { delay: 10m } }
            on_end: { ntfy: { delay: 10m } }
          news:
            on_trigger: { ntfy: { cooldown: 1h } }
          down:
            on_trigger:
              ntfy: { repeat: 6h }
              email: { enabled: true }
        """;

    private readonly ManualTime _time = new(EngineHarness.Start);
    private readonly MemoryNotificationStore _store = new();
    private readonly FakeSender _ntfy;
    private readonly FakeSender _email;
    private readonly NotificationService _service;
    private readonly PluginDefinition _plugin = Ok(Compile(Plugin));
    private long _nextId = 1;

    public NotificationServiceTests()
    {
        _ntfy = new FakeSender(NotificationChannel.Ntfy, _time);
        _email = new FakeSender(NotificationChannel.Email, _time);
        _service = new NotificationService(_store, [_ntfy, _email], _time, NullLogger<NotificationService>.Instance);
    }

    private Occurrence Occurrence(string eventName, string key) => new()
    {
        Id = _nextId++,
        Plugin = "test",
        Event = eventName,
        Key = key,
        Time = _time.Now,
        DecidedAt = _time.Now,
        Severity = _plugin.Event(eventName)!.Severity,
        Message = eventName,
        Data = new Dictionary<string, Value>(),
        TriggeredBy = "docker.event",
    };

    private async Task<State> Open(string eventName, string key = "jellyfin")
    {
        var occurrence = Occurrence(eventName, key);
        var state = new State
        {
            Id = _nextId++,
            Plugin = "test",
            Event = eventName,
            Key = key,
            Severity = occurrence.Severity,
            OpenedAt = _time.Now,
            Data = occurrence.Data,
            Message = occurrence.Message,
        };
        _service.Occurred(_plugin.Event(eventName)!, occurrence, state, opened: true);
        await _service.ProcessAsync();
        return state;
    }

    private async Task End(State state, bool notify = true)
    {
        state.EndedAt = _time.Now;
        state.EndMessage = $"{state.Event} over";
        _service.Ended(_plugin.Event(state.Event), state, notify);
        await _service.ProcessAsync();
    }

    private async Task Moment(string eventName, string key = "jellyfin")
    {
        _service.Occurred(_plugin.Event(eventName)!, Occurrence(eventName, key), null, opened: false);
        await _service.ProcessAsync();
    }

    private async Task Advance(TimeSpan by)
    {
        _time.Now += by;
        await _service.ProcessAsync();
    }

    private IEnumerable<string> NtfySent => _ntfy.Sent.Select(s => $"{s.Notification.Kind}:{s.Notification.Event}");

    [Fact]
    public async Task A_critical_state_pushes_urgently_and_its_end_quietly()
    {
        var state = await Open("outage");

        var (_, start) = Assert.Single(_ntfy.Sent);
        Assert.Equal(("test: outage (jellyfin)", "outage", NtfyPriority.Urgent), (start.Title, start.Body, start.Priority));

        await Advance(TimeSpan.FromMinutes(5));
        await End(state);

        var end = _ntfy.Sent[1].Notification;
        Assert.Equal((NotificationKind.End, NtfyPriority.Low, "outage over"), (end.Kind, end.Priority, end.Body));
        Assert.Empty(_email.Sent);
        Assert.All(_store.All, n => Assert.Equal(NotificationStatus.Sent, n.Status));
    }

    [Fact]
    public async Task Only_events_with_a_notifying_severity_push()
    {
        await Moment("news");
        await Moment("quiet");
        await Moment("block");

        var (_, news) = Assert.Single(_ntfy.Sent);
        Assert.Equal(NtfyPriority.Low, news.Priority);
        Assert.Single(_store.All);
    }

    [Fact]
    public async Task Repeats_of_an_open_state_dont_push()
    {
        var state = await Open("outage");
        _service.Occurred(_plugin.Event("outage")!, Occurrence("outage", "jellyfin"), state, opened: false);
        await _service.ProcessAsync();

        Assert.Single(_ntfy.Sent);
    }

    [Fact]
    public async Task A_state_shorter_than_its_delay_stays_silent()
    {
        var state = await Open("hot");
        Assert.Empty(_ntfy.Sent);

        await Advance(TimeSpan.FromMinutes(3));
        await End(state);
        await Advance(TimeSpan.FromMinutes(30));

        Assert.Empty(_ntfy.Sent);
        var cancelled = Assert.Single(_store.All);
        Assert.Equal(NotificationStatus.Cancelled, cancelled.Status);
        Assert.Equal("the state ended before the delay passed", cancelled.Reason);
    }

    [Fact]
    public async Task The_end_push_waits_until_the_state_stays_ended()
    {
        // Hot for 12 min: pushed after 10; cool for 5 min, hot again: no "cool" push in between
        var first = await Open("hot");
        await Advance(TimeSpan.FromMinutes(12));
        await End(first);
        await Advance(TimeSpan.FromMinutes(5));
        var second = await Open("hot");

        Assert.Equal(["Trigger:hot"], NtfySent);
        Assert.Contains(_store.All, n => n is { Kind: NotificationKind.End, Status: NotificationStatus.Cancelled }
                                         && n.Reason == "the state opened again within the end delay");

        // Hot again for 11 min (pushed), then cool for good: the end push comes 10 min later
        await Advance(TimeSpan.FromMinutes(11));
        await End(second);
        await Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(["Trigger:hot", "Trigger:hot"], NtfySent);
        await Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(["Trigger:hot", "Trigger:hot", "End:hot"], NtfySent);
    }

    [Fact]
    public async Task Cooldown_allows_one_push_per_event_key_and_channel()
    {
        await Moment("news");
        await Advance(TimeSpan.FromMinutes(30));
        await Moment("news");
        await Moment("news", key: "vault");
        await Advance(TimeSpan.FromMinutes(31));
        await Moment("news");

        Assert.Equal(["jellyfin", "vault", "jellyfin"], _ntfy.Sent.Select(s => s.Notification.Key));
        var suppressed = Assert.Single(_store.All, n => n.Status == NotificationStatus.Suppressed);
        Assert.StartsWith("cooldown", suppressed.Reason);
    }

    [Fact]
    public async Task Repeat_reminds_while_the_state_stays_open()
    {
        var state = await Open("down");
        Assert.Equal(["Trigger:down"], NtfySent);
        Assert.Single(_email.Sent);

        await Advance(TimeSpan.FromHours(6));
        await Advance(TimeSpan.FromHours(6));
        Assert.Equal(["Trigger:down", "Repeat:down", "Repeat:down"], NtfySent);
        Assert.Single(_email.Sent); // email has no repeat set

        await Advance(TimeSpan.FromHours(1));
        await End(state);
        await Advance(TimeSpan.FromHours(12));
        Assert.Equal(["Trigger:down", "Repeat:down", "Repeat:down", "End:down"], NtfySent);
    }

    [Fact]
    public async Task Ntfy_is_retried_and_then_falls_back_to_email()
    {
        _ntfy.Fail = _ => new NotificationException("ntfy can't be reached", permanent: false);
        await Open("outage");

        await Advance(TimeSpan.FromSeconds(10));
        await Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(_email.Sent);
        await Advance(TimeSpan.FromMinutes(5));

        var ntfy = Assert.Single(_store.All, n => n.Channel == NotificationChannel.Ntfy);
        Assert.Equal((NotificationStatus.Failed, 4), (ntfy.Status, ntfy.Attempts));
        var (_, fallback) = Assert.Single(_email.Sent);
        Assert.Equal((NotificationKind.Fallback, true, "outage"), (fallback.Kind, fallback.Important, fallback.Body));
    }

    [Fact]
    public async Task A_permanent_failure_falls_back_at_once()
    {
        _ntfy.Fail = _ => new NotificationException("ntfy isn't configured", permanent: true);
        await Open("outage");

        Assert.Single(_email.Sent);
        Assert.Equal(1, _store.All.Single(n => n.Channel == NotificationChannel.Ntfy).Attempts);
    }

    [Fact]
    public async Task Info_has_no_email_fallback()
    {
        _ntfy.Fail = _ => new NotificationException("ntfy isn't configured", permanent: true);
        await Moment("news");

        Assert.Empty(_email.Sent);
    }

    [Fact]
    public async Task States_closed_for_other_reasons_send_no_end_push()
    {
        var state = await Open("outage");
        await End(state, notify: false);

        Assert.Equal(["Trigger:outage"], NtfySent);
    }

    [Fact]
    public async Task A_test_notification_goes_through_the_channel()
    {
        var sending = _service.TestAsync(NotificationChannel.Email);
        await _service.ProcessAsync();
        var sent = await sending;

        Assert.Equal(NotificationStatus.Sent, sent.Status);
        Assert.Equal(NotificationKind.Test, Assert.Single(_email.Sent).Notification.Kind);
    }
}
