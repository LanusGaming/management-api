using System.Net;
using System.Net.Http.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using Management.Api.Plugins.Loading;
using MimeKit;

namespace Management.Api.Notifier;

// Permanent = retrying won't help (not configured, rejected); otherwise it's retried (spec 6.4)
public sealed class NotificationException(string message, bool permanent) : Exception(message)
{
    public bool Permanent { get; } = permanent;
}

public interface INotificationSender
{
    NotificationChannel Channel { get; }
    Task SendAsync(OutgoingNotification notification, CancellationToken cancellationToken);
}

// ntfy's JSON publishing: works with any characters in title and message, unlike its headers
public sealed class NtfySender(IConfiguration configuration) : INotificationSender
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public NotificationChannel Channel => NotificationChannel.Ntfy;

    public async Task SendAsync(OutgoingNotification notification, CancellationToken cancellationToken)
    {
        var url = configuration["Notifications:Ntfy:Url"];
        var token = configuration["Notifications:Ntfy:Token"];
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token))
            throw new NotificationException("ntfy isn't configured (Notifications:Ntfy:Url and Token)", permanent: true);

        var body = new Dictionary<string, object?>
        {
            ["topic"] = notification.Topic ?? "server",
            ["title"] = notification.Title,
            ["message"] = notification.Body,
            ["priority"] = (int)(notification.Priority ?? NtfyPriority.Default),
            ["tags"] = new[] { Tag(notification) },
        };
        if (configuration["Notifications:ClickUrl"] is { Length: > 0 } click)
            body["click"] = click;

        using var request = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new("Bearer", token);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new NotificationException($"ntfy can't be reached: {e.Message}", permanent: false);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return;
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            var transient = response.StatusCode is HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            throw new NotificationException($"ntfy answered {(int)response.StatusCode}: {detail.Trim()}", permanent: !transient);
        }
    }

    // ntfy shows tags that are emoji short codes as emoji in front of the title
    private static string Tag(OutgoingNotification notification) => notification.Kind switch
    {
        NotificationKind.End => "white_check_mark",
        NotificationKind.Test => "test_tube",
        _ => notification.Severity switch
        {
            Severity.Critical => "rotating_light",
            Severity.Warning => "warning",
            _ => "information_source"
        }
    };
}

// Plain-text mail through the local relay (the smtp container)
public sealed class EmailSender(IConfiguration configuration) : INotificationSender
{
    public NotificationChannel Channel => NotificationChannel.Email;

    public async Task SendAsync(OutgoingNotification notification, CancellationToken cancellationToken)
    {
        var to = configuration["Notifications:Email:To"];
        if (string.IsNullOrEmpty(to))
            throw new NotificationException("email isn't configured (Notifications:Email:To)", permanent: true);

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(configuration["Notifications:Email:From"] ?? "Server monitoring <noreply@patrick-dev.net>"));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = notification.Title;
        message.Body = new TextPart("plain") { Text = notification.Body };
        if (notification.Important)
            message.Importance = MessageImportance.High;

        using var client = new SmtpClient { Timeout = 30_000 };
        try
        {
            await client.ConnectAsync(configuration["Notifications:Email:Host"] ?? "smtp",
                configuration.GetValue("Notifications:Email:Port", 25), SecureSocketOptions.None, cancellationToken);
            await client.SendAsync(message, cancellationToken);
            await client.DisconnectAsync(quit: true, cancellationToken);
        }
        catch (SmtpCommandException e)
        {
            // 5xx: rejected for good; 4xx: try again later
            throw new NotificationException($"the mail server refused: {e.Message}", permanent: (int)e.StatusCode >= 500);
        }
        catch (Exception e) when (e is not OperationCanceledException and not NotificationException)
        {
            throw new NotificationException($"the mail server can't be reached: {e.Message}", permanent: false);
        }
    }
}
