using System.Text;
using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Sources;
using Management.Api.Tests.Runtime;
using Microsoft.AspNetCore.Http;
using static Management.Api.Tests.Loading.LoadingHelpers;

namespace Management.Api.Tests.Hosting;

public class WebhookRequestTests
{
    private static HttpRequest Request(string body = "", string? contentType = null, string? query = null,
        params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.ContentType = contentType;
        if (query is not null)
            context.Request.QueryString = new QueryString(query);
        foreach (var (name, value) in headers)
            context.Request.Headers[name] = value;
        return context.Request;
    }

    [Fact]
    public void The_token_can_come_in_three_ways()
    {
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("sonarr:secret"));

        Assert.True(WebhookRequest.Authorized(Request(headers: ("Authorization", "Bearer secret")), "secret"));
        Assert.True(WebhookRequest.Authorized(Request(headers: ("Authorization", $"Basic {basic}")), "secret"));
        Assert.True(WebhookRequest.Authorized(Request(query: "?token=secret"), "secret"));

        Assert.False(WebhookRequest.Authorized(Request(headers: ("Authorization", "Bearer wrong")), "secret"));
        Assert.False(WebhookRequest.Authorized(Request(), "secret"));
        Assert.False(WebhookRequest.Authorized(Request(query: "?token="), ""));
    }

    [Fact]
    public async Task Json_bodies_become_fields_and_credentials_are_hidden()
    {
        var request = Request("""{"eventType":"Download","episodes":[{"title":"Pilot"}]}""", "application/json",
            "?token=secret&source=test", ("Authorization", "Bearer secret"), ("X-Custom", "yes"));

        var raw = await WebhookRequest.ReadAsync(request, CancellationToken.None);

        Assert.Equal(Value.String("Download"), raw.Field("body").Field("eventType"));
        Assert.Equal(ValueKind.List, raw.Field("body").Field("episodes").Kind);
        Assert.Equal(Value.String("yes"), raw.Field("headers").Field("x-custom"));
        Assert.Equal(Value.Null, raw.Field("headers").Field("authorization"));
        Assert.Equal(Value.Null, raw.Field("query").Field("token"));
        Assert.Equal(Value.String("test"), raw.Field("query").Field("source"));
        Assert.Equal(Value.String("POST"), raw.Field("method"));
    }

    [Fact]
    public async Task Text_and_form_bodies()
    {
        var ntfyStyle = await WebhookRequest.ReadAsync(Request("Disk 1 is hot", "text/plain", headers: ("Title", "Unraid: disk1")), CancellationToken.None);
        Assert.Equal(Value.String("Disk 1 is hot"), ntfyStyle.Field("text"));
        Assert.Equal(Value.String("Unraid: disk1"), ntfyStyle.Field("headers").Field("title"));
        Assert.Equal(Value.Null, ntfyStyle.Field("body"));

        var form = await WebhookRequest.ReadAsync(Request("a=1&b=x&b=y", "application/x-www-form-urlencoded"), CancellationToken.None);
        Assert.Equal(Value.String("1"), form.Field("body").Field("a"));
        Assert.Equal(Value.List([Value.String("x"), Value.String("y")]), form.Field("body").Field("b"));

        var broken = await WebhookRequest.ReadAsync(Request("{not json", "application/json"), CancellationToken.None);
        Assert.Equal(Value.Null, broken.Field("body"));
        Assert.Equal(Value.String("{not json"), broken.Field("text"));
    }
}

public class PluginTesterTests
{
    private const string Sonarr = """
        sources:
          sonarr:
            type: webhook
            token: secret
            emits:
              request:
                key: series
                data:
                  kind: request.body.eventType
                  series: request.body.series.title
                  episode: request.body.episodes[0].title
        events:
          downloaded: |
            info on sonarr.request if sonarr.request.kind == "Download" -> *
            message "{{ series }}: {{ episode }}"
        """;

    private static Value Raw(string json) => Value.Record(new Dictionary<string, Value>
    {
        ["body"] = Value.FromJson(System.Text.Json.JsonDocument.Parse(json).RootElement),
    });

    [Fact]
    public async Task Shows_the_mapped_data_and_the_events_without_storing_anything()
    {
        var store = new MemoryEventStore();
        var result = await PluginTester.RunAsync(Ok(Compile(Sonarr)), store, new ManualTime(EngineHarness.Start), TimeZoneInfo.Utc,
            "sonarr", "request", Raw("""{"eventType":"Download","series":{"title":"Frieren"},"episodes":[{"title":"Pilot"}]}"""));

        Assert.Equal(("sonarr.request", "Frieren"), (result.Output!.Name, result.Output.Key));
        Assert.Equal("Pilot", result.Output.Data["episode"]);
        var downloaded = Assert.Single(result.Events);
        Assert.Equal(("downloaded", "info", "Frieren: Pilot", null), (downloaded.Event, downloaded.Severity, downloaded.Message, downloaded.State));
        Assert.Empty(store.Occurrences);
    }

    [Fact]
    public async Task Shows_pending_checks_and_leaves_real_states_alone()
    {
        var harness = EngineHarness.Docker();
        await harness.Docker("die", "jellyfin", exitCode: 1);
        await harness.Advance(10);
        var real = harness.Open("crashed", "jellyfin")!;
        var storedBefore = harness.Store.Occurrences.Count;

        var result = await PluginTester.RunAsync(harness.Engine.Plugin, harness.Store, harness.Time, TimeZoneInfo.Utc,
            "docker", "event", EngineHarness.DockerRaw("die", "jellyfin", exitCode: 2));

        // The new die is only decided after 10 s (was the container removed?), so it's reported as pending
        Assert.Contains(result.Pending, p => p is { Event: "unexpected_die", Kind: "open" } && p.DueAt == EngineHarness.Start.AddSeconds(20));
        Assert.Equal(0, real.Repeats);
        Assert.Equal(storedBefore, harness.Store.Occurrences.Count);
        Assert.Single(harness.Store.Checks); // only the real die's check
    }

    [Fact]
    public async Task Reports_mapping_errors()
    {
        var plugin = Ok(Compile(Sonarr.Replace("request.body.series.title", "capture(request.body.eventType, request.body.eventType, 1)")));

        var result = await PluginTester.RunAsync(plugin, new MemoryEventStore(), new ManualTime(EngineHarness.Start), TimeZoneInfo.Utc,
            "sonarr", "request", Raw("""{"eventType":"("}"""));

        Assert.Null(result.Output);
        Assert.Contains("capture()", Assert.Single(result.Errors));
    }
}
