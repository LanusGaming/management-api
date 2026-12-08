using Management.Api.Plugins.Language;
using Management.Api.Plugins.Loading;
using Management.Api.Tests.Language;
using static Management.Api.Tests.Loading.LoadingHelpers;

namespace Management.Api.Tests.Loading;

public class PluginCompilerTests
{
    [Fact]
    public void The_shipped_docker_plugin_loads()
    {
        var yaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "shipped-plugins", "docker.yaml"));
        var plugin = Ok(PluginCompiler.Compile("docker", "docker.yaml", yaml, null, null, Notifications.BuiltinDefaults));

        Assert.Equal(
            ["kill", "die", "start", "running", "oom", "create", "destroy", "unhealthy", "healthy", "unexpected_die",
             "crashed", "crash_loop", "down", "out_of_memory", "updated", "unhealthy_container"],
            plugin.Events.Select(e => e.Name));

        var down = plugin.Event("down")!;
        Assert.Equal(Severity.Critical, down.Severity);
        Assert.True(down.IsState);
        Assert.Equal(TimeSpan.FromSeconds(60), down.Delay);

        var crashed = plugin.Event("crashed")!;
        Assert.Equal(TimeSpan.FromMinutes(2), crashed.End!.Delay);
        Assert.Equal(TypeKind.Number, crashed.Type.Fields!["exit_code"].Kind);
        Assert.Equal(Notifications.BuiltinDefaults[Severity.Warning], crashed.Notifications);

        // Retention of building blocks follows from the longest window naming them
        Assert.Equal(TimeSpan.FromSeconds(30), plugin.Event("kill")!.LongestWindow);
        Assert.Equal(TimeSpan.FromMinutes(10), plugin.Event("die")!.LongestWindow);
        Assert.Equal(TimeSpan.FromMinutes(10), plugin.Event("unexpected_die")!.LongestWindow);
        Assert.Equal(TimeSpan.FromMinutes(5), plugin.Event("destroy")!.LongestWindow);
        Assert.Equal(TimeSpan.Zero, plugin.Event("create")!.LongestWindow);

        Assert.Equal(Severity.Debug, plugin.Event("updated")!.Severity);
        Assert.Null(plugin.Event("updated")!.Notifications);
        Assert.Equal(["include", "exclude"], plugin.Sources["docker"].Settings.Keys);
    }

    [Fact]
    public void The_shipped_defaults_match_the_built_in_ones()
    {
        var text = File.ReadAllText(Path.Combine(RepositoryRoot(), "shipped-plugins", Notifications.DefaultsFileName));
        var (defaults, errors) = Notifications.ParseDefaults(text, Notifications.DefaultsFileName);

        Assert.Empty(errors);
        foreach (var severity in Notifications.NotifyingSeverities)
            Assert.Equal(Notifications.BuiltinDefaults[severity], defaults[severity]);
    }

    [Fact]
    public void Inline_block_and_mixed_forms_mean_the_same()
    {
        const string inline = """
            events:
              start: on docker.event if docker.event.action == "start"
              die: on docker.event if docker.event.action == "die" -> *
              crashed: |
                warning on die if die.exit_code != 0 -> *
                message "{{ key }} crashed"
                end on start if !within(2m, die)
            """;
        const string block = """
            events:
              start: on docker.event if docker.event.action == "start"
              die: on docker.event if docker.event.action == "die" -> *
              crashed:
                severity: warning
                on: die
                if: die.exit_code != 0
                data: "*"
                message: "{{ key }} crashed"
                end:
                  on: start
                  if: "!within(2m, die)"
            """;
        const string mixed = """
            events:
              start: on docker.event if docker.event.action == "start"
              die: on docker.event if docker.event.action == "die" -> *
              crashed:
                severity: warning
                on: die if die.exit_code != 0 -> *
                message: "{{ key }} crashed"
                end: on start if !within(2m, die)
            """;

        var results = new[] { inline, block, mixed }.Select(events => Ok(WithEvents(events)).Event("crashed")!).ToList();

        foreach (var crashed in results)
        {
            Assert.Equal(Severity.Warning, crashed.Severity);
            Assert.Equal("die", Assert.Single(crashed.Triggers).Name);
            Assert.Equal("(!= die.exit_code 0)", Helpers.Print(crashed.Condition!));
            Assert.True(crashed.Data.PassThrough);
            Assert.Equal("start", Assert.Single(crashed.End!.Triggers).Name);
            Assert.Equal(TimeSpan.FromMinutes(2), crashed.End.Delay);
            Assert.Equal(TypeKind.Number, crashed.Type.Fields!["exit_code"].Kind);
        }
    }

    public static TheoryData<string, string> EventMistakes => new()
    {
        { "events:\n  a: on missing", "unknown event 'missing'" },
        { "events:\n  kill: on docker.event\n  b: on kil", "unknown event 'kil' (did you mean 'kill'?)" },
        { "events:\n  a: on docker", "'docker' is a source; use one of its outputs, e.g. docker.event" },
        { "events:\n  a: on docker.evnt", "source 'docker' has no output 'evnt' (it has: event)" },
        { "events:\n  kill: on docker.event\n  die: on docker.event if kill.action == \"x\"", "'kill' isn't a trigger here" },
        { "events:\n  die: on docker.event -> *\n  b: on die if die.exitcode != 0", "'die' has no field 'exitcode'" },
        { "events:\n  a: warning on docker.event", "has a severity, so it needs a message" },
        { "events:\n  a: on b\n  b: on a", "trigger each other in a loop: a → b → a" },
        { "events:\n  a:\n    on: docker.event if true\n    if: \"false\"", "the condition is given twice" },
        { "events:\n  a: on docker.event if docker.event.action == \"${X}\"", "${…} can only be used in sources" },
        { "events:\n  a:\n    on: docker.event\n    if: !within(1m, a)", "a value starting with !" },
        { "events:\n  a: on docker.event -> x: 1", "a colon followed by a space, has to be written with | or in quotes" },
        { "events:\n  docker: on docker.event", "already the name of a source" },
        { "events:\n  end: on docker.event", "is a reserved word" },
        { "events:\n  a: on docker.event -> time = 1", "'time' is set automatically" },
        { "events:\n  a:\n    severity: warning", "has no 'on'" },
        { "events:\n  a:\n    on: docker.event\n    when: x", "unknown key 'when'" },
        { "events:\n  die: on docker.event -> *\n  a: |\n    warning on die\n    message \"{{ die.exit_code }}\"", "unknown name 'die'" },
        { "events:\n  a: |\n    warning on docker.event\n    message \"{{ duration }}\"", "unknown name 'duration'" },
        { "events:\n  a: on docker.event if docker.event.exit_code", "a condition must be true or false" },
        { "events:\n  a: on docker.event if within(-1m, b)", "unknown event 'b'" },
        { "events: {}\nfoo: 1", "unknown key 'foo'" },
        { "events:\n  a: on docker.event\nnotifications:\n  a:\n    on_trigger:\n      ntfy: { priority: high }", "has no severity, so it never notifies" },
        { "events:\n  a: |\n    warning on docker.event\n    message \"x\"\nnotifications:\n  a:\n    on_end:\n      ntfy: { priority: high }", "is a moment" },
        { "events:\n  a: |\n    warning on docker.event\n    message \"x\"\n    end on docker.event\nnotifications:\n  warning:\n    on_end:\n      ntfy: { repeat: 6h }", "repeat only exists for on_trigger" },
        { "events: {}\nnotifications:\n  warning:\n    on_trigger:\n      ntfy: { priority: loud }", "priority must be min, low, default, high or urgent" },
        { "events: {}\nnotifications:\n  nope:\n    on_trigger: {}", "unknown event 'nope'" },
    };

    [Theory]
    [MemberData(nameof(EventMistakes))]
    public void Reports_mistakes_in_events(string events, string message)
    {
        SingleError(WithEvents(events), message);
    }

    public static TheoryData<string, string> SourceMistakes => new()
    {
        { "sources:\n  x:\n    type: nope\n    emits: {}\nevents: {}", "unknown source type 'nope' (available: docker, plugin, webhook, cron)" },
        { "sources:\n  x:\n    type: docker\nevents: {}", "has no 'emits'" },
        { "sources:\n  x:\n    emits: {}\nevents: {}", "has no 'type'" },
        { "sources:\n  x:\n    type: docker\n    emits:\n      a: {}\n      b: {}\nevents: {}", "exactly one output" },
        { "sources:\n  p:\n    type: plugin\n    emits:\n      started: {}\nevents: {}", "has no output 'started' (it has: loaded)" },
        { "sources:\n  p:\n    type: plugin\n    emits:\n      loaded:\n        data:\n          x: 1\nevents: {}", "has no data to map" },
        { "sources:\n  x:\n    type: docker\n    emits:\n      e:\n        key: name\nevents: {}", "unknown name 'name': the key is an expression over the output's data fields (it has none)" },
        { "sources:\n  x:\n    type: docker\n    foo: 1\n    emits:\n      e: {}\nevents: {}", "a docker source has no setting 'foo' (it has: include, exclude)" },
        { "sources:\n  x:\n    type: docker\n    include: jellyfin\n    emits:\n      e: {}\nevents: {}", "include must be a list" },
        { "sources:\n  x:\n    type: docker\n    emits:\n      e:\n        data:\n          y: within(-1m, a)\nevents: {}", "can only be used in events" },
        { "sources:\n  x:\n    type: docker\n    emits:\n      e:\n        data:\n          key: event.x\nevents: {}", "'key' is set automatically" },
        { "sources:\n  Bad:\n    type: docker\n    emits:\n      e: {}\nevents: {}", "isn't a valid source name" },
        { "events: {}", "'sources' is missing" },
        { "sources:\n  sonarr:\n    type: webhook\n    emits:\n      request: {}\nevents: {}", "a webhook source needs a token, e.g. token: ${SONARR_TOKEN}" },
        { "sources:\n  s:\n    type: system\n    emits: {}\nevents: {}", "unknown source type 'system'" },
    };

    [Theory]
    [MemberData(nameof(SourceMistakes))]
    public void Reports_mistakes_in_sources(string yaml, string message)
    {
        SingleError(Compile(yaml), message);
    }

    [Fact]
    public void Error_positions_point_into_multi_line_definitions()
    {
        var error = SingleError(WithEvents("events:\n  a: |\n    on docker.event\n    if nope == 1"), "unknown name 'nope'");

        Assert.Equal((14, 8), (error.Line, error.Column));
        Assert.Equal("test.yaml", error.File);
    }

    [Fact]
    public void Collects_several_errors_at_once()
    {
        var result = WithEvents("events:\n  a: on missing\n  b: warning on docker.event\n  c: on docker.event if nope");

        Assert.Equal(3, result.Errors.Count);
    }

    [Fact]
    public void Variables_come_from_the_plugins_env_file()
    {
        const string yaml = """
            sources:
              docker:
                type: docker
                include: ["${APP}", "immich*"]
                emits:
                  event: {}
            events: {}
            """;

        var plugin = Ok(Compile(yaml, env: "APP=jellyfin"));
        Assert.Equal(["jellyfin", "immich*"], plugin.Sources["docker"].Settings["include"].Items);

        SingleError(Compile(yaml, env: "OTHER=1"), "unknown variable 'APP' (not in this plugin's .env)");
        SingleError(Compile(yaml), "unknown variable 'APP': this plugin has no .env file");
    }

    [Fact]
    public void Notification_settings_merge_per_setting()
    {
        var plugin = Ok(WithEvents("""
            events:
              a: |
                warning on docker.event
                message "a"
                end on docker.event
              b: |
                warning on docker.event
                message "b"
            notifications:
              warning:
                on_trigger: { ntfy: { delay: 10m } }
              a:
                on_trigger:
                  email: { enabled: true }
                  ntfy: { repeat: 6h }
            """));

        var a = plugin.Event("a")!.Notifications!;
        Assert.Equal(TimeSpan.FromMinutes(10), a.OnTrigger.Ntfy.Delay);
        Assert.Equal(TimeSpan.FromHours(6), a.OnTrigger.Ntfy.Repeat);
        Assert.True(a.OnTrigger.Email.Enabled);
        Assert.Equal(NtfyPriority.Default, a.OnTrigger.Ntfy.Priority);

        var b = plugin.Event("b")!.Notifications!;
        Assert.Equal(TimeSpan.FromMinutes(10), b.OnTrigger.Ntfy.Delay);
        Assert.Null(b.OnTrigger.Ntfy.Repeat);
        Assert.False(b.OnTrigger.Email.Enabled);
    }

    [Fact]
    public void Data_types_flow_through_chains_of_events()
    {
        var plugin = Ok(WithEvents("""
            events:
              die: on docker.event if docker.event.action == "die" -> *
              unexpected: on die -> *, restarts = count(-1h, die)
              loud: on unexpected if unexpected.exit_code > 0 && unexpected.restarts >= 2
            """));

        var unexpected = plugin.Event("unexpected")!.Type.Fields!;
        Assert.Equal(TypeKind.Number, unexpected["exit_code"].Kind);
        Assert.Equal(TypeKind.Number, unexpected["restarts"].Kind);
        Assert.Equal(TypeKind.String, unexpected["key"].Kind);
        Assert.Equal(TimeSpan.FromHours(1), plugin.Event("die")!.LongestWindow);
    }

    [Fact]
    public void The_plugin_source_provides_loaded()
    {
        var plugin = Ok(Compile("""
            sources:
              plugin:
                type: plugin
                emits:
                  loaded: {}
              docker:
                type: docker
                emits:
                  event:
                    key: container
                    data:
                      container: event.Actor.Attributes.name
            events:
              backup_done: on docker.event
              backup_missing: |
                warning on backup_done, plugin.loaded if !within(26h, backup_done)
                message "No backup has finished in 26 h"
                end on backup_done
            """));

        var missing = plugin.Event("backup_missing")!;
        Assert.Equal(["backup_done", "plugin.loaded"], missing.Triggers.Select(t => t.ToString()));
        Assert.Equal(TimeSpan.FromHours(26), missing.Delay);
        Assert.Equal(TimeSpan.FromHours(26), plugin.Event("backup_done")!.LongestWindow);
    }

    [Fact]
    public void Names_can_be_function_names()
    {
        var plugin = Ok(WithEvents("""
            events:
              count: on docker.event -> first = 1, last = docker.event.action
              length: |
                info on count if count.first == 1 && within(-1m, count) -> *
                message "{{ last }} {{ length(last) }}"
            """));

        Assert.Equal(["count", "length"], plugin.Events.Select(e => e.Name));
    }

    [Fact]
    public void Changing_an_event_changes_only_its_hash()
    {
        var before = Ok(WithEvents("events:\n  a: on docker.event\n  b: on docker.event"));
        var after = Ok(WithEvents("events:\n  a: on docker.event\n  b: on docker.event if true"));

        Assert.Equal(before.Event("a")!.Hash, after.Event("a")!.Hash);
        Assert.NotEqual(before.Event("b")!.Hash, after.Event("b")!.Hash);
    }
}
