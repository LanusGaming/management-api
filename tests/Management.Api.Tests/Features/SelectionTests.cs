using Management.Api.DTOs;
using Management.Api.Features.Events;
using Management.Api.Features.Metrics;
using Management.Api.Features.Shared;
using Management.Api.Plugins.Sources;
using Management.Api.Tests.Runtime;

namespace Management.Api.Tests.Features;

public class PatternTests
{
    [Theory]
    [InlineData("plugin.*", "plugin.docker", true)]
    [InlineData("plugin.*", "docker.docker", false)]
    [InlineData("container.jelly*", "container.jellyfin", true)]
    [InlineData("jellyfin", "jellyfin", true)]
    [InlineData("jellyfin", "jellyfin2", false)]
    [InlineData("a.b", "aXb", false)] // a dot is a dot, not "any character"
    public void Star_stands_for_any_text(string pattern, string value, bool matches) =>
        Assert.Equal(matches, Pattern.Parse(pattern).Matches(value));

    [Fact]
    public void Sql_patterns_escape_like_wildcards() =>
        Assert.Equal(@"50\%\_off%", Pattern.Parse("50%_off*").ToLike());
}

public class ListTests
{
    [Fact]
    public void Cursors_round_trip_and_reject_garbage()
    {
        Assert.True(Lists.TryReadCursor(Lists.Cursor(1250), out var id));
        Assert.Equal(1250, id);
        Assert.True(Lists.TryReadCursor(null, out var none));
        Assert.Null(none);
        Assert.False(Lists.TryReadCursor("not-a-cursor!", out _));
        Assert.False(Lists.TryReadCursor(Convert.ToBase64String("id:x"u8), out _));
    }

    [Theory]
    [InlineData(300, "5m")]
    [InlineData(1, "1s")]
    [InlineData(5400, "90m")]
    [InlineData(86400, "1d")]
    [InlineData(1209600, "2w")]
    public void Durations_are_written_in_the_largest_whole_unit(int seconds, string text)
    {
        Assert.Equal(text, Durations.Format(TimeSpan.FromSeconds(seconds)));
        Assert.Equal(TimeSpan.FromSeconds(seconds), Durations.Parse(text));
    }

    [Fact]
    public void Time_windows_have_a_default_and_refuse_mixtures()
    {
        var now = EngineHarness.Start;
        Assert.Equal((now.AddHours(-1), now), TimeWindow.Parse(null, null, null, TimeSpan.FromHours(1), now, out _));
        Assert.Equal((now.AddDays(-7), now), TimeWindow.Parse("7d", null, null, TimeSpan.FromHours(1), now, out _));
        Assert.Null(TimeWindow.Parse("7d", now.AddDays(-1), null, TimeSpan.FromHours(1), now, out var both));
        Assert.Equal("Use either range or from, not both", both);
        Assert.Null(TimeWindow.Parse("7x", null, null, TimeSpan.FromHours(1), now, out var invalid));
        Assert.Contains("Invalid range '7x'", invalid);
    }
}

public class MetricSelectionTests
{
    private static List<MetricGroup> Groups(string[] target, string[] metric, List<MetricGroupQuery>? match = null)
    {
        var errors = new Dictionary<string, string[]>();
        var groups = MetricGroup.From(target, metric, match, errors);
        Assert.Empty(errors);
        return groups;
    }

    [Fact]
    public void Numbered_groups_select_exact_combinations()
    {
        var groups = Groups([], [], [
            new MetricGroupQuery { Target = ["host"], Metric = ["net.rx"] },
            new MetricGroupQuery { Target = ["container.jellyfin"] },
        ]);

        Assert.True(groups.Any(g => g.Matches("host", "net.rx")));
        Assert.False(groups.Any(g => g.Matches("host", "cpu.percent")));
        Assert.True(groups.Any(g => g.Matches("container.jellyfin", "cpu.percent")));
        Assert.False(groups.Any(g => g.Matches("container.immich", "net.rx")));
    }

    [Fact]
    public void Container_targets_become_name_patterns()
    {
        Assert.Null(Groups([], [])[0].ContainerNames);                          // nothing selected: all
        Assert.Null(Groups(["container.*"], [])[0].ContainerNames);
        Assert.Empty(Groups(["host"], [])[0].ContainerNames!);                  // only the host
        Assert.Equal("jelly*", Assert.Single(Groups(["container.jelly*"], [])[0].ContainerNames!).Text);
        Assert.True(Groups(["host"], [])[0].WantsHost);
        Assert.False(Groups(["container.host"], [])[0].WantsHost);              // a container called host
    }

    [Fact]
    public void Targets_must_be_host_or_a_container()
    {
        var errors = new Dictionary<string, string[]>();
        MetricGroup.From(["jellyfin"], [], null, errors);
        Assert.Contains("'jellyfin' isn't a target: use host or container.<name>", errors["target"]);
    }

    [Fact]
    public void Live_values_contain_exactly_the_selection()
    {
        var host = new HostSummary { RecordedAt = EngineHarness.Start.UtcDateTime, Metrics = { ["cpu.percent"] = 23, ["net.br0.rx"] = 100 } };
        var containers = new List<ContainerSummary>
        {
            new() { ContainerName = "jellyfin", Status = "running", CpuPercent = 12, NetworkRxBytesPerSecond = 512, FileReadBytesPerSecond = null },
            new() { ContainerName = "stopped", Status = "exited", CpuPercent = 0 },
        };

        var message = LiveMetrics.Select(host, containers, Groups([], [], [
            new MetricGroupQuery { Target = ["host"], Metric = ["cpu.percent"] },
            new MetricGroupQuery { Target = ["container.*"], Metric = ["net.rx", "file.read"] },
        ]));

        Assert.Equal(EngineHarness.Start, message.Time);
        Assert.Equal(new Dictionary<string, double> { ["cpu.percent"] = 23 }, message.Targets["host"]);
        Assert.Equal(new Dictionary<string, double> { ["net.rx"] = 512 }, message.Targets["container.jellyfin"]); // no file I/O value: left out
        Assert.False(message.Targets.ContainsKey("container.stopped"));
    }
}

public class EventSelectionTests
{
    private static EventItem Item(string source, string @event, string? key, string? severity, bool withState = false) =>
        new(1, source, @event, key, EngineHarness.Start, severity, "m", default,
            withState ? new StateDto { Plugin = "docker", Event = @event, Message = "m" } : null);

    private static List<EventGroup> Groups(string[]? source = null, bool? state = null, string[]? severity = null,
        List<EventGroupQuery>? match = null)
    {
        var errors = new Dictionary<string, string[]>();
        var groups = EventGroup.From(source ?? [], [], state, [], severity ?? [], match, errors);
        Assert.Empty(errors);
        return groups;
    }

    [Fact]
    public void Sources_have_a_type_and_a_name()
    {
        var plugins = Groups(source: ["plugin.*"]);
        Assert.Contains(plugins, g => g.Matches(Item("plugin.docker", "crashed", "jellyfin", "warning")));
        Assert.DoesNotContain(plugins, g => g.Matches(Item("docker.docker", "die", "jellyfin", null)));

        Assert.Null(plugins[0].Plugins);                                        // all plugins
        Assert.Empty(Groups(source: ["docker.docker"])[0].Plugins!);            // none stored
        Assert.Equal("backrest", Assert.Single(Groups(source: ["plugin.backrest"])[0].Plugins!).Text);
    }

    [Fact]
    public void State_and_severity_filter()
    {
        var problems = Groups(state: true, severity: ["critical"]);
        Assert.Contains(problems, g => g.Matches(Item("plugin.docker", "down", "jellyfin", "critical", withState: true)));
        Assert.DoesNotContain(problems, g => g.Matches(Item("plugin.docker", "down", "jellyfin", "critical")));
        Assert.DoesNotContain(problems, g => g.Matches(Item("plugin.docker", "crashed", "jellyfin", "warning", withState: true)));
    }

    [Fact]
    public void Unknown_severities_are_refused()
    {
        var errors = new Dictionary<string, string[]>();
        EventGroup.From([], [], null, [], ["loud", "2"], null, errors);
        Assert.Contains("'2' isn't a severity: use debug, info, warning or critical", errors["severity"]);
    }
}

public class ContainerChangeFeedTests
{
    private static EventItem? Change(string action, int? exitCode = null) =>
        ContainerChangeFeed.ToEvent(new DockerMessage("jellyfin", EngineHarness.DockerRaw(action, "jellyfin", exitCode), EngineHarness.Start));

    [Fact]
    public void Container_changes_become_docker_docker_events()
    {
        var died = Change("die", exitCode: 137)!;
        Assert.Equal(("docker.docker", "die", "jellyfin"), (died.Source, died.Event, died.Key));
        Assert.Equal("jellyfin: die (exit code 137)", died.Message);
        Assert.Equal(137, died.Data.GetProperty("exitCode").GetInt32());

        var health = Change("health_status: unhealthy")!;
        Assert.Equal("health_status", health.Event);
        Assert.Equal("unhealthy", health.Data.GetProperty("health").GetString());
    }

    [Theory]
    [InlineData("exec_start: /bin/sh -c healthcheck")]
    [InlineData("kill")]
    [InlineData("state")] // the stream's own summary after reconnecting
    public void Noise_is_left_out(string action) => Assert.Null(Change(action));
}
