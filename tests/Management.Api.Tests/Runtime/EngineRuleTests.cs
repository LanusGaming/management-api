using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using static Management.Api.Tests.Loading.LoadingHelpers;

namespace Management.Api.Tests.Runtime;

// The evaluation and time rules of spec 4.3, 4.5, 5.6, 5.7 and 7.4
public class EngineRuleTests
{
    // A keyless source: everything shares one key (null)
    private const string Keyless = """
        sources:
          plugin:
            type: plugin
            emits:
              loaded: {}
          docker:
            type: docker
            emits:
              event:
                data:
                  action: event.Action
        """;

    private static EngineHarness Harness(string events) => new(Ok(Compile(Keyless + "\n" + events)));

    private static Value Action(string action) => Value.Record(new Dictionary<string, Value>
    {
        ["Action"] = Value.String(action),
    });

    private const string Backups = """
        events:
          backup_done: on docker.event if docker.event.action == "backup"
          backup_missing: |
            warning on backup_done, plugin.loaded if !within(26h, backup_done)
            message "No backup has finished in 26 h"
            end on backup_done
        """;

    [Fact]
    public async Task An_expected_event_that_stops_coming_opens_a_state()
    {
        var h = Harness(Backups);
        await h.Output("plugin", "loaded", Value.Null);
        await h.Advance(TimeSpan.FromHours(1));
        await h.Output("docker", "event", Action("backup"));

        await h.Advance(TimeSpan.FromHours(25.5)); // the check from `loaded` sees the backup
        Assert.Empty(h.OpenStates);

        await h.Advance(TimeSpan.FromHours(1)); // 26 h after the backup: nothing since
        var missing = h.Open("backup_missing", null);
        Assert.Equal("No backup has finished in 26 h", missing!.Message);

        // The next backup ends the state (ends come first) and starts the next 26 h
        await h.Advance(TimeSpan.FromHours(3));
        await h.Output("docker", "event", Action("backup"));
        Assert.Null(h.Open("backup_missing", null));
        Assert.Equal(0, missing.Repeats);
        Assert.Single(h.Store.Checks);
    }

    [Fact]
    public async Task Without_any_backup_loaded_still_checks()
    {
        var h = Harness(Backups);
        await h.Output("plugin", "loaded", Value.Null);

        await h.Advance(TimeSpan.FromHours(26));

        Assert.NotNull(h.Open("backup_missing", null));
    }

    [Fact]
    public async Task Ends_come_before_opens_of_the_same_trigger()
    {
        var h = Harness("""
            events:
              session: |
                info on docker.event if docker.event.action == "login"
                message "session"
                end on docker.event if docker.event.action == "login"
            """);

        await h.Output("docker", "event", Action("login"));
        await h.Advance(10);
        await h.Output("docker", "event", Action("login"));

        var states = h.Store.States.OrderBy(s => s.Id).ToList();
        Assert.Equal(2, states.Count);
        Assert.False(states[0].IsOpen);
        Assert.True(states[1].IsOpen);
        Assert.Equal(0, states[0].Repeats);
    }

    [Fact]
    public async Task A_late_check_only_sees_its_own_window()
    {
        var h = Harness("""
            events:
              start: on docker.event if docker.event.action == "start"
              stop: on docker.event if docker.event.action == "stop"
              not_restarted: |
                warning on stop if !within(60s, start)
                message "not restarted"
            """);

        await h.Output("docker", "event", Action("stop"));
        h.Time.Now += TimeSpan.FromSeconds(90);
        await h.Output("docker", "event", Action("start")); // after the window
        await h.Advance(TimeSpan.FromMinutes(10));           // the check runs late

        Assert.Single(h.Stored("not_restarted"));
    }

    [Fact]
    public async Task Pending_checks_survive_a_restart_but_not_a_change()
    {
        var plugin = EngineHarness.ShippedDocker();
        var h = new EngineHarness(plugin);
        await h.Docker("die", "jellyfin", exitCode: 1);

        // Restart: a new engine on the same store still decides the check
        h.Reload(plugin);
        await h.Advance(61);
        Assert.NotNull(h.Open("down", "jellyfin"));

        // A changed `down` drops checks made by the old definition
        await h.Docker("die", "vault", exitCode: 1);
        await h.Advance(10); // unexpected_die decided: now the `down` check exists
        var yaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "shipped-plugins", "docker.yaml"))
            .Replace("if !within(60s, start)", "if !within(90s, start)");
        h.Reload(Ok(PluginCompiler.Compile("docker", "docker.yaml", yaml, null, null, Notifications.BuiltinDefaults)));
        await h.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(h.Open("down", "vault"));
        Assert.DoesNotContain(h.Store.Checks, c => c.Event == "down");
    }

    [Fact]
    public async Task States_of_removed_events_close_quietly()
    {
        var h = EngineHarness.Docker();
        await h.Docker("health_status: unhealthy", "jellyfin");
        var state = h.Open("unhealthy_container", "jellyfin")!;

        var yaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "shipped-plugins", "docker.yaml"));
        var withoutHealth = yaml[..yaml.IndexOf("  unhealthy_container:", StringComparison.Ordinal)];
        h.Reload(Ok(PluginCompiler.Compile("docker", "docker.yaml", withoutHealth, null, null, Notifications.BuiltinDefaults)));
        await h.Engine.CloseOrphanedStatesAsync();

        Assert.False(state.IsOpen);
        Assert.Equal("removed", state.EndReason);
        Assert.Contains(h.Sink.Ended, e => e.State == state && !e.Notify);
    }

    [Fact]
    public async Task Building_blocks_are_pruned_after_their_window()
    {
        var h = EngineHarness.Docker();
        await h.Docker("kill", "jellyfin");
        await h.Docker("die", "vault", exitCode: 1);
        await h.Advance(10); // unexpected_die is decided 10 s after the die

        h.Time.Now += TimeSpan.FromMinutes(30) + TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1);
        await h.Engine.PruneAsync();

        Assert.Empty(h.Stored("kill"));                // 30 s window + 1 h
        Assert.Empty(h.Stored("unexpected_die"));      // 10 min window + 1 h
        Assert.Single(h.Stored("crashed"));            // has a severity: kept
    }

    [Fact]
    public async Task Windows_look_only_at_the_same_key_unless_the_trigger_has_none()
    {
        var h = new EngineHarness(Ok(WithEvents("""
            events:
              ping: on docker.event if docker.event.action == "ping"
              busy: |
                info on docker.event if docker.event.action == "check" && count(-1m, ping) >= 2
                message "busy"
            """)));

        Value Event(string action, string name) => Value.Record(new Dictionary<string, Value>
        {
            ["Action"] = Value.String(action),
            ["Actor"] = Value.Record(new Dictionary<string, Value>
            {
                ["Attributes"] = Value.Record(new Dictionary<string, Value> { ["name"] = Value.String(name) }),
            }),
        });

        await h.Output("docker", "event", Event("ping", "a"));
        await h.Output("docker", "event", Event("ping", "b"));
        await h.Output("docker", "event", Event("check", "a"));
        Assert.Empty(h.Stored("busy"));

        await h.Output("docker", "event", Event("ping", "a"));
        await h.Output("docker", "event", Event("check", "a"));
        Assert.Single(h.Stored("busy"));
    }
}
