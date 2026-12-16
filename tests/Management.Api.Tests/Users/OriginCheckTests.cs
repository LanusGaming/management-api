using System.Text.Json;
using Management.Api.Features.Shared;
using Management.Api.Features.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Management.Api.Tests.Users;

public class OriginCheckTests
{
    private static async Task<(int Status, bool Passed, JsonElement? Body)> Run(string method, string path, string? origin, bool withCookie)
    {
        var services = new ServiceCollection().AddLogging()
            .AddProblemDetails(options => options.CustomizeProblemDetails = Problems.Complete)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString("dashboard.patrick-dev.net");
        if (origin is not null)
            context.Request.Headers.Origin = origin;
        if (withCookie)
            context.Request.Headers.Cookie = "session=abc";
        context.Response.Body = new MemoryStream();

        var passed = false;
        await new OriginCheck(_ =>
        {
            passed = true;
            return Task.CompletedTask;
        }).InvokeAsync(context, services.GetRequiredService<IProblemDetailsService>());

        JsonElement? body = null;
        if (context.Response.Body.Length > 0)
        {
            context.Response.Body.Position = 0;
            body = (await JsonDocument.ParseAsync(context.Response.Body)).RootElement;
        }
        return (context.Response.StatusCode, passed, body);
    }

    [Fact]
    public async Task Changes_with_a_session_must_come_from_the_dashboard()
    {
        Assert.True((await Run("POST", "/api/states/1/end", "https://dashboard.patrick-dev.net", withCookie: true)).Passed);

        var (status, passed, body) = await Run("POST", "/api/states/1/end", "https://jellyfin.patrick-dev.net", withCookie: true);
        Assert.False(passed);
        Assert.Equal(403, status);
        Assert.Equal("/problems/forbidden", body!.Value.GetProperty("type").GetString());
        Assert.True(body.Value.TryGetProperty("traceId", out _));

        Assert.False((await Run("DELETE", "/api/users/2", null, withCookie: true)).Passed);
    }

    [Fact]
    public async Task Logging_in_must_come_from_the_dashboard_too()
    {
        Assert.False((await Run("POST", "/api/user/login", "https://evil.example", withCookie: false)).Passed);
        Assert.True((await Run("POST", "/api/user/login", "https://dashboard.patrick-dev.net", withCookie: false)).Passed);
    }

    [Fact]
    public async Task Reading_and_callers_without_a_session_are_not_checked()
    {
        Assert.True((await Run("GET", "/api/containers", "https://jellyfin.patrick-dev.net", withCookie: true)).Passed);
        Assert.True((await Run("POST", "/api/hooks/backrest/backrest/backup", null, withCookie: false)).Passed); // webhooks
    }

    [Theory]
    [InlineData("https://dashboard.patrick-dev.net", "dashboard.patrick-dev.net", true)]
    [InlineData("http://localhost:5173", "localhost:5173", true)]
    [InlineData("http://localhost:5173", "localhost:8080", false)]
    [InlineData("https://dashboard.patrick-dev.net.evil.example", "dashboard.patrick-dev.net", false)]
    [InlineData("null", "dashboard.patrick-dev.net", false)]
    public void Same_origin_means_the_same_host_and_port(string origin, string host, bool same)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Origin = origin;
        context.Request.Host = new HostString(host);

        Assert.Equal(same, OriginCheck.SameOrigin(context.Request));
    }
}
