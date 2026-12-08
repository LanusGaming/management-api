using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Sources;
using Management.Api.Tests.Loading;
using Management.Api.Tests.Runtime;

namespace Management.Api.Tests.Hosting;

public sealed class PluginHostTests : IAsyncLifetime
{
    private const string Seen = """
        sources:
          docker:
            type: docker
            include: ["jelly*", "vault"]
            exclude: ["jellyseerr"]
            emits:
              event:
                key: container
                data:
                  container: event.Actor.Attributes.name
                  action: event.Action
        events:
          seen: |
            info on docker.event -> *
            message "{{ key }} {{ action }}"
          flag: |
            warning on docker.event if docker.event.action == "flag"
            message "flagged"
            end on docker.event if docker.event.action == "clear"
          bad: |
            info on docker.event if docker.event.action == "(" && matches(docker.event.action, docker.event.action)
            message "never"
        """;

    private readonly List<HostHarness> _hosts = [];

    private HostHarness NewHost(MemoryEventStore? store = null, ManualTime? time = null, string? root = null)
    {
        var host = new HostHarness(store, time, root);
        _hosts.Add(host);
        return host;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
        foreach (var root in _hosts.Select(h => h.Root).Distinct())
            Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Routes_docker_messages_by_include_and_exclude()
    {
        var h = NewHost();
        h.Write("test.yaml", Seen);
        await h.StartAsync();

        foreach (var container in new[] { "jellyfin", "jellyseerr", "vault", "immich" })
            await h.DockerAsync("start", container);

        Assert.Equal(["jellyfin start", "vault start"], h.Stored("test", "seen").Select(o => o.Message));
        Assert.True(h.Host.DockerConnected);
    }

    [Fact]
    public async Task Due_checks_are_decided_before_the_docker_state_after_a_restart()
    {
        var docker = File.ReadAllText(Path.Combine(LoadingHelpers.RepositoryRoot(), "shipped-plugins", "docker.yaml"));
        var first = NewHost();
        first.Write("docker.yaml", docker);
        await first.StartAsync();
        await first.DockerAsync("die", "jellyfin", exitCode: 1);
        await first.StopAsync();

        // The API was down for 5 minutes; the container came back meanwhile
        first.Time.Now += TimeSpan.FromMinutes(5);
        var second = NewHost(first.Store, first.Time, first.Root);
        second.Docker.OnConnect.Add(new DockerMessage("jellyfin",
            EngineHarness.DockerRaw("state", "jellyfin", status: "running", health: "none"), first.Time.Now));
        await second.StartAsync();
        await second.Docker.Ready;
        await second.Host.WhenIdleAsync();

        var down = Assert.Single(second.Store.States, s => s.Event == "down");
        Assert.False(down.IsOpen); // decided from the old check, then ended by the current state
    }

    [Fact]
    public async Task A_broken_plugin_keeps_its_last_version_and_is_reported()
    {
        var h = NewHost();
        h.Write("test.yaml", Seen);
        await h.StartAsync();

        h.Write("test.yaml", Seen.Replace("on docker.event -> *", "on docker.evnt -> *"));
        await h.ReloadAsync();

        var failed = Assert.Single(h.Store.OpenStates(PluginDirectory.SystemPluginId));
        Assert.Equal(("load_failed", "test"), (failed.Event, failed.Key));
        Assert.Contains("test.yaml:", failed.Message);
        Assert.NotEmpty(Assert.Single(h.Host.Status()).Errors);

        await h.DockerAsync("start", "jellyfin");
        Assert.Single(h.Stored("test", "seen")); // the old version still runs

        h.Write("test.yaml", Seen);
        await h.ReloadAsync();
        Assert.Empty(h.Store.OpenStates(PluginDirectory.SystemPluginId));
        Assert.Equal("plugin test loads again", failed.EndMessage);
    }

    [Fact]
    public async Task A_removed_plugin_closes_its_states_quietly()
    {
        var h = NewHost();
        h.Write("test.yaml", Seen);
        await h.StartAsync();
        await h.DockerAsync("flag", "vault");
        var state = Assert.Single(h.Store.OpenStates("test"));

        File.Delete(Path.Combine(h.Root, "test.yaml"));
        await h.ReloadAsync();

        Assert.False(state.IsOpen);
        Assert.Equal("removed", state.EndReason);
        Assert.Contains(h.Subscriber.Ended, e => e.State == state && !e.Notify);
        Assert.Empty(h.Host.Status());
    }

    [Fact]
    public async Task Runtime_errors_become_events_of_the_built_in_plugin()
    {
        var h = NewHost();
        h.Write("test.yaml", Seen);
        await h.StartAsync();

        await h.DockerAsync("(", "vault");

        var error = Assert.Single(h.Stored(PluginDirectory.SystemPluginId, "runtime_error"));
        Assert.Equal("test", error.Key);
        Assert.StartsWith("plugin test, event bad: matches():", error.Message);
    }

    [Fact]
    public async Task Loaded_fires_and_new_files_are_picked_up_by_the_watcher()
    {
        var h = NewHost();
        await h.StartAsync();
        Assert.Empty(h.Host.Status());

        h.Write("hello/plugin.yaml", """
            sources:
              plugin:
                type: plugin
                emits:
                  loaded: {}
            events:
              hello: |
                info on plugin.loaded
                message "hello"
            """);

        for (var i = 0; i < 50 && h.Host.Status().FirstOrDefault() is not { Running: true }; i++)
            await Task.Delay(200);
        await h.Host.WhenIdleAsync();

        Assert.True(Assert.Single(h.Host.Status()).Running);
        Assert.Equal("hello", Assert.Single(h.Stored("hello", "hello")).Message);
    }

    [Fact]
    public async Task Webhooks_are_delivered_to_their_output()
    {
        var h = NewHost();
        h.Write("hooks.yaml", """
            sources:
              backup:
                type: webhook
                token: secret
                emits:
                  done:
                    data:
                      result: request.body.result
            events:
              backup_done: |
                info on backup.done -> *
                message "backup {{ result }}"
            """);
        await h.StartAsync();

        var raw = Management.Api.Plugins.Language.Value.Record(new Dictionary<string, Management.Api.Plugins.Language.Value>
        {
            ["body"] = Management.Api.Plugins.Language.Value.FromJson(System.Text.Json.JsonDocument.Parse("""{"result":"ok"}""").RootElement),
        });
        Assert.True(h.Host.Deliver("hooks", "backup", "done", raw, h.Time.Now));
        Assert.False(h.Host.Deliver("hooks", "backup", "nope", raw, h.Time.Now));
        Assert.False(h.Host.Deliver("missing", "backup", "done", raw, h.Time.Now));
        await h.Host.WhenIdleAsync();

        Assert.Equal("backup ok", Assert.Single(h.Stored("hooks", "backup_done")).Message);
    }

    [Fact]
    public void Include_and_exclude_support_wildcards()
    {
        var source = new SourceDefinition
        {
            Name = "docker",
            Type = "docker",
            Settings = new Dictionary<string, SettingValue>
            {
                ["include"] = new(null, ["immich*", "vault"], default),
                ["exclude"] = new(null, ["immich_postgres"], default),
            },
            Outputs = new Dictionary<string, OutputDefinition>(),
        };

        Assert.True(PluginHost.Matches(source, "immich_server"));
        Assert.True(PluginHost.Matches(source, "vault"));
        Assert.False(PluginHost.Matches(source, "immich_postgres"));
        Assert.False(PluginHost.Matches(source, "vaultwarden"));
    }
}
