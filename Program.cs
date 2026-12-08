using Management.Api.Data;
using Management.Api.DTOs;
using Management.Api.Notifier;
using Management.Api.Plugins.Hosting;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Sources;
using Management.Api.Plugins.Storage;
using Management.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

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
builder.Services.AddSingleton<Broadcaster<EventStreamItem>>();
builder.Services.AddSingleton<IEventSubscriber, EventStream>();

// Notifications (docs/plugins.md, section 6)
builder.Services.AddSingleton<INotificationStore, DatabaseNotificationStore>();
builder.Services.AddSingleton<INotificationSender, NtfySender>();
builder.Services.AddSingleton<INotificationSender, EmailSender>();
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddSingleton<IEventSubscriber>(services => services.GetRequiredService<NotificationService>());
builder.Services.AddHostedService(services => services.GetRequiredService<NotificationService>());
builder.Services.AddHostedService(services => services.GetRequiredService<PluginHost>());

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = builder.Configuration["Jwt:Authority"];
        options.RequireHttpsMetadata = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = builder.Configuration["Jwt:Authority"],
            ValidateAudience = false,
            ClockSkew = TimeSpan.Zero
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                if ((ctx.Request.Path.StartsWithSegments("/api/containers/stream")
                        || ctx.Request.Path.StartsWithSegments("/api/host/stream")
                        || ctx.Request.Path.StartsWithSegments("/api/events/stream"))
                    && ctx.Request.Query.TryGetValue("access_token", out var token))
                {
                    ctx.Token = token;
                }
                return Task.CompletedTask;
            }
        };
    });

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();



using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    // Migrations copy whole history tiers (millions of rows), which can take longer than the 30 s default
    db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
    db.Database.Migrate();
}

app.Run();