using System.Text.Json;

namespace Management.Api.Features.Shared;

// Writing Server-Sent Events (docs/api.md, section 8)
public static class Sse
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);

    // Headers, sent right away so the client knows the stream is open. The comment line after them matters:
    // the nginx proxies in front hold the headers back until the first bytes of the body, which on a quiet
    // events stream would be the first ping, 15 s later.
    public static async Task StartAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        response.Headers.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no"; // tells nginx not to buffer
        await response.WriteAsync(": connected\n\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    public static async Task WriteAsync<T>(HttpResponse response, string eventName, T data, CancellationToken cancellationToken)
    {
        await response.WriteAsync($"event: {eventName}\ndata: {JsonSerializer.Serialize(data, Json)}\n\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    // A comment line: keeps idle connections open through proxies, ignored by EventSource
    public static async Task PingAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        await response.WriteAsync(": ping\n\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }
}
