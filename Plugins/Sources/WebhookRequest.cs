using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Management.Api.Plugins.Language;
using Microsoft.AspNetCore.WebUtilities;

namespace Management.Api.Plugins.Sources;

// The webhook source type's side of an HTTP request (docs/plugins.md, 3.3): checks the token and turns the
// request into the raw input `request`. Shared by the real endpoint and the test endpoint.
public static class WebhookRequest
{
    public const int MaxBodyBytes = 1024 * 1024;

    // Headers that never reach plugins: credentials
    private static readonly HashSet<string> HiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "cookie", "proxy-authorization",
    };

    // The token as Bearer, as the password of Basic auth (any user name), or as ?token=
    public static bool Authorized(HttpRequest request, string? expected)
    {
        if (string.IsNullOrEmpty(expected))
            return false;

        string? given = null;
        var authorization = request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            given = authorization["Bearer ".Length..].Trim();
        else if (authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization["Basic ".Length..].Trim()));
                var colon = decoded.IndexOf(':');
                given = colon < 0 ? null : decoded[(colon + 1)..];
            }
            catch (FormatException)
            {
            }
        }
        else if (request.Query.TryGetValue("token", out var query))
            given = query.ToString();

        return given is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));
    }

    // { method, content_type, headers, query, text, body }; body is parsed JSON, form fields, or null
    public static async Task<Value> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(cancellationToken);
        var contentType = request.ContentType ?? "";

        var body = Value.Null;
        var trimmed = text.TrimStart();
        if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                body = Value.FromJson(document.RootElement);
            }
            catch (JsonException)
            {
            }
        }
        else if (contentType.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            body = Fields(QueryHelpers.ParseQuery(text));

        var headers = new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (var (name, values) in request.Headers)
            if (!HiddenHeaders.Contains(name))
                headers[name.ToLowerInvariant()] = Value.String(values.ToString());

        var query = Fields(request.Query.Where(q => !q.Key.Equals("token", StringComparison.OrdinalIgnoreCase)));

        return Value.Record(new Dictionary<string, Value>(StringComparer.Ordinal)
        {
            ["method"] = Value.String(request.Method),
            ["content_type"] = Value.String(request.ContentType),
            ["headers"] = Value.Record(headers),
            ["query"] = query,
            ["text"] = Value.String(text),
            ["body"] = body,
        });
    }

    // Single values as text, repeated ones as a list of text
    private static Value Fields(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> pairs) =>
        Value.Record(pairs.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Count == 1
                ? Value.String(pair.Value[0])
                : Value.List(pair.Value.Select(Value.String).ToList()),
            StringComparer.Ordinal));
}
