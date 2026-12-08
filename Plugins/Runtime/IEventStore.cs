namespace Management.Api.Plugins.Runtime;

// Storage for events, states and pending checks. Reads are synchronous because expressions evaluate
// synchronously; implementations serve them from memory and persist writes.
public interface IEventStore
{
    // Fills memory from the database at startup
    Task LoadAsync(DateTimeOffset now, CancellationToken cancellationToken);

    // Occurrences of an event in a time range, oldest first. `to` is inclusive; `from` as given.
    // key null = any key.
    IReadOnlyList<Occurrence> History(string plugin, string eventName, string? key,
        DateTimeOffset from, bool fromInclusive, DateTimeOffset to);

    State? OpenState(string plugin, string eventName, string? key);
    State? State(long id);
    IReadOnlyList<State> OpenStates(string plugin);
    IReadOnlyList<State> AllOpenStates();

    // Pending checks due at `now`, earliest first
    IReadOnlyList<PendingCheck> DueChecks(string plugin, DateTimeOffset now);

    // Assigns the Id
    Task AddOccurrenceAsync(Occurrence occurrence);
    Task AddStateAsync(State state);
    Task UpdateStateAsync(State state);
    Task AddCheckAsync(PendingCheck check);
    Task RemoveCheckAsync(PendingCheck check);

    // Deletes occurrences of the given events older than now - keep (events without severity, spec 4.5)
    Task PruneAsync(string plugin, IReadOnlyDictionary<string, TimeSpan> keep, DateTimeOffset now);
}

// Gets everything that happens in all plugins: notifications, the live stream
public interface IEventSubscriber
{
    void Occurred(Loading.EventDefinition definition, Occurrence occurrence, State? state, bool opened);
    void Ended(Loading.EventDefinition? definition, State state, bool notify);
}

// Receives what happened in one engine
public interface IEventSink
{
    // An event fired. For states: opened = a new state, otherwise a repeat of the open one.
    void Occurred(Loading.EventDefinition definition, Occurrence occurrence, State? state, bool opened);

    // A state ended. notify = false when it was closed for a reason other than its `end` (spec 7.4).
    void Ended(Loading.EventDefinition? definition, State state, bool notify);

    // Evaluating an event failed (spec 7.2)
    void RuntimeError(string plugin, string eventName, string message);
}
