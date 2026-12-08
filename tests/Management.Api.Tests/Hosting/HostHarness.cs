using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Sources;
using Management.Api.Tests.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Management.Api.Tests.Hosting;

// Docker as the host sees it: messages are delivered straight to the host's handler
internal sealed class FakeDocker : IDockerEvents
{
    private readonly TaskCompletionSource<Func<DockerMessage, Task>> _handler = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Sent right after "connecting", like the real stream's state messages
    public List<DockerMessage> OnConnect { get; } = [];

    public async Task RunAsync(Func<DockerMessage, Task> onMessage, Action<bool> onConnection, CancellationToken cancellationToken)
    {
        onConnection(true);
        foreach (var message in OnConnect)
            await onMessage(message);
        _handler.TrySetResult(onMessage);
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task DeliverAsync(DockerMessage message) => await (await _handler.Task)(message);

    // Completes once the "connect" messages have been delivered
    public Task Ready => _handler.Task;
}

internal sealed class RecordingSubscriber : IEventSubscriber
{
    public List<Occurrence> Occurrences { get; } = [];
    public List<(State State, bool Notify)> Ended { get; } = [];

    void IEventSubscriber.Occurred(EventDefinition definition, Occurrence occurrence, State? state, bool opened)
    {
        lock (this)
            Occurrences.Add(occurrence);
    }

    void IEventSubscriber.Ended(EventDefinition? definition, State state, bool notify)
    {
        lock (this)
            Ended.Add((state, notify));
    }
}

internal sealed class HostHarness : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();

    public HostHarness(MemoryEventStore? store = null, ManualTime? time = null, string? root = null)
    {
        Root = root ?? Directory.CreateTempSubdirectory("plugin-host-").FullName;
        Store = store ?? new MemoryEventStore();
        Time = time ?? new ManualTime(EngineHarness.Start);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Plugins:Path"] = Root, ["TimeZone"] = "UTC" })
            .Build();
        Host = new PluginHost(configuration, Store, Docker, [Subscriber], Time, NullLogger<PluginHost>.Instance);
    }

    public string Root { get; }
    public MemoryEventStore Store { get; }
    public ManualTime Time { get; }
    public FakeDocker Docker { get; } = new();
    public RecordingSubscriber Subscriber { get; } = new();
    public PluginHost Host { get; }

    public async Task StartAsync()
    {
        await Host.StartAsync(_stop.Token);
        await Host.Started;
        await Host.WhenIdleAsync();
    }

    public void Write(string relativePath, string content)
    {
        var path = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public async Task ReloadAsync()
    {
        await Host.ReloadAsync();
        await Host.WhenIdleAsync();
        await Host.WhenIdleAsync(); // work the reload queued on other queues (the built-in plugin)
    }

    public async Task DockerAsync(string action, string container, int? exitCode = null, string? status = null)
    {
        await Docker.DeliverAsync(new DockerMessage(container,
            EngineHarness.DockerRaw(action, container, exitCode, status: status), Time.Now));
        await Host.WhenIdleAsync();
        await Host.WhenIdleAsync();
    }

    public async Task AdvanceAsync(TimeSpan by)
    {
        Time.Now += by;
        Host.Tick();
        await Host.WhenIdleAsync();
        await Host.WhenIdleAsync();
    }

    public IEnumerable<Occurrence> Stored(string plugin, string eventName) =>
        Store.Occurrences.Where(o => o.Plugin == plugin && o.Event == eventName);

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await Host.StopAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Host.Dispose();
    }

    public void DeleteFolder() => Directory.Delete(Root, recursive: true);
}
