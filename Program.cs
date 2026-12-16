using Management.Api.Data;
using Management.Api.DTOs;
using Management.Api.Notifier;
using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Sources;
using Management.Api.Plugins.Storage;
using Management.Api.Services;
using System.Threading.RateLimiting;
using Management.Api.Features.Events;
using Management.Api.Features.Shared;
using Management.Api.Features.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// No controller takes form data. Without these factories MVC never reads a form body by itself, so webhook
// sources get the body unread (and too large bodies get a proper 413)
builder.Services.AddControllers(options =>
{
    options.ValueProviderFactories.RemoveType<FormValueProviderFactory>();
    options.ValueProviderFactories.RemoveType<FormFileValueProviderFactory>();
    options.ValueProviderFactories.RemoveType<JQueryFormValueProviderFactory>();
});

builder.Services.AddDbContext<AppDbContext>(options =>
   options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddSingleton<Broadcaster<List<ContainerSummary>>>();
builder.Services.AddSingleton<Broadcaster<HostSummary>>();
builder.Services.AddSingleton<FileIoReader>();
builder.Services.AddHostedService<MetricsCollector>();
builder.Services.AddHostedService<HostMetricsCollector>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DockerClient>();

// Plugins (docs/plugins.md)
builder.Services.AddSingleton<DatabaseEventStore>();
builder.Services.AddSingleton<IEventStore>(services => services.GetRequiredService<DatabaseEventStore>());
builder.Services.AddSingleton<IDockerEvents, DockerEventStream>();
builder.Services.AddSingleton<PluginHost>();
// Everything /api/events/stream sends: plugin events, problems ending, container changes
builder.Services.AddSingleton<Broadcaster<EventItem>>();
builder.Services.AddSingleton<IEventSubscriber, PluginEventFeed>();
builder.Services.AddHostedService<ContainerChangeFeed>();

// Notifications (docs/plugins.md, section 6)
builder.Services.AddSingleton<INotificationStore, DatabaseNotificationStore>();
builder.Services.AddSingleton<INotificationSender, NtfySender>();
builder.Services.AddSingleton<INotificationSender, EmailSender>();
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddSingleton<IEventSubscriber>(services => services.GetRequiredService<NotificationService>());
builder.Services.AddHostedService(services => services.GetRequiredService<NotificationService>());
builder.Services.AddHostedService(services => services.GetRequiredService<PluginHost>());

// Logins: sessions in a cookie (docs/api.md, section 3)
builder.Services.AddSingleton<SessionService>();
builder.Services.AddHostedService<SessionCleanup>();
builder.Services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(SessionAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization();

// Errors as RFC 9457 problem details (docs/api.md, section 2)
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = Problems.Complete);

// The browser's address, not the proxies': requests pass SWAG and the dashboard's nginx, which both add
// it to X-Forwarded-For. Only addresses from Docker's networks are trusted to have set that header.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
    options.ForwardLimit = 2;
    options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("172.16.0.0/12"));
});

// At most 10 login attempts per minute and address
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(UserController.LoginRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    options.OnRejected = async (context, _) =>
    {
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? (int)Math.Ceiling(wait.TotalSeconds) : 60;
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString();
        await context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context.HttpContext,
            ProblemDetails = Problems.Create(429, "Too many login attempts; try again in a minute",
                new Dictionary<string, object?> { ["retryAfterSeconds"] = retryAfter }),
        });
    };
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();   // unhandled exceptions become a 500 problem (details only in the log)
app.UseStatusCodePages();    // empty error answers (e.g. an unknown path) get a problem body
app.UseMiddleware<OriginCheck>();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();



using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    // Migrations copy whole history tiers (millions of rows), which can take longer than the 30 s default
    db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
    db.Database.Migrate();
}

// Before the first request: from now on a session that isn't in memory is invalid
await app.Services.GetRequiredService<SessionService>().LoadAsync();

app.Run();