using System.Text;
using System.Text.RegularExpressions;

namespace Management.Api.Features.Shared;

// A filter value where * stands for any text (docs/api.md, section 2): "plugin.*", "container.jelly*",
// or an exact value without a *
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

    // Empty = no filter: anything matches
    public static bool AnyMatches(Pattern[] patterns, string? value) =>
        patterns.Length == 0 || patterns.Any(p => p.Matches(value));
}
