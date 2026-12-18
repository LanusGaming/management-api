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
    public void Star_spans_dots() =>
        Assert.True(Pattern.Parse("container.*.cpu.percent").Matches("container.my.app.cpu.percent"));

    [Theory]
    [InlineData("container.*", "host.", false)]
    [InlineData("*", "host.", true)]
    [InlineData("h*", "host.", true)]
    [InlineData("host.cpu.percent", "host.", true)]
    [InlineData("host", "host.", false)]
    public void Patterns_know_what_they_can_start_with(string pattern, string prefix, bool can) =>
        Assert.Equal(can, Pattern.Parse(pattern).CanStartWith(prefix));

    [Theory]
    [InlineData("container.*.net.*", ".net.rx", true)]
    [InlineData("container.*.net.*", ".cpu.percent", true)] // "container.x.net.y.cpu.percent" is possible
    [InlineData("container.jellyfin.net.rx", ".net.rx", true)]
    [InlineData("container.jellyfin.net.rx", ".net.tx", false)]
    [InlineData("container.*.cpu.percent", ".memory.used", false)]
    public void Patterns_know_what_they_can_end_with(string pattern, string suffix, bool can) =>
        Assert.Equal(can, Pattern.Parse(pattern).CanEndWith(suffix));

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
    [Fact]
    public void Full_names_select_any_mix_of_series()
    {
        var selection = MetricSelection.From(["host.cpu.percent", "container.jellyfin.*", "container.*.net.rx"]);
        Assert.True(selection.Matches("host.cpu.percent"));
        Assert.False(selection.Matches("host.net.br0.rx"));
        Assert.True(selection.Matches("container.jellyfin.file.read"));
        Assert.True(selection.Matches("container.immich.net.rx"));
        Assert.False(selection.Matches("container.immich.cpu.percent"));
        Assert.True(MetricSelection.From([]).Matches("container.anything.cpu.percent")); // none given: everything
    }

    [Fact]
    public void Queries_that_cant_match_are_skipped()
    {
        Assert.False(MetricSelection.From(["container.*"]).CanMatchHost);
        Assert.True(MetricSelection.From(["*.cpu.percent"]).CanMatchHost);
        Assert.Empty(MetricSelection.From(["host.*"]).ContainerMetrics);
        Assert.Equal(["cpu.percent"], MetricSelection.From(["container.*.cpu.percent"]).ContainerMetrics);
        Assert.Equal(6, MetricSelection.From(["container.jellyfin.*"]).ContainerMetrics.Count);
        Assert.Equal(6, MetricSelection.From(["container.*.net.*"]).ContainerMetrics.Count); // * spans dots: only a shortcut, SQL filters exactly
    }

    [Theory]
    [InlineData("cpu.percent", "percent")]
    [InlineData("disk.disk1.busy", "percent")]
    [InlineData("cpu.iowait", "percent")]
    [InlineData("memory.used", "bytes")]
    [InlineData("net.br0.rx", "bytesPerSecond")]
    [InlineData("file.write", "bytesPerSecond")]
    [InlineData("temp.coretemp.package_id_0", "celsius")]
    [InlineData("fan.it8622.fan2", "rpm")]
    [InlineData("power.package-0", "watts")]
    [InlineData("load.1", "number")]
    public void Units_come_from_the_metric_family(string metric, string unit) => Assert.Equal(unit, MetricNames.Unit(metric));

    [Fact]
    public void Live_values_contain_exactly_the_selection()
    {
        var host = new HostSummary { RecordedAt = EngineHarness.Start.UtcDateTime, Metrics = { ["cpu.percent"] = 23, ["net.br0.rx"] = 100 } };
        var containers = new List<ContainerSummary>
        {
            new() { ContainerName = "jellyfin", Status = "running", CpuPercent = 12, NetworkRxBytesPerSecond = 512, FileReadBytesPerSecond = null },
            new() { ContainerName = "stopped", Status = "exited", CpuPercent = 0 },
        };

        var message = LiveMetrics.Select(host, containers,
            MetricSelection.From(["host.cpu.percent", "container.*.net.rx", "container.*.file.read"]));

        Assert.Equal(["host.cpu.percent", "container.jellyfin.net.rx"], message.Keys); // no file I/O value: left out; the stopped container has none
        Assert.Equal(new Point(EngineHarness.Start.ToUnixTimeMilliseconds(), 23, 23, 23), Assert.Single(message["host.cpu.percent"]));
        Assert.Equal(512, Assert.Single(message["container.jellyfin.net.rx"]).Avg);
        Assert.Empty(LiveMetrics.Select(null, null, MetricSelection.From([])));        // nothing measured yet
    }
}

public class HistoryWindowTests
{
    [Theory]
    [InlineData(1, null, "", 1)]            // the last day: raw samples
    [InlineData(1, 7, "", 7)]
    [InlineData(1, 300, "5m", 300)]         // the coarsest source that fits
    [InlineData(7, null, "1m", 60)]
    [InlineData(7, 180, "1m", 180)]         // any multiple, not rounded to 5m
    [InlineData(7, 5400, "15m", 5400)]
    [InlineData(400, 900, "15m", 900)]
    public void Steps_are_kept_exactly(int days, int? step, string suffix, int width)
    {
        var now = EngineHarness.Start;
        var window = HistoryWindow.Resolve(now.AddDays(-days), now, step is { } s ? TimeSpan.FromSeconds(s) : null, now, out var error);
        Assert.Null(error);
        Assert.Equal((suffix, TimeSpan.FromSeconds(width)), (window!.TableSuffix, window.Width));
    }

    [Theory]
    [InlineData(7, 1, "A step of 1s isn't available for this period: use 1m or a multiple of it")]
    [InlineData(7, 90, "A step of 90s isn't available for this period: use 1m or a multiple of it")]
    [InlineData(400, 300, "A step of 5m isn't available for this period: use 15m or a multiple of it")]
    public void Steps_without_data_are_refused(int days, int step, string expected)
    {
        var now = EngineHarness.Start;
        Assert.Null(HistoryWindow.Resolve(now.AddDays(-days), now, TimeSpan.FromSeconds(step), now, out var error));
        Assert.Equal(expected, error);
    }
}

public class EventSelectionTests
{
    private static EventItem Item(string source, string @event, string? key, string? severity, bool withState = false) =>
        new(1, source, @event, key, EngineHarness.Start, severity, "m", default,
            withState ? new StateDto { Plugin = "docker", Event = @event, Message = "m" } : null);

    private static EventFilter Filter(string[]? source = null, bool? state = null, string[]? severity = null)
    {
        var errors = new Dictionary<string, string[]>();
        var filter = EventFilter.From(source ?? [], [], state, [], severity ?? [], errors);
        Assert.Empty(errors);
        return filter;
    }

    [Fact]
    public void Sources_have_a_type_and_a_name()
    {
        var plugins = Filter(source: ["plugin.*"]);
        Assert.True(plugins.Matches(Item("plugin.docker", "crashed", "jellyfin", "warning")));
        Assert.False(plugins.Matches(Item("docker.docker", "die", "jellyfin", null)));

        Assert.Equal("*", Assert.Single(plugins.Plugins!).Text);               // all plugins
        Assert.Null(Filter(source: ["*"]).Plugins);                            // all plugins too
        Assert.Empty(Filter(source: ["docker.docker"]).Plugins!);              // none stored
        Assert.Equal("backrest", Assert.Single(Filter(source: ["plugin.backrest", "docker.docker"]).Plugins!).Text);
    }

    [Fact]
    public void State_and_severity_filter()
    {
        var problems = Filter(state: true, severity: ["critical"]);
        Assert.True(problems.Matches(Item("plugin.docker", "down", "jellyfin", "critical", withState: true)));
        Assert.False(problems.Matches(Item("plugin.docker", "down", "jellyfin", "critical")));
        Assert.False(problems.Matches(Item("plugin.docker", "crashed", "jellyfin", "warning", withState: true)));
    }

    [Fact]
    public void Unknown_severities_are_refused()
    {
        var errors = new Dictionary<string, string[]>();
        EventFilter.From([], [], null, [], ["loud", "2"], errors);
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
