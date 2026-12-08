using System.Text.Json;
using Management.Api.Plugins.Language;
using Management.Api.Plugins.Sources;
using Microsoft.Extensions.Logging.Abstractions;

namespace Management.Api.Tests.Hosting;

public class DockerEventStreamTests
{
    private static DockerEventStream Stream() => new(null!, TimeProvider.System, NullLogger<DockerEventStream>.Instance);

    private static string Line(string action, string id = "abc123") => $$$"""
        {"Type":"container","Action":"{{{action}}}","Actor":{"ID":"{{{id}}}","Attributes":{"name":"gitea","image":"gitea/gitea:latest"}},"scope":"local","time":1796674107,"timeNano":1796674107123456789}
        """;

    [Fact]
    public async Task Turns_a_line_into_a_message_with_its_time()
    {
        var message = await Stream().ToMessageAsync(Line("die"), _ => Task.FromResult<string?>("unused"));

        Assert.Equal("gitea", message!.Container);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796674107).AddTicks(1234560), message.Time); // microseconds
        Assert.Equal(Value.String("die"), message.Raw.Field("Action"));
        Assert.Equal(Value.Null, message.Raw.Field("Actor").Field("Attributes").Field("imageId"));
    }

    [Fact]
    public async Task Adds_the_image_id_and_remembers_it_for_destroy()
    {
        var stream = Stream();
        var created = await stream.ToMessageAsync(Line("create"), id => Task.FromResult<string?>($"sha:{id}"));
        Assert.Equal(Value.String("sha:abc123"), created!.Raw.Field("Actor").Field("Attributes").Field("imageId"));
        Assert.Equal(Value.String("gitea/gitea:latest"), created.Raw.Field("Actor").Field("Attributes").Field("image"));

        // After destroy the container can't be inspected; the ID comes from memory
        var destroyed = await stream.ToMessageAsync(Line("destroy"), _ => throw new InvalidOperationException());
        Assert.Equal(Value.String("sha:abc123"), destroyed!.Raw.Field("Actor").Field("Attributes").Field("imageId"));
    }

    [Fact]
    public void Builds_state_messages_from_inspect()
    {
        using var inspect = JsonDocument.Parse("""
            {"Id":"abc","Name":"/anki-desktop","Image":"sha256:5961",
             "State":{"Status":"running","ExitCode":0,"Health":{"Status":"unhealthy"}},
             "Config":{"Image":"chrislongros/anki-desktop:latest","Labels":{"com.docker.compose.project":"anki"}}}
            """);

        var message = DockerEventStream.StateMessage(inspect.RootElement, DateTimeOffset.UnixEpoch);
        var attributes = message.Raw.Field("Actor").Field("Attributes");

        Assert.Equal("anki-desktop", message.Container);
        Assert.Equal(Value.String("state"), message.Raw.Field("Action"));
        Assert.Equal(Value.String("running"), attributes.Field("status"));
        Assert.Equal(Value.String("unhealthy"), attributes.Field("health"));
        Assert.Equal(Value.String("0"), attributes.Field("exitCode"));
        Assert.Equal(Value.String("sha256:5961"), attributes.Field("imageId"));
        Assert.Equal(Value.String("anki"), attributes.Field("com.docker.compose.project"));
    }
}
