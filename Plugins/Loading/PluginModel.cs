using Management.Api.Plugins.Language;

namespace Management.Api.Plugins.Loading;

public enum Severity { Debug, Info, Warning, Critical }

// A mistake in a plugin's files, with the file and the position in it
public sealed record PluginError(string File, int Line, int Column, string Message)
{
    public override string ToString() => $"{File}:{Line}:{Column}: {Message}";
}

public sealed record PluginLoadResult(string Id, PluginDefinition? Plugin, IReadOnlyList<PluginError> Errors)
{
    public bool Ok => Plugin is not null;
}

// A plugin after loading and checking: everything the runtime needs, nothing left to resolve
public sealed class PluginDefinition
{
    public required string Id { get; init; }
    public string? Description { get; init; }
    public required IReadOnlyDictionary<string, SourceDefinition> Sources { get; init; }

    // In file order; evaluation follows this order (spec 5.7)
    public required IReadOnlyList<EventDefinition> Events { get; init; }

    public EventDefinition? Event(string name) => Events.FirstOrDefault(e => e.Name == name);
}

public sealed record SettingValue(string? Text, IReadOnlyList<string>? Items, TextPosition Position);

public sealed class SourceDefinition
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required IReadOnlyDictionary<string, SettingValue> Settings { get; init; }
    public required IReadOnlyDictionary<string, OutputDefinition> Outputs { get; init; }
}

public sealed class OutputDefinition
{
    public required string Source { get; init; }
    public required string Name { get; init; }
    public string FullName => $"{Source}.{Name}";

    // Expression over the data fields whose value becomes the key; null = no key
    public Expr? Key { get; init; }

    // Type-specific output settings (e.g. a cron output's schedule)
    public IReadOnlyDictionary<string, SettingValue> Settings { get; init; } = new Dictionary<string, SettingValue>();

    // Field name → expression over the raw input, in file order
    public required IReadOnlyList<(string Name, Expr Value)> Data { get; init; }

    // Record type: the data fields plus key and time
    public required StaticType Type { get; init; }
}

// A trigger of an event: a source output (Source set) or another event of the plugin
public sealed record Trigger(string? Source, string Name)
{
    public bool IsOutput => Source is not null;
    public override string ToString() => Source is null ? Name : $"{Source}.{Name}";
}

public sealed record DataPlan(bool PassThrough, IReadOnlyList<(string Name, Expr Value)> Fields);

public sealed class EndDefinition
{
    public required IReadOnlyList<Trigger> Triggers { get; init; }
    public Expr? Condition { get; init; }

    // Decided this long after the end trigger (longest future window in condition and message)
    public TimeSpan Delay { get; init; }
    public Template? Message { get; init; }
}

public sealed class EventDefinition
{
    public required string Name { get; init; }
    public Severity? Severity { get; init; }
    public required IReadOnlyList<Trigger> Triggers { get; init; }
    public Expr? Condition { get; init; }

    // Decided this long after the trigger (longest future window in condition, data and message)
    public TimeSpan Delay { get; init; }
    public required DataPlan Data { get; init; }
    public Template? Message { get; init; }
    public EndDefinition? End { get; init; }

    // Record type of an occurrence: declared data plus key and time
    public required StaticType Type { get; init; }

    // The longest window naming this event anywhere in the plugin; zero = no window refers to it
    public TimeSpan LongestWindow { get; init; }

    // Notification settings after merging defaults and overrides; null if the event never notifies
    public NotificationSettings? Notifications { get; init; }

    // Changes whenever the event's definition changes (pending checks of changed events are dropped on reload)
    public required string Hash { get; init; }

    public bool IsState => End is not null;

    // Events without severity are only kept as long as a window still needs them (spec 4.5)
    public bool KeptForever => Severity is not null;
}
