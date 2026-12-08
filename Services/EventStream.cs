using Management.Api.DTOs;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;

namespace Management.Api.Services;

// Feeds /api/events/stream with everything the plugins produce
public sealed class EventStream(Broadcaster<EventStreamItem> broadcaster) : IEventSubscriber
{
    public void Occurred(EventDefinition definition, Occurrence occurrence, State? state, bool opened) =>
        broadcaster.Broadcast(new EventStreamItem
        {
            Type = "occurred",
            Event = EventDto.From(occurrence),
            State = state is null ? null : StateDto.From(state),
        });

    public void Ended(EventDefinition? definition, State state, bool notify) =>
        broadcaster.Broadcast(new EventStreamItem { Type = "ended", State = StateDto.From(state) });
}
