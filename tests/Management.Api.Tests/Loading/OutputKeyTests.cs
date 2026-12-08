using Management.Api.Plugins.Language;
using Management.Api.Tests.Runtime;
using static Management.Api.Tests.Loading.LoadingHelpers;

namespace Management.Api.Tests.Loading;

// An output's key is an expression over its data fields (spec 3); ${…} works anywhere in a source
public class OutputKeyTests
{
    private static string? Key(string yaml, string output, string? env = null)
    {
        var harness = new EngineHarness(Ok(Compile(yaml, env)));
        var firing = harness.Engine.Map(output.Split('.')[0], output.Split('.')[1],
            EngineHarness.DockerRaw("die", "Jellyfin", exitCode: 1), harness.Time.Now, out var error);
        Assert.Null(error);
        return firing!.Key;
    }

    private const string Docker = """
        sources:
          docker:
            type: docker
            emits:
              event:
                key: KEY
                data:
                  container: event.Actor.Attributes.name
                  exit_code: int(event.Actor.Attributes.exitCode)
        events:
          seen: on docker.event -> *
        """;

    [Theory]
    [InlineData("container", "Jellyfin")]
    [InlineData("lower(container)", "jellyfin")]
    [InlineData("'\"media\"'", "media")]
    [InlineData("container + \"/\" + string(exit_code)", "Jellyfin/1")]
    [InlineData("null", null)]
    public void Keys_are_expressions_over_the_data_fields(string key, string? expected)
    {
        Assert.Equal(expected, Key(Docker.Replace("KEY", key), "docker.event"));
    }

    [Fact]
    public void A_cron_output_can_have_a_fixed_key()
    {
        Assert.Equal("appdata", Key("""
            sources:
              clock:
                type: cron
                emits:
                  check:
                    cron: "0 9 * * *"
                    key: '"appdata"'
            events:
              checked: on clock.check -> *
            """, "clock.check"));
    }

    [Fact]
    public void Variables_work_in_data_keys_and_output_settings()
    {
        const string yaml = """
            sources:
              clock:
                type: cron
                emits:
                  check:
                    cron: "${SCHEDULE}"
                    key: '"${PLAN}"'
              docker:
                type: docker
                emits:
                  event:
                    data:
                      container: event.Actor.Attributes.name
                      watched: event.Actor.Attributes.name == "${CONTAINER}"
            events:
              checked: on clock.check -> *
              seen: on docker.event if docker.event.watched -> *
            """;
        const string env = "SCHEDULE=15 4 * * *\nPLAN=appdata\nCONTAINER=Jellyfin";
        var plugin = Ok(Compile(yaml, env));

        Assert.Equal("15 4 * * *", plugin.Sources["clock"].Outputs["check"].Settings["cron"].Text);
        Assert.Equal("appdata", Key(yaml, "clock.check", env));

        var harness = new EngineHarness(plugin);
        var firing = harness.Engine.Map("docker", "event", EngineHarness.DockerRaw("die", "Jellyfin"), harness.Time.Now, out _);
        Assert.Equal(Value.Bool(true), firing!.Fields["watched"]);
    }

    [Theory]
    [InlineData("contaner", "unknown name 'contaner' (did you mean 'container'?): the key is an expression over the output's data fields (container, exit_code)")]
    [InlineData("event.Actor.Attributes.name", "unknown name 'event': the key is an expression over the output's data fields")]
    [InlineData("media", "for a fixed key write key: '\"media\"'")]
    public void Explains_wrong_keys(string key, string message)
    {
        SingleError(Compile(Docker.Replace("KEY", key)), message);
    }

    [Fact]
    public void Variables_are_still_not_allowed_in_events()
    {
        SingleError(Compile(Docker.Replace("KEY", "container").Replace("-> *", "message \"${X}\""), env: "X=1"),
            "${…} can only be used in sources");
    }
}

// The use case: a scheduled check that only looks at the events with its key
public class KeyedScheduleTests
{
    private const string Yaml = """
        sources:
          clock:
            type: cron
            emits:
              appdata: { cron: "0 9 * * *", key: '"appdata"' }
          backrest:
            type: webhook
            token: secret
            emits:
              backup:
                key: plan
                data:
                  plan: request.body.plan
        events:
          backup_done: debug on backrest.backup -> *
          backup_missing: |
            warning on clock.appdata if !within(-26h, backup_done)
            message "No {{ key }} backup in 26 h"
        """;

    private static Value Backup(string plan) =>
        Value.FromJson(System.Text.Json.JsonDocument.Parse("{\"body\":{\"plan\":\"" + plan + "\"}}").RootElement);

    [Fact]
    public async Task Only_backups_of_the_same_plan_count()
    {
        var h = new EngineHarness(Ok(Compile(Yaml)));

        await h.Engine.OutputAsync("backrest", "backup", Backup("media"), h.Time.Now);
        h.Time.Now += TimeSpan.FromHours(1);
        await h.Engine.OutputAsync("clock", "appdata", Value.Null, h.Time.Now);

        var missing = Assert.Single(h.Sink.Occurred, o => o.Occurrence.Event == "backup_missing");
        Assert.Equal("appdata", missing.Occurrence.Key);
        Assert.Equal("No appdata backup in 26 h", missing.Occurrence.Message);

        await h.Engine.OutputAsync("backrest", "backup", Backup("appdata"), h.Time.Now);
        h.Time.Now += TimeSpan.FromHours(1);
        await h.Engine.OutputAsync("clock", "appdata", Value.Null, h.Time.Now);

        Assert.Single(h.Sink.Occurred, o => o.Occurrence.Event == "backup_missing");
    }
}
