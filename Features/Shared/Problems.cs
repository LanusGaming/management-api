using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Management.Api.Features.Shared;

// Error responses as RFC 9457 problem details (docs/api.md, sections 2 and 9). Extra data are named
// fields per type; every error carries the traceId of its request.
public static class Problems
{
    private static readonly Dictionary<int, (string Type, string Title)> Kinds = new()
    {
        [400] = ("/problems/invalid-input", "Invalid input"),
        [401] = ("/problems/not-logged-in", "Not logged in"),
        [403] = ("/problems/forbidden", "Forbidden"),
        [404] = ("/problems/not-found", "Not found"),
        [409] = ("/problems/conflict", "Conflict"),
        [429] = ("/problems/too-many-requests", "Too many requests"),
        [500] = ("/problems/server-error", "Server error"),
    };

    public static ProblemDetails Create(int status, string detail, IDictionary<string, object?>? fields = null)
    {
        var problem = new ProblemDetails { Status = status, Detail = detail };
        if (fields is not null)
            foreach (var (name, value) in fields)
                problem.Extensions[name] = value;
        return problem;
    }

    public static ProblemDetails InvalidInput(string detail, Dictionary<string, string[]> errors) =>
        Create(400, detail, new Dictionary<string, object?> { ["errors"] = errors });

    // As an MVC result. Written by ASP.NET's problem details service, like every other problem, so it
    // gets the same completion (Complete below) and content type (application/problem+json).
    public static IActionResult ToResult(this ProblemDetails problem) => new ProblemResult(problem);

    private sealed class ProblemResult(ProblemDetails problem) : IActionResult
    {
        public async Task ExecuteResultAsync(ActionContext context)
        {
            var http = context.HttpContext;
            http.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
            await http.RequestServices.GetRequiredService<IProblemDetailsService>()
                .WriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem });
        }
    }

    // Applied to every problem the API writes, also ASP.NET's own (validation errors, unhandled
    // exceptions): our type and title for the status, and the traceId
    public static void Complete(ProblemDetailsContext context)
    {
        var problem = context.ProblemDetails;
        var status = problem.Status ?? context.HttpContext.Response.StatusCode;
        if (Kinds.TryGetValue(status, out var kind) && (problem.Type is null || problem.Type.StartsWith("https://")))
        {
            problem.Type = kind.Type;
            problem.Title = kind.Title;
        }
        problem.Extensions["traceId"] = Activity.Current?.Id ?? context.HttpContext.TraceIdentifier;
    }
}
