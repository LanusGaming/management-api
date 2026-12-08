using System.Net.Sockets;

namespace Management.Api.Services;

// HTTP over Docker's unix socket, shared by the metrics collector and the plugin event stream
public sealed class DockerClient : IDisposable
{
    private readonly SocketsHttpHandler _handler;

    public DockerClient(IConfiguration configuration)
    {
        var socketPath = configuration["Docker:SocketPath"] ?? "/var/run/docker.sock";
        _handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
        };

        // The base address is required but not used: every request goes over the socket
        Http = new HttpClient(_handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost") };
        Streaming = new HttpClient(_handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://localhost"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    // Normal requests (100 s timeout)
    public HttpClient Http { get; }

    // Long-lived streams such as /events
    public HttpClient Streaming { get; }

    public void Dispose()
    {
        Http.Dispose();
        Streaming.Dispose();
        _handler.Dispose();
    }
}
