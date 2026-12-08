using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Storage;

namespace Management.Api.Plugins.Hosting;

// Dry runs for POST /api/plugins/<plugin>/test/<source>/<output>: one raw input through a plugin against the
// real history, with nothing stored and nothing sent. Checks with future windows aren't decided; they are
// reported with their due time.
public static class PluginTester
{
    public sealed record OutputResult(string Name, string? Key, IReadOnlyDictionary<string, object?> Data);
    public sealed record EventResult(string Event, string? Key, string? Severity, string Message, string? State, IReadOnlyDictionary<string, object?> Data);
    public sealed record EndResult(string Event, string? Key, string Message);
    public sealed record PendingResult(string Event, string Kind, string? Key, DateTimeOffset DueAt);
    public sealed record Result(OutputResult? Output, IReadOnlyList<EventResult> Events, IReadOnlyList<EndResult> Ended,
        IReadOnlyList<PendingResult> Pending, IReadOnlyList<string> Errors);

    public static async Task<Result> RunAsync(PluginDefinition plugin, IEventStore store, TimeProvider time, TimeZoneInfo zone,
        string sourceName, string outputName, Value raw)
    {
        var dryStore = new DryRunStore(store);
        var sink = new RecordingSink();
        var engine = new PluginEngine(plugin, dryStore, sink, time, zone);
        var now = time.GetUtcNow();

        var mapped = engine.Map(sourceName, outputName, raw, now, out var mapError);
        if (mapped is null)
            return new Result(null, [], [], [], [mapError ?? $"{sourceName}.{outputName} doesn't exist"]);

        await engine.OutputAsync(sourceName, outputName, raw, now);

        return new Result(
            new OutputResult(mapped.Name, mapped.Key, Plain(mapped.Fields)),
            sink.Occurred.Select(o => new EventResult(
                o.Occurrence.Event, o.Occurrence.Key, o.Occurrence.Severity?.ToString().ToLowerInvariant(), o.Occurrence.Message,
                o.State is null ? null : o.Opened ? "opened" : "repeat",
                Plain(o.Occurrence.Data))).ToList(),
            sink.Ended.Select(s => new EndResult(s.Event, s.Key, s.EndMessage ?? "")).ToList(),
            dryStore.NewChecks.Select(c => new PendingResult(c.Event, c.Kind.ToString().ToLowerInvariant(), c.Trigger.Key, c.DueAt)).ToList(),
            sink.Errors);
    }

    // Values as plain JSON-friendly objects for the response
    private static IReadOnlyDictionary<string, object?> Plain(IReadOnlyDictionary<string, Value> fields) =>
        fields.ToDictionary(f => f.Key, f => Plain(f.Value));

    private static object? Plain(Value value) => value.Kind switch
    {
        ValueKind.Null => null,
        ValueKind.Bool => value.AsBool,
        ValueKind.Number => value.AsNumber,
        ValueKind.String => value.AsString,
        ValueKind.Duration => value.AsDuration.TotalSeconds,
        ValueKind.Time => value.AsTime,
        ValueKind.List => value.AsList.Select(Plain).ToList(),
        _ => Plain(value.AsRecord)
    };

    private sealed class RecordingSink : IEventSink
    {
        public List<(Occurrence Occurrence, State? State, bool Opened)> Occurred { get; } = [];
        public List<State> Ended { get; } = [];
        public List<string> Errors { get; } = [];

        void IEventSink.Occurred(EventDefinition definition, Occurrence occurrence, State? state, bool opened) =>
            Occurred.Add((occurrence, state, opened));

        void IEventSink.Ended(EventDefinition? definition, State state, bool notify) => Ended.Add(state);

        void IEventSink.RuntimeError(string plugin, string eventName, string message) => Errors.Add($"{eventName}: {message}");
    }

    // Reads the real store, keeps every write to itself. States are copied before the engine can change
    // them, so the real (cached) states stay untouched.
    private sealed class DryRunStore(IEventStore inner) : IEventStore
    {
        private readonly List<Occurrence> _occurrences = [];
        private readonly Dictionary<long, State> _states = new();
        private long _nextId = -1;

        public List<PendingCheck> NewChecks { get; } = [];

        public Task LoadAsync(DateTimeOffset now, CancellationToken cancellationToken) => Task.CompletedTask;

        public IReadOnlyList<Occurrence> History(string plugin, string eventName, string? key,
            DateTimeOffset from, bool fromInclusive, DateTimeOffset to) =>
            inner.History(plugin, eventName, key, from, fromInclusive, to)
                .Concat(_occurrences.Where(o => o.Plugin == plugin && o.Event == eventName && (key is null || o.Key == key)
                                                && (fromInclusive ? o.Time >= from : o.Time > from) && o.Time <= to))
                .OrderBy(o => o.Time).ToList();

        public State? OpenState(string plugin, string eventName, string? key)
        {
            var own = _states.Values.Where(s => s.Plugin == plugin && s.Event == eventName && s.Key == key).ToList();
            if (own.FirstOrDefault(s => s.IsOpen) is { } open)
                return open;
            if (own.Count > 0)
                return null; // the real one was ended in this dry run
            return inner.OpenState(plugin, eventName, key) is { } real ? Copy(real) : null;
        }

        public State? State(long id) =>
            _states.TryGetValue(id, out var own) ? own : inner.State(id) is { } real ? Copy(real) : null;

        public IReadOnlyList<State> OpenStates(string plugin) => inner.OpenStates(plugin).Select(Copy).ToList();
        public IReadOnlyList<State> AllOpenStates() => inner.AllOpenStates().Select(Copy).ToList();
        public IReadOnlyList<PendingCheck> DueChecks(string plugin, DateTimeOffset now) => [];

        public Task AddOccurrenceAsync(Occurrence occurrence)
        {
            occurrence.Id = _nextId--;
            _occurrences.Add(occurrence);
            return Task.CompletedTask;
        }

        public Task AddStateAsync(State state)
        {
            state.Id = _nextId--;
            _states[state.Id] = state;
            return Task.CompletedTask;
        }

        public Task UpdateStateAsync(State state) => Task.CompletedTask;

        public Task AddCheckAsync(PendingCheck check)
        {
            NewChecks.Add(check);
            return Task.CompletedTask;
        }

        public Task RemoveCheckAsync(PendingCheck check) => Task.CompletedTask;
        public Task PruneAsync(string plugin, IReadOnlyDictionary<string, TimeSpan> keep, DateTimeOffset now) => Task.CompletedTask;

        private State Copy(State real)
        {
            if (_states.TryGetValue(real.Id, out var copy))
                return copy;
            copy = new State
            {
                Id = real.Id, Plugin = real.Plugin, Event = real.Event, Key = real.Key, Severity = real.Severity,
                OpenedAt = real.OpenedAt, Data = real.Data, Message = real.Message, Repeats = real.Repeats,
                EndedAt = real.EndedAt, EndMessage = real.EndMessage, EndReason = real.EndReason,
            };
            _states[real.Id] = copy;
            return copy;
        }
    }
}
