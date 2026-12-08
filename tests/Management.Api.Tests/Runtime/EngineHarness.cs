using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Tests.Loading;

namespace Management.Api.Tests.Runtime;

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class RecordingSink : IEventSink
{
    public List<(EventDefinition Definition, Occurrence Occurrence, State? State, bool Opened)> Occurred { get; } = [];
    public List<(State State, bool Notify)> Ended { get; } = [];
    public List<string> Errors { get; } = [];

    void IEventSink.Occurred(EventDefinition definition, Occurrence occurrence, State? state, bool opened) =>
        Occurred.Add((definition, occurrence, state, opened));

    void IEventSink.Ended(EventDefinition? definition, State state, bool notify) => Ended.Add((state, notify));

    void IEventSink.RuntimeError(string plugin, string eventName, string message) => Errors.Add($"{eventName}: {message}");

    public IEnumerable<string> OpenedStates => Occurred.Where(o => o.Opened).Select(o => $"{o.Occurrence.Event}({o.Occurrence.Key})");
}

// Runs a plugin with a simulated clock and an in-memory store
internal sealed class EngineHarness
{
    public static readonly DateTimeOffset Start = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    public ManualTime Time { get; } = new(Start);
    public MemoryEventStore Store { get; }
    public RecordingSink Sink { get; } = new();
    public PluginEngine Engine { get; private set; }

    public EngineHarness(PluginDefinition plugin, MemoryEventStore? store = null)
    {
        Store = store ?? new MemoryEventStore();
        Engine = new PluginEngine(plugin, Store, Sink, Time, TimeZoneInfo.Utc);
    }

    public static PluginDefinition ShippedDocker()
    {
        var yaml = File.ReadAllText(Path.Combine(LoadingHelpers.RepositoryRoot(), "shipped-plugins", "docker.yaml"));
        return LoadingHelpers.Ok(PluginCompiler.Compile("docker", "docker.yaml", yaml, null, null, Notifications.BuiltinDefaults));
    }

    public static EngineHarness Docker() => new(ShippedDocker());

    // A plugin's new version, as after a reload: same store, new engine
    public void Reload(PluginDefinition plugin) => Engine = new PluginEngine(plugin, Store, Sink, Time, TimeZoneInfo.Utc);

    // A Docker event message as the docker source delivers it
    public Task Docker(string action, string container, int? exitCode = null, string? imageId = null,
        string? status = null, string? health = null) =>
        Engine.OutputAsync("docker", "event", DockerRaw(action, container, exitCode, imageId, status, health), Time.Now);

    public static Value DockerRaw(string action, string container, int? exitCode = null, string? imageId = null,
        string? status = null, string? health = null)
    {
        var attributes = new Dictionary<string, Value> { ["name"] = Value.String(container) };
        if (exitCode is { } code) attributes["exitCode"] = Value.String(code.ToString());
        if (imageId is not null) attributes["imageId"] = Value.String(imageId);
        if (status is not null) attributes["status"] = Value.String(status);
        if (health is not null) attributes["health"] = Value.String(health);

        return Value.Record(new Dictionary<string, Value>
        {
            ["Type"] = Value.String("container"),
            ["Action"] = Value.String(action),
            ["Actor"] = Value.Record(new Dictionary<string, Value>
            {
                ["ID"] = Value.String($"id-{container}"),
                ["Attributes"] = Value.Record(attributes),
            }),
        });
    }

    public Task Output(string source, string output, Value raw) => Engine.OutputAsync(source, output, raw, Time.Now);

    // Lets time pass and decides whatever became due
    public async Task Advance(TimeSpan by)
    {
        Time.Now += by;
        await Engine.RunDueChecksAsync();
    }

    public Task Advance(int seconds) => Advance(TimeSpan.FromSeconds(seconds));

    public State? Open(string eventName, string? key) => Store.OpenState(Engine.Plugin.Id, eventName, key);

    public IReadOnlyList<State> OpenStates => Store.OpenStates(Engine.Plugin.Id);

    public IEnumerable<Occurrence> Stored(string eventName) => Store.Occurrences.Where(o => o.Event == eventName);
}
