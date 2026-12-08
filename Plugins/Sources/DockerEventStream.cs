using System.Globalization;
using System.Text.Json;
using Management.Api.Plugins.Language;
using Management.Api.Services;

namespace Management.Api.Plugins.Sources;

// One message for docker sources: a real Docker event, or a synthetic "state" message after (re)connecting
public sealed record DockerMessage(string Container, Value Raw, DateTimeOffset Time);

public interface IDockerEvents
{
    // Runs until cancelled, reconnecting as needed. onConnection reports connects and disconnects.
    Task RunAsync(Func<DockerMessage, Task> onMessage, Action<bool> onConnection, CancellationToken cancellationToken);
}

// Docker's /events stream, container events only (spec 3.1). After every (re)connect it first sends one
// "state" message per container, because what happened while disconnected can't be replayed.
public sealed class DockerEventStream(DockerClient docker, TimeProvider time, ILogger<DockerEventStream> logger) : IDockerEvents
{
    private const string EventsPath = "/events?filters=%7B%22type%22%3A%5B%22container%22%5D%7D";

    // Image IDs by container ID: after `destroy` a container can't be inspected any more
    private readonly Dictionary<string, string> _imageIds = new();

    public async Task RunAsync(Func<DockerMessage, Task> onMessage, Action<bool> onConnection, CancellationToken cancellationToken)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var response = await docker.Streaming.GetAsync(EventsPath, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream);

                onConnection(true);
                logger.LogInformation("Connected to Docker's event stream");
                backoff = TimeSpan.FromSeconds(1);

                // The stream is already open, so nothing that happens while the state is read gets lost
                foreach (var message in await CurrentStateAsync(cancellationToken))
                    await onMessage(message);

                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    if (line.Length == 0)
                        continue;
                    if (await ToMessageAsync(line, ImageIdAsync) is { } message)
                        await onMessage(message);
                }
                logger.LogWarning("Docker's event stream ended");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning("Docker's event stream failed: {Message}", e.Message);
            }

            onConnection(false);
            try
            {
                await Task.Delay(backoff, time, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }

    // A line of the stream as a message; adds Actor.Attributes.imageId on create, start and destroy
    public async Task<DockerMessage?> ToMessageAsync(string json, Func<string, Task<string?>> imageIdOf)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("Type", out var type) || type.GetString() != "container"
            || !root.TryGetProperty("Actor", out var actor) || !actor.TryGetProperty("ID", out var idElement))
            return null;

        var id = idElement.GetString() ?? "";
        var action = root.GetProperty("Action").GetString() ?? "";
        var raw = Value.FromJson(root);
        var name = raw.Field("Actor").Field("Attributes").Field("name") is { Kind: ValueKind.String } n ? n.AsString : id;

        string? imageId = null;
        switch (action)
        {
            case "create" or "start":
                imageId = await imageIdOf(id) ?? _imageIds.GetValueOrDefault(id);
                if (imageId is not null)
                    _imageIds[id] = imageId;
                break;
            case "destroy":
                imageId = _imageIds.GetValueOrDefault(id);
                _imageIds.Remove(id);
                break;
        }
        if (imageId is not null)
            raw = WithAttribute(raw, "imageId", Value.String(imageId));

        return new DockerMessage(name, raw, EventTime(root));
    }

    // Inspects a container for its image ID and remembers it for `destroy`
    private async Task<string?> ImageIdAsync(string containerId)
    {
        try
        {
            using var document = JsonDocument.Parse(await docker.Http.GetStringAsync($"/containers/{containerId}/json"));
            var imageId = document.RootElement.GetProperty("Image").GetString();
            if (imageId is not null)
                _imageIds[containerId] = imageId;
            return imageId;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException)
        {
            return _imageIds.GetValueOrDefault(containerId);
        }
    }

    // One synthetic "state" message per container (spec 3.1)
    private async Task<List<DockerMessage>> CurrentStateAsync(CancellationToken cancellationToken)
    {
        var now = Truncate(time.GetUtcNow());
        var messages = new List<DockerMessage>();
        using var list = JsonDocument.Parse(await docker.Http.GetStringAsync("/containers/json?all=true", cancellationToken));

        foreach (var container in list.RootElement.EnumerateArray())
        {
            var id = container.GetProperty("Id").GetString()!;
            try
            {
                using var inspect = JsonDocument.Parse(await docker.Http.GetStringAsync($"/containers/{id}/json", cancellationToken));
                messages.Add(StateMessage(inspect.RootElement, now));
                if (inspect.RootElement.GetProperty("Image").GetString() is { } imageId)
                    _imageIds[id] = imageId;
            }
            catch (HttpRequestException)
            {
                // Removed between listing and inspecting
            }
        }
        return messages;
    }

    public static DockerMessage StateMessage(JsonElement inspect, DateTimeOffset now)
    {
        var name = (inspect.GetProperty("Name").GetString() ?? "").TrimStart('/');
        var state = inspect.GetProperty("State");
        var config = inspect.GetProperty("Config");

        var attributes = new Dictionary<string, Value>(StringComparer.Ordinal);
        if (config.TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object)
            foreach (var label in labels.EnumerateObject())
                attributes[label.Name] = Value.String(label.Value.GetString());

        attributes["name"] = Value.String(name);
        attributes["image"] = Value.String(config.TryGetProperty("Image", out var image) ? image.GetString() : null);
        attributes["imageId"] = Value.String(inspect.GetProperty("Image").GetString());
        attributes["status"] = Value.String(state.GetProperty("Status").GetString());
        attributes["health"] = Value.String(state.TryGetProperty("Health", out var health) && health.ValueKind == JsonValueKind.Object
            ? health.GetProperty("Status").GetString()
            : "none");
        attributes["exitCode"] = Value.String(state.GetProperty("ExitCode").GetInt32().ToString(CultureInfo.InvariantCulture));
        attributes["synthetic"] = Value.String("true");

        var raw = Value.Record(new Dictionary<string, Value>
        {
            ["Type"] = Value.String("container"),
            ["Action"] = Value.String("state"),
            ["Actor"] = Value.Record(new Dictionary<string, Value>
            {
                ["ID"] = Value.String(inspect.GetProperty("Id").GetString()),
                ["Attributes"] = Value.Record(attributes),
            }),
        });
        return new DockerMessage(name, raw, now);
    }

    private static Value WithAttribute(Value raw, string name, Value value)
    {
        var actor = new Dictionary<string, Value>(raw.Field("Actor").AsRecord, StringComparer.Ordinal);
        var attributes = actor.TryGetValue("Attributes", out var existing) && existing.Kind == ValueKind.Record
            ? new Dictionary<string, Value>(existing.AsRecord, StringComparer.Ordinal)
            : new Dictionary<string, Value>(StringComparer.Ordinal);
        attributes[name] = value;
        actor["Attributes"] = Value.Record(attributes);
        var root = new Dictionary<string, Value>(raw.AsRecord, StringComparer.Ordinal) { ["Actor"] = Value.Record(actor) };
        return Value.Record(root);
    }

    // timeNano when present; the database stores microseconds, so finer parts are dropped
    private DateTimeOffset EventTime(JsonElement root)
    {
        if (root.TryGetProperty("timeNano", out var nano) && nano.ValueKind == JsonValueKind.Number)
            return Truncate(DateTimeOffset.UnixEpoch.AddTicks(nano.GetInt64() / 100));
        if (root.TryGetProperty("time", out var seconds) && seconds.ValueKind == JsonValueKind.Number)
            return DateTimeOffset.FromUnixTimeSeconds(seconds.GetInt64());
        return Truncate(time.GetUtcNow());
    }

    private static DateTimeOffset Truncate(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);
}
