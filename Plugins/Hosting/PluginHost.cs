using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Sources;

namespace Management.Api.Plugins.Hosting;

public sealed record PluginStatus(
    string Id,
    bool Running,
    DateTimeOffset? LoadedAt,
    string? Description,
    IReadOnlyList<PluginError> Errors,
    IReadOnlyList<string> Sources,
    int Events,
    // Cron outputs ("source.output") with their next run; null = the schedule has no further run
    IReadOnlyDictionary<string, DateTimeOffset?> NextRuns);

// Runs the plugins (spec 1.2, 7.4): loads the folder and reloads changed plugins, feeds each plugin
// through its own queue (sources, due checks, reloads), keeps the built-in plugin for the API's own
// events, and passes everything that happens to the subscribers (notifications, live stream).
public sealed class PluginHost(
    IConfiguration configuration,
    IEventStore store,
    IDockerEvents docker,
    IEnumerable<IEventSubscriber> subscribers,
    TimeProvider time,
    ILogger<PluginHost> logger) : BackgroundService
{
    private readonly Dictionary<string, PluginRuntime> _plugins = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly IReadOnlyList<IEventSubscriber> _subscribers = subscribers.ToList();
    private readonly ILogger<PluginHost> _logger = logger;
    private IReadOnlyList<PluginError> _folderErrors = [];
    private string? _defaultsHash;
    private PluginRuntime? _system;
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;
    private CancellationToken _stopping;

    public string Root { get; } = configuration["Plugins:Path"] ?? "/plugins";

    public TimeZoneInfo Zone { get; } = configuration["TimeZone"] is { Length: > 0 } zone
        ? TimeZoneInfo.FindSystemTimeZoneById(zone)
        : TimeZoneInfo.Local;

    public bool DockerConnected { get; private set; }

    // Errors of the folder itself and of notifications.default.yaml
    public IReadOnlyList<PluginError> FolderErrors => _folderErrors;

    // Set once startup (load, first reload, orphaned states) is done
    public Task Started => _started.Task;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        try
        {
            await store.LoadAsync(time.GetUtcNow(), stoppingToken);

            var (defaults, _) = PluginDirectory.LoadDefaults(Root);
            _system = new PluginRuntime(PluginDirectory.SystemPluginId, stoppingToken, _logger);
            _system.Engine = new PluginEngine(SystemPlugin.Compile(defaults), store, new Sink(this, _system), time, Zone);

            // Plugins first, with their due checks queued before anything Docker sends (spec 7.4, and
            // so a stale "did it come back?" check is decided before the current state arrives)
            await ReloadAsync();
            await CloseStatesOfMissingPluginsAsync();
            StartWatcher();
            _started.TrySetResult();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Starting the plugins failed");
            _started.TrySetException(e);
            throw;
        }

        var dockerTask = docker.RunAsync(RouteDockerAsync, connected => DockerConnected = connected, stoppingToken);
        var lastPrune = time.GetUtcNow();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), time, stoppingToken);
                Tick();
                if (time.GetUtcNow() - lastPrune >= TimeSpan.FromHours(1))
                {
                    lastPrune = time.GetUtcNow();
                    foreach (var runtime in Runtimes())
                        runtime.Enqueue(() => runtime.Engine?.PruneAsync() ?? Task.CompletedTask);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        await dockerTask;
    }

    // A cron run that is this late (the API was busy or the clock jumped) is skipped, like runs missed
    // while the API was down (spec 3.4)
    public static readonly TimeSpan CronGrace = TimeSpan.FromMinutes(1);

    // Queues due checks for every plugin that has some, and the cron outputs whose time has come
    public void Tick()
    {
        var now = time.GetUtcNow();
        foreach (var runtime in Runtimes())
        {
            if (runtime.Engine is { } engine && store.DueChecks(engine.Plugin.Id, now).Count > 0)
                runtime.EnqueueOnce("due", () => runtime.Engine!.RunDueChecksAsync());

            foreach (var (run, scheduled) in runtime.DueCronRuns(now, Zone))
            {
                if (now - scheduled > CronGrace)
                {
                    _logger.LogWarning("Plugin {Plugin}: skipped {Source}.{Output} due at {Scheduled} (now {Now})",
                        runtime.Id, run.Source, run.Output, scheduled, now);
                    continue;
                }
                runtime.Enqueue(() => runtime.Engine?.OutputAsync(run.Source, run.Output, Value.Null, scheduled) ?? Task.CompletedTask);
            }
        }
    }

    // Reloads every plugin whose files (or the defaults file) changed, and drops removed ones
    public async Task ReloadAsync()
    {
        await _reloadLock.WaitAsync(_stopping);
        try
        {
            var defaultsPath = Path.Combine(Root, Notifications.DefaultsFileName);
            var defaultsHash = File.Exists(defaultsPath) ? Hash(await File.ReadAllTextAsync(defaultsPath, _stopping)) : "";
            var defaultsChanged = defaultsHash != _defaultsHash;
            _defaultsHash = defaultsHash;

            var (defaults, defaultErrors) = PluginDirectory.LoadDefaults(Root);
            var (files, scanErrors) = PluginDirectory.Scan(Root);
            _folderErrors = [.. scanErrors, .. defaultErrors];
            foreach (var error in _folderErrors)
                _logger.LogWarning("Plugin folder: {Error}", error);
            if (defaultErrors.Count > 0)
                ReportLoadFailed(Notifications.DefaultsFileName, defaultErrors);
            else
                SystemOutput("loaded", Notifications.DefaultsFileName, null, null);

            foreach (var file in files)
            {
                var content = await File.ReadAllTextAsync(file.YamlPath, _stopping)
                              + "\0" + (file.EnvPath is null ? "" : await File.ReadAllTextAsync(file.EnvPath, _stopping));
                var hash = Hash(content);

                PluginRuntime runtime;
                lock (_plugins)
                {
                    if (!_plugins.TryGetValue(file.Id, out runtime!))
                        _plugins[file.Id] = runtime = new PluginRuntime(file.Id, _stopping, _logger);
                }
                if (runtime.ContentHash == hash && !defaultsChanged)
                    continue;
                runtime.ContentHash = hash;

                var result = PluginDirectory.Load(Root, file, defaults);
                runtime.Errors = result.Errors;
                if (result.Plugin is not { } plugin)
                {
                    foreach (var error in result.Errors)
                        _logger.LogWarning("Plugin {Plugin}: {Error}", file.Id, error);
                    ReportLoadFailed(file.Id, result.Errors);
                    continue;
                }

                _logger.LogInformation("Plugin {Plugin} loaded ({Events} events)", file.Id, plugin.Events.Count);
                // Routing uses the definition right away; the engine is created in queue order, before
                // anything routed from now on is processed
                runtime.Definition = plugin;
                runtime.SetCronRuns(plugin, time.GetUtcNow(), Zone);
                runtime.Enqueue(async () =>
                {
                    var engine = new PluginEngine(plugin, store, new Sink(this, runtime), time, Zone);
                    runtime.Engine = engine;
                    runtime.LoadedAt = time.GetUtcNow();
                    await engine.CloseOrphanedStatesAsync();
                    await engine.RunDueChecksAsync();
                    foreach (var source in plugin.Sources.Values.Where(s => s.Type == "plugin"))
                        foreach (var output in source.Outputs.Keys)
                            await engine.OutputAsync(source.Name, output, Value.Null, time.GetUtcNow());
                });
                SystemOutput("loaded", file.Id, null, null);
            }

            // Plugins whose files are gone
            List<PluginRuntime> removed;
            lock (_plugins)
            {
                removed = _plugins.Values.Where(r => files.All(f => f.Id != r.Id)).ToList();
                foreach (var runtime in removed)
                    _plugins.Remove(runtime.Id);
            }
            foreach (var runtime in removed)
            {
                _logger.LogInformation("Plugin {Plugin} removed", runtime.Id);
                await runtime.RunAsync(() => CloseStatesAsync(runtime.Id, "plugin removed"));
                runtime.Stop();
                SystemOutput("loaded", runtime.Id, null, null); // nothing left to fail
            }
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    // The loaded definition of a plugin (the last version that loaded), or null
    public PluginDefinition? Definition(string plugin)
    {
        lock (_plugins)
            return _plugins.GetValueOrDefault(plugin)?.Definition;
    }

    // A webhook request for a plugin's output: queued on the plugin's queue. False if there is no such
    // plugin, source or output.
    public bool Deliver(string plugin, string sourceName, string outputName, Value raw, DateTimeOffset at)
    {
        PluginRuntime? runtime;
        lock (_plugins)
            runtime = _plugins.GetValueOrDefault(plugin);
        if (runtime?.Definition?.Sources.GetValueOrDefault(sourceName) is not { } source || !source.Outputs.ContainsKey(outputName))
            return false;
        runtime.Enqueue(() => runtime.Engine?.OutputAsync(sourceName, outputName, raw, at) ?? Task.CompletedTask);
        return true;
    }

    // Ends an open state by hand (POST /api/states/{id}/end): on the plugin's queue, recorded as
    // "manual", without a push. Null if there is no such open state.
    public async Task<State?> EndStateAsync(long id)
    {
        if (store.State(id) is not { IsOpen: true } state)
            return null;

        PluginRuntime? runtime;
        lock (_plugins)
            runtime = _plugins.GetValueOrDefault(state.Plugin);
        runtime ??= state.Plugin == PluginDirectory.SystemPluginId ? _system : null;

        async Task End()
        {
            if (!state.IsOpen)
                return;
            state.EndedAt = time.GetUtcNow();
            state.EndReason = "manual";
            state.EndMessage = $"{state.Event} was ended by hand";
            await store.UpdateStateAsync(state);
            var definition = runtime?.Definition?.Event(state.Event);
            foreach (var subscriber in _subscribers)
                subscriber.Ended(definition, state, notify: false);
        }

        if (runtime is null)
            await End();
        else
            await runtime.RunAsync(End);
        return state;
    }

    // Waits until every queue has processed what's in it now (tests, and reloads that want to report a result)
    public async Task WhenIdleAsync()
    {
        await Task.WhenAll(Runtimes().Select(r => r.IdleAsync()));
    }

    public IReadOnlyList<PluginStatus> Status()
    {
        lock (_plugins)
        {
            return _plugins.Values.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => new PluginStatus(
                r.Id,
                r.Engine is not null,
                r.LoadedAt,
                r.Engine?.Plugin.Description,
                r.Errors,
                r.Engine?.Plugin.Sources.Values.Select(s => $"{s.Name} ({s.Type})").ToList() ?? [],
                r.Engine?.Plugin.Events.Count ?? 0,
                r.CronRunsSnapshot())).ToList();
        }
    }

    // Routes a Docker message to every docker source whose include/exclude matches the container
    private Task RouteDockerAsync(DockerMessage message)
    {
        foreach (var runtime in Runtimes())
        {
            if (runtime.Definition is not { } plugin)
                continue;
            foreach (var source in plugin.Sources.Values.Where(s => s.Type == "docker" && Matches(s, message.Container)))
            {
                var output = source.Outputs.Keys.Single();
                runtime.Enqueue(() => runtime.Engine?.OutputAsync(source.Name, output, message.Raw, message.Time) ?? Task.CompletedTask);
            }
        }
        return Task.CompletedTask;
    }

    // include: only these names (all when missing); exclude: applied after include; * is a wildcard
    public static bool Matches(SourceDefinition source, string container)
    {
        static bool Any(SettingValue? setting, string name) =>
            setting?.Items?.Any(pattern => Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$")) ?? false;

        var include = source.Settings.GetValueOrDefault("include");
        return (include is null || Any(include, container)) && !Any(source.Settings.GetValueOrDefault("exclude"), container);
    }

    private void ReportLoadFailed(string plugin, IReadOnlyList<PluginError> errors)
    {
        var first = errors.FirstOrDefault();
        var message = first is null ? "unknown error"
            : $"{first.File}:{first.Line}:{first.Column}: {first.Message}" + (errors.Count > 1 ? $" (and {errors.Count - 1} more)" : "");
        SystemOutput("load_failed", plugin, null, message);
    }

    private void SystemOutput(string output, string plugin, string? failedEvent, string? message)
    {
        if (_system is null)
            return;
        var raw = Value.Record(new Dictionary<string, Value>
        {
            ["plugin"] = Value.String(plugin),
            ["failed_event"] = Value.String(failedEvent),
            ["reason"] = Value.String(message),
        });
        var at = time.GetUtcNow();
        _system.Enqueue(() => _system.Engine!.OutputAsync("system", output, raw, at));
    }

    // Open states of plugins that don't exist any more (their files were deleted while the API was down)
    private async Task CloseStatesOfMissingPluginsAsync()
    {
        HashSet<string> known;
        lock (_plugins)
            known = [.. _plugins.Keys, PluginDirectory.SystemPluginId];
        foreach (var plugin in store.AllOpenStates().Select(s => s.Plugin).Distinct().Where(p => !known.Contains(p)).ToList())
            await CloseStatesAsync(plugin, "plugin removed");
    }

    private async Task CloseStatesAsync(string plugin, string reason)
    {
        foreach (var state in store.OpenStates(plugin))
        {
            state.EndedAt = time.GetUtcNow();
            state.EndReason = "removed";
            state.EndMessage = $"{state.Event} ended: {reason}";
            await store.UpdateStateAsync(state);
            foreach (var subscriber in _subscribers)
                subscriber.Ended(null, state, notify: false);
        }
    }

    private void StartWatcher()
    {
        if (!Directory.Exists(Root))
        {
            _logger.LogWarning("The plugin folder {Root} doesn't exist; no plugins are loaded", Root);
            return;
        }

        _debounce = new Timer(_ => _ = ReloadSafelyAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(Root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        FileSystemEventHandler changed = (_, _) => _debounce.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        _watcher.Changed += changed;
        _watcher.Created += changed;
        _watcher.Deleted += changed;
        _watcher.Renamed += (_, _) => _debounce.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        _watcher.EnableRaisingEvents = true;
    }

    private async Task ReloadSafelyAsync()
    {
        try
        {
            await ReloadAsync();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogError(e, "Reloading plugins failed");
        }
    }

    private List<PluginRuntime> Runtimes()
    {
        lock (_plugins)
            return [.. _plugins.Values, .. _system is null ? Array.Empty<PluginRuntime>() : [_system]];
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public override void Dispose()
    {
        _watcher?.Dispose();
        _debounce?.Dispose();
        base.Dispose();
    }

    // Passes an engine's events to the subscribers; runtime errors become events of the built-in plugin
    private sealed class Sink(PluginHost host, PluginRuntime runtime) : IEventSink
    {
        public void Occurred(EventDefinition definition, Occurrence occurrence, State? state, bool opened)
        {
            foreach (var subscriber in host._subscribers)
                subscriber.Occurred(definition, occurrence, state, opened);
        }

        public void Ended(EventDefinition? definition, State state, bool notify)
        {
            foreach (var subscriber in host._subscribers)
                subscriber.Ended(definition, state, notify);
        }

        public void RuntimeError(string plugin, string eventName, string message)
        {
            host._logger.LogWarning("Plugin {Plugin}, event {Event}: {Message}", plugin, eventName, message);
            if (runtime != host._system) // the built-in plugin's own errors would loop
                host.SystemOutput("runtime_error", plugin, eventName, message);
        }
    }

    private sealed class CronRun(string source, string output, CronSchedule schedule)
    {
        public string Source { get; } = source;
        public string Output { get; } = output;
        public CronSchedule Schedule { get; } = schedule;
        public DateTimeOffset? Next { get; set; }
    }

    // One plugin's queue: everything for a plugin runs here, one item at a time
    private sealed class PluginRuntime
    {
        private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource _stop;
        private readonly HashSet<string> _pending = [];

        public PluginRuntime(string id, CancellationToken stopping, ILogger logger)
        {
            Id = id;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var work in _queue.Reader.ReadAllAsync(_stop.Token))
                    {
                        try
                        {
                            await work();
                        }
                        catch (Exception e) when (e is not OperationCanceledException)
                        {
                            logger.LogError(e, "Plugin {Plugin} failed while processing", Id);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        public string Id { get; }
        public string? ContentHash { get; set; }
        public PluginEngine? Engine { get; set; }
        public PluginDefinition? Definition { get; set; }
        public DateTimeOffset? LoadedAt { get; set; }
        public IReadOnlyList<PluginError> Errors { get; set; } = [];

        // Cron outputs with their next run; kept across reloads while the schedule stays the same
        private List<CronRun> _cronRuns = [];

        public void SetCronRuns(PluginDefinition plugin, DateTimeOffset now, TimeZoneInfo zone)
        {
            lock (_pending)
            {
                var previous = _cronRuns.ToDictionary(r => (r.Source, r.Output, r.Schedule.Text));
                _cronRuns = plugin.Sources.Values.Where(s => s.Type == "cron")
                    .SelectMany(s => s.Outputs.Values)
                    .Select(o => CronSchedule.Parse(o.Settings["cron"].Text!, out _) is { } schedule
                        ? previous.GetValueOrDefault((o.Source, o.Name, schedule.Text))
                          ?? new CronRun(o.Source, o.Name, schedule) { Next = schedule.Next(now, zone) }
                        : null)
                    .OfType<CronRun>()
                    .ToList();
            }
        }

        // Runs whose time has come, each with its scheduled time; their next run is counted from now, so
        // runs that were missed in between are skipped
        public List<(CronRun Run, DateTimeOffset Scheduled)> DueCronRuns(DateTimeOffset now, TimeZoneInfo zone)
        {
            var due = new List<(CronRun, DateTimeOffset)>();
            lock (_pending)
                foreach (var run in _cronRuns)
                    if (run.Next is { } next && next <= now)
                    {
                        due.Add((run, next));
                        run.Next = run.Schedule.Next(now, zone);
                    }
            return due;
        }

        public Dictionary<string, DateTimeOffset?> CronRunsSnapshot()
        {
            lock (_pending)
                return _cronRuns.ToDictionary(r => $"{r.Source}.{r.Output}", r => r.Next);
        }

        public void Enqueue(Func<Task> work) => _queue.Writer.TryWrite(work);

        // Queues work and waits until it has run
        public Task RunAsync(Func<Task> work)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(async () =>
            {
                try
                {
                    await work();
                    done.TrySetResult();
                }
                catch (Exception e)
                {
                    done.TrySetException(e);
                }
            });
            return done.Task;
        }

        // Queues work only if the same kind isn't already waiting (due checks every second)
        public void EnqueueOnce(string kind, Func<Task> work)
        {
            lock (_pending)
                if (!_pending.Add(kind))
                    return;
            Enqueue(async () =>
            {
                lock (_pending)
                    _pending.Remove(kind);
                await work();
            });
        }

        public Task IdleAsync()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_queue.Writer.TryWrite(() =>
                {
                    done.TrySetResult();
                    return Task.CompletedTask;
                }))
                done.TrySetResult();
            return done.Task;
        }

        public void Stop()
        {
            _queue.Writer.TryComplete();
            _stop.Cancel();
        }
    }
}
