using System.Text;
using System.Text.RegularExpressions;

namespace Management.Api.Features.Shared;

// A filter value where * stands for any text, dots included (docs/api.md, section 2): "plugin.*",
// "container.*.cpu.percent", or an exact value without a *
public sealed class Pattern
{
    private readonly Regex _regex;

    private Pattern(string text)
    {
        Text = text;
        _regex = new Regex("^" + Regex.Escape(text).Replace(@"\*", ".*") + "$", RegexOptions.CultureInvariant);
    }

    public string Text { get; }

    public static Pattern Parse(string text) => new(text);

    public static Pattern[] ParseAll(IEnumerable<string>? texts) =>
        texts?.Where(t => t.Length > 0).Select(Parse).ToArray() ?? [];

    public bool Matches(string? value) => value is not null && _regex.IsMatch(value);

    // For SQL LIKE (backslash is Postgres' default escape character)
    public string ToLike()
    {
        var like = new StringBuilder();
        foreach (var c in Text)
            like.Append(c switch
            {
                '*' => "%",
                '%' or '_' or '\\' => "\\" + c,
                _ => c.ToString(),
            });
        return like.ToString();
    }

    // Whether some value starting with `prefix` (or ending with `suffix`) could match. Used to skip
    // queries that can't find anything; a wrong "true" only costs a query.
    public bool CanStartWith(string prefix)
    {
        var start = Text.Split('*')[0]; // every match starts with this
        return start.StartsWith(prefix, StringComparison.Ordinal) || (Text.Contains('*') && prefix.StartsWith(start, StringComparison.Ordinal));
    }

    public bool CanEndWith(string suffix)
    {
        var end = Text.Split('*')[^1]; // every match ends with this
        return end.EndsWith(suffix, StringComparison.Ordinal) || (Text.Contains('*') && suffix.EndsWith(end, StringComparison.Ordinal));
    }

    // Empty = no filter: anything matches
    public static bool AnyMatches(Pattern[] patterns, string? value) =>
        patterns.Length == 0 || patterns.Any(p => p.Matches(value));
}
