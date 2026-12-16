using Management.Api.Features.Shared;

namespace Management.Api.Features.Users;

// Protection against other sites using your session (CSRF, docs/api.md section 3). The browser
// attaches the session cookie to requests that any page of *.patrick-dev.net triggers, and
// SameSite=Strict doesn't stop that (they count as the same site). But the browser also sends the
// page's address as the Origin header, which a page can't fake. So requests that change something
// and carry a session (or log in) must come from the address the request went to.
// Webhooks and other callers without a session cookie are not affected.
public sealed class OriginCheck(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IProblemDetailsService problems)
    {
        var request = context.Request;
        var changes = !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method));
        var withSession = request.Cookies.ContainsKey(SessionService.CookieName)
                          || request.Path.StartsWithSegments("/api/user/login");

        if (changes && withSession && !SameOrigin(request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await problems.WriteAsync(new ProblemDetailsContext
            {
                HttpContext = context,
                ProblemDetails = Problems.Create(403, "Requests that change something must come from the dashboard itself"),
            });
            return;
        }

        await next(context);
    }

    // The Origin header names the same host (and port) the request was sent to
    public static bool SameOrigin(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
        && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
}
