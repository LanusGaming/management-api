namespace Management.Api.Plugins.Runtime;

// Everything in memory, for the tests. Locked, because the host runs each plugin on its own queue.
public sealed class MemoryEventStore : IEventStore
{
    private readonly object _sync = new();
    private readonly List<Occurrence> _occurrences = [];
    private readonly Dictionary<long, State> _states = new();
    private readonly List<PendingCheck> _checks = [];
    private long _nextOccurrenceId = 1, _nextStateId = 1, _nextCheckId = 1;

    public IReadOnlyList<Occurrence> Occurrences
    {
        get { lock (_sync) return _occurrences.ToList(); }
    }

    public IReadOnlyList<State> States
    {
        get { lock (_sync) return _states.Values.ToList(); }
    }

    public IReadOnlyList<PendingCheck> Checks
    {
        get { lock (_sync) return _checks.ToList(); }
    }

    public Task LoadAsync(DateTimeOffset now, CancellationToken cancellationToken) => Task.CompletedTask;

    public IReadOnlyList<Occurrence> History(string plugin, string eventName, string? key,
        DateTimeOffset from, bool fromInclusive, DateTimeOffset to)
    {
        lock (_sync)
            return _occurrences
                .Where(o => o.Plugin == plugin && o.Event == eventName && (key is null || o.Key == key)
                            && (fromInclusive ? o.Time >= from : o.Time > from) && o.Time <= to)
                .OrderBy(o => o.Time).ThenBy(o => o.Id)
                .ToList();
    }

    public State? OpenState(string plugin, string eventName, string? key)
    {
        lock (_sync)
            return _states.Values.FirstOrDefault(s => s.IsOpen && s.Plugin == plugin && s.Event == eventName && s.Key == key);
    }

    public State? State(long id)
    {
        lock (_sync)
            return _states.GetValueOrDefault(id);
    }

    public IReadOnlyList<State> OpenStates(string plugin)
    {
        lock (_sync)
            return _states.Values.Where(s => s.IsOpen && s.Plugin == plugin).OrderBy(s => s.Id).ToList();
    }

    public IReadOnlyList<State> AllOpenStates()
    {
        lock (_sync)
            return _states.Values.Where(s => s.IsOpen).OrderBy(s => s.Id).ToList();
    }

    public IReadOnlyList<PendingCheck> DueChecks(string plugin, DateTimeOffset now)
    {
        lock (_sync)
            return _checks.Where(c => c.Plugin == plugin && c.DueAt <= now).OrderBy(c => c.DueAt).ThenBy(c => c.Id).ToList();
    }

    public Task AddOccurrenceAsync(Occurrence occurrence)
    {
        lock (_sync)
        {
            occurrence.Id = _nextOccurrenceId++;
            _occurrences.Add(occurrence);
        }
        return Task.CompletedTask;
    }

    public Task AddStateAsync(State state)
    {
        lock (_sync)
        {
            state.Id = _nextStateId++;
            _states[state.Id] = state;
        }
        return Task.CompletedTask;
    }

    public Task UpdateStateAsync(State state) => Task.CompletedTask;

    public Task AddCheckAsync(PendingCheck check)
    {
        lock (_sync)
        {
            check.Id = _nextCheckId++;
            _checks.Add(check);
        }
        return Task.CompletedTask;
    }

    public Task RemoveCheckAsync(PendingCheck check)
    {
        lock (_sync)
            _checks.Remove(check);
        return Task.CompletedTask;
    }

    public Task PruneAsync(string plugin, IReadOnlyDictionary<string, TimeSpan> keep, DateTimeOffset now)
    {
        lock (_sync)
            _occurrences.RemoveAll(o => o.Plugin == plugin && keep.TryGetValue(o.Event, out var span) && o.Time < now - span);
        return Task.CompletedTask;
    }
}
