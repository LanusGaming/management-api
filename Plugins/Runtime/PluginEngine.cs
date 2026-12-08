using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;

namespace Management.Api.Plugins.Runtime;

// Runs one plugin: turns source outputs into events, opens and ends states, schedules and decides
// pending checks (spec 4, 5.6, 5.7). Not thread-safe: the host feeds each plugin through one queue.
public sealed class PluginEngine(
    PluginDefinition plugin,
    IEventStore store,
    IEventSink sink,
    TimeProvider time,
    TimeZoneInfo zone)
{
    // Events cascade at most this deep; loops are rejected when loading, this is only a safety net
    private const int MaxDepth = 64;

    // Events without severity are kept this much longer than their longest window (spec 4.5)
    public static readonly TimeSpan RetentionMargin = TimeSpan.FromHours(1);

    public PluginDefinition Plugin { get; } = plugin;

    private DateTimeOffset Now => time.GetUtcNow();

    // A source produced an output: map its raw input to the declared data and run everything it triggers
    public async Task OutputAsync(string sourceName, string outputName, Value raw, DateTimeOffset at)
    {
        if (Map(sourceName, outputName, raw, at, out var error) is { } firing)
            await RunAsync([firing]);
        else if (error is not null)
            sink.RuntimeError(Plugin.Id, $"{sourceName}.{outputName}", error);
    }

    // The output's declared data for a raw input, as the firing that triggers events; null if the output
    // doesn't exist (error null) or a data expression failed (error set)
    public Firing? Map(string sourceName, string outputName, Value raw, DateTimeOffset at, out string? error)
    {
        error = null;
        if (!Plugin.Sources.TryGetValue(sourceName, out var source) || !source.Outputs.TryGetValue(outputName, out var output))
            return null;

        var rawVariable = SourceTypes.All[source.Type].RawVariable;
        var context = new Context(this, at, null, rawVariable is null
            ? new Dictionary<string, Value>()
            : new Dictionary<string, Value> { [rawVariable] = raw });

        var fields = new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (var (name, expression) in output.Data)
        {
            try
            {
                fields[name] = Evaluator.Evaluate(expression, context);
            }
            catch (EvaluationException e)
            {
                error = $"{e.Message} ({e.Position})";
                return null;
            }
        }

        string? key = null;
        if (output.Key is { } keyExpression)
        {
            try
            {
                key = Records.KeyText(Evaluator.Evaluate(keyExpression, new Context(this, at, null, fields)));
            }
            catch (EvaluationException e)
            {
                error = $"key: {e.Message} ({e.Position})";
                return null;
            }
        }
        return new Firing(output.FullName, key, at, fields);
    }

    // Decides the checks whose windows have passed, including ones that become due on the way (a late
    // decision can schedule further checks that are already due)
    public async Task RunDueChecksAsync()
    {
        IReadOnlyList<PendingCheck> due;
        while ((due = store.DueChecks(Plugin.Id, Now)).Count > 0)
            foreach (var check in due)
                await RunCheckAsync(check);
    }

    private async Task RunCheckAsync(PendingCheck check)
    {
        {
            await store.RemoveCheckAsync(check);

            var definition = Plugin.Event(check.Event);
            if (definition is null || definition.Hash != check.Hash)
                return; // the event changed or was removed since the check was made

            if (check.Kind == CheckKind.End)
            {
                if (check.StateId is { } stateId && store.State(stateId) is { IsOpen: true } state && definition.End is { } end)
                    await EndAsync(definition, end, state, check.Trigger);
                return;
            }

            if (await DecideAsync(definition, check.Trigger) is { } firing)
                await RunAsync([firing]);
        }
    }

    // States of events that no longer exist (or are no longer states) are closed without notification (spec 7.4)
    public async Task CloseOrphanedStatesAsync()
    {
        foreach (var state in store.OpenStates(Plugin.Id))
        {
            if (Plugin.Event(state.Event) is { IsState: true })
                continue;
            state.EndedAt = Now;
            state.EndReason = "removed";
            state.EndMessage = $"{state.Event} ended because it was removed from the plugin";
            await store.UpdateStateAsync(state);
            sink.Ended(null, state, notify: false);
        }
    }

    public Task PruneAsync()
    {
        var keep = Plugin.Events
            .Where(e => !e.KeptForever && e.LongestWindow > TimeSpan.Zero)
            .ToDictionary(e => e.Name, e => e.LongestWindow + RetentionMargin);
        return store.PruneAsync(Plugin.Id, keep, Now);
    }

    // Everything one firing triggers, step by step: in each step all `end` clauses first, then the
    // events that could open or fire, in file order (spec 5.7)
    private async Task RunAsync(List<Firing> step)
    {
        for (var depth = 0; step.Count > 0 && depth < MaxDepth; depth++)
        {
            foreach (var firing in step)
                foreach (var definition in Plugin.Events)
                    if (definition.End is { } end && end.Triggers.Any(t => t.ToString() == firing.Name)
                        && store.OpenState(Plugin.Id, definition.Name, firing.Key) is { } state)
                    {
                        if (end.Delay > TimeSpan.Zero)
                            await ScheduleAsync(definition, CheckKind.End, firing, end.Delay, state.Id);
                        else
                            await EndAsync(definition, end, state, firing);
                    }

            var next = new List<Firing>();
            foreach (var firing in step)
                foreach (var definition in Plugin.Events)
                    if (definition.Triggers.Any(t => t.ToString() == firing.Name))
                    {
                        if (definition.Delay > TimeSpan.Zero)
                            await ScheduleAsync(definition, CheckKind.Open, firing, definition.Delay, null);
                        else if (await DecideAsync(definition, firing) is { } fired)
                            next.Add(fired);
                    }
            step = next;
        }
    }

    private Task ScheduleAsync(EventDefinition definition, CheckKind kind, Firing trigger, TimeSpan delay, long? stateId) =>
        store.AddCheckAsync(new PendingCheck
        {
            Plugin = Plugin.Id,
            Event = definition.Name,
            Kind = kind,
            DueAt = trigger.Time + delay,
            Trigger = trigger,
            StateId = stateId,
            Hash = definition.Hash,
        });

    // Evaluates an event for one trigger; returns the new occurrence as a firing for the next step
    private async Task<Firing?> DecideAsync(EventDefinition definition, Firing trigger)
    {
        var context = new Context(this, trigger.Time, trigger.Key, TriggerNames(trigger));

        if (definition.Condition is { } condition)
        {
            if (!TryEvaluate(definition.Name, () => Evaluator.Evaluate(condition, context), out var holds))
                return null;
            if (!holds.IsTrue)
                return null;
        }

        var data = new Dictionary<string, Value>(StringComparer.Ordinal);
        if (definition.Data.PassThrough)
            foreach (var (name, value) in trigger.Fields)
                data[name] = value;

        var key = trigger.Key;
        foreach (var (name, expression) in definition.Data.Fields)
        {
            if (!TryEvaluate(definition.Name, () => Evaluator.Evaluate(expression, context), out var value))
                return null;
            if (name == "key")
                key = Records.KeyText(value);
            else
                data[name] = value;
        }

        var message = DefaultMessage(definition.Name, key);
        if (definition.Message is { } template)
        {
            var messageContext = new Context(this, trigger.Time, key, Names(data, key, trigger.Time));
            if (!TryEvaluate(definition.Name, () => Value.String(template.Render(messageContext, zone)), out var rendered))
                return null;
            message = rendered.AsString;
        }

        var occurrence = new Occurrence
        {
            Plugin = Plugin.Id,
            Event = definition.Name,
            Key = key,
            Time = trigger.Time,
            DecidedAt = Now,
            Severity = definition.Severity,
            Message = message,
            Data = data,
            TriggeredBy = trigger.Name,
        };

        if (definition.IsState)
        {
            var state = store.OpenState(Plugin.Id, definition.Name, key);
            var opened = state is null;
            if (state is null)
            {
                state = new State
                {
                    Plugin = Plugin.Id,
                    Event = definition.Name,
                    Key = key,
                    Severity = definition.Severity,
                    OpenedAt = trigger.Time,
                    Data = data,
                    Message = message,
                };
                await store.AddStateAsync(state);
            }
            else
            {
                state.Repeats++;
                await store.UpdateStateAsync(state);
            }

            occurrence.StateId = state.Id;
            if (ShouldStore(definition))
                await store.AddOccurrenceAsync(occurrence);
            sink.Occurred(definition, occurrence, state, opened);
        }
        else
        {
            if (ShouldStore(definition))
                await store.AddOccurrenceAsync(occurrence);
            sink.Occurred(definition, occurrence, null, opened: false);
        }

        return new Firing(definition.Name, key, trigger.Time, data, occurrence.Id == 0 ? null : occurrence.Id);
    }

    private async Task EndAsync(EventDefinition definition, EndDefinition end, State state, Firing trigger)
    {
        if (end.Condition is { } condition)
        {
            var context = new Context(this, trigger.Time, trigger.Key, TriggerNames(trigger));
            if (!TryEvaluate(definition.Name, () => Evaluator.Evaluate(condition, context), out var holds) || !holds.IsTrue)
                return;
        }

        var endedAt = trigger.Time;
        var duration = endedAt - state.OpenedAt;
        var message = $"{definition.Name} ended after {ValueFormatter.FormatDuration(duration)}";
        if (end.Message is { } template)
        {
            var names = Names(state.Data, state.Key, state.OpenedAt);
            names["duration"] = Value.Duration(duration);
            var context = new Context(this, trigger.Time, state.Key, names);
            if (TryEvaluate(definition.Name, () => Value.String(template.Render(context, zone)), out var rendered))
                message = rendered.AsString;
        }

        state.EndedAt = endedAt;
        state.EndMessage = message;
        await store.UpdateStateAsync(state);
        sink.Ended(definition, state, notify: true);
    }

    // Building blocks are only stored when a window needs them; everything with a severity is kept
    private static bool ShouldStore(EventDefinition definition) =>
        definition.KeptForever || definition.LongestWindow > TimeSpan.Zero;

    private static string DefaultMessage(string eventName, string? key) =>
        key is null ? eventName : $"{eventName}: {key}";

    // The trigger as it is visible in conditions and data: `docker.event` or `die`
    private static Dictionary<string, Value> TriggerNames(Firing trigger)
    {
        var names = new Dictionary<string, Value>(StringComparer.Ordinal);
        var dot = trigger.Name.IndexOf('.');
        if (dot < 0)
            names[trigger.Name] = trigger.ToRecord();
        else
            names[trigger.Name[..dot]] = Value.Record(new Dictionary<string, Value>
            {
                [trigger.Name[(dot + 1)..]] = trigger.ToRecord(),
            });
        return names;
    }

    // An event's own data in messages: its fields, key and time
    private static Dictionary<string, Value> Names(IReadOnlyDictionary<string, Value> data, string? key, DateTimeOffset at)
    {
        var names = new Dictionary<string, Value>(data, StringComparer.Ordinal)
        {
            ["key"] = Value.String(key),
            ["time"] = Value.Time(at),
        };
        return names;
    }

    private bool TryEvaluate(string eventName, Func<Value> evaluate, out Value value)
    {
        try
        {
            value = evaluate();
            return true;
        }
        catch (EvaluationException e)
        {
            sink.RuntimeError(Plugin.Id, eventName, $"{e.Message} ({e.Position})");
            value = Value.Null;
            return false;
        }
    }

    private Value Window(WindowFunction function, TimeSpan duration, string eventName, DateTimeOffset anchor, string? key)
    {
        var occurrences = duration < TimeSpan.Zero
            ? store.History(Plugin.Id, eventName, key, anchor + duration, fromInclusive: true, anchor)
            : store.History(Plugin.Id, eventName, key, anchor, fromInclusive: false, anchor + duration);

        return function switch
        {
            WindowFunction.Within => Value.Bool(occurrences.Count > 0),
            WindowFunction.Count => Value.Number(occurrences.Count),
            WindowFunction.First => occurrences.Count > 0 ? occurrences[0].ToRecord() : Value.Null,
            _ => occurrences.Count > 0 ? occurrences[^1].ToRecord() : Value.Null
        };
    }

    // What expressions see: the given names, windows anchored at the event's time and key, the clock
    private sealed class Context(PluginEngine engine, DateTimeOffset anchor, string? key,
        IReadOnlyDictionary<string, Value> names) : IEvaluationContext
    {
        public Value Identifier(string name) => names.GetValueOrDefault(name) ?? Value.Null;

        public Value Window(WindowFunction function, TimeSpan duration, string eventName) =>
            engine.Window(function, duration, eventName, anchor, key);

        public DateTimeOffset Now => engine.Now;
    }
}
