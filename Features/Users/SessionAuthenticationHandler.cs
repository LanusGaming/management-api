using System.Security.Claims;
using System.Text.Encodings.Web;
using Management.Api.Features.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Management.Api.Features.Users;

// ASP.NET's login check for every request: reads the session cookie and, if the session is valid,
// sets the user. [Authorize] on a controller then lets the request through or answers 401.
public sealed class SessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    SessionService sessions,
    IProblemDetailsService problems)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Session";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.TryGetValue(SessionService.CookieName, out var token) || string.IsNullOrEmpty(token))
            return AuthenticateResult.NoResult();

        if (await sessions.ValidateAsync(token) is not { } userId)
            return AuthenticateResult.Fail("The session has ended");

        // Only the id: name and role are looked up where they're needed
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    // Not logged in (or the session has ended): 401 as a problem
    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        Write(StatusCodes.Status401Unauthorized, "Log in first, or log in again: the session has ended");

    // Logged in, but not allowed (e.g. not an admin)
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        Write(StatusCodes.Status403Forbidden, "You are not allowed to do this");

    private async Task Write(int status, string detail)
    {
        Response.StatusCode = status;
        await problems.WriteAsync(new ProblemDetailsContext { HttpContext = Context, ProblemDetails = Problems.Create(status, detail) });
    }
}

public static class ClaimsPrincipalExtensions
{
    // The logged-in user's id, in endpoints with [Authorize]
    public static long UserId(this ClaimsPrincipal user) => long.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
