using System.Text;
using System.Text.RegularExpressions;

namespace Management.Api.Plugins.Loading;

// A plugin's own .env file: NAME=value lines, optional double quotes, # comment lines (spec 2)
public static partial class EnvFile
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex NamePattern();

    public static Dictionary<string, string> Parse(string text, string file, List<PluginError> errors)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = text.Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            var lineNumber = i + 1;
            var column = line.Length - trimmed.Length + 1;
            var equals = trimmed.IndexOf('=');
            if (equals < 0)
            {
                errors.Add(new PluginError(file, lineNumber, column, "expected NAME=value"));
                continue;
            }

            var name = trimmed[..equals].Trim();
            if (!NamePattern().IsMatch(name))
            {
                errors.Add(new PluginError(file, lineNumber, column,
                    $"'{name}' isn't a valid variable name (letters, digits and _, not starting with a digit)"));
                continue;
            }

            var raw = trimmed[(equals + 1)..].Trim();
            if (raw.StartsWith('"'))
            {
                if (Unquote(raw) is not { } value)
                {
                    errors.Add(new PluginError(file, lineNumber, column + equals + 1, "the double quotes aren't closed"));
                    continue;
                }
                variables[name] = value;
            }
            else
                variables[name] = raw;
        }

        return variables;
    }

    // "…" with \" and \\; null if the closing quote is missing or followed by more text
    private static string? Unquote(string raw)
    {
        var builder = new StringBuilder();
        for (var i = 1; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\\' && i + 1 < raw.Length && raw[i + 1] is '"' or '\\')
            {
                builder.Append(raw[++i]);
                continue;
            }
            if (c == '"')
                return i == raw.Length - 1 ? builder.ToString() : null;
            builder.Append(c);
        }
        return null;
    }

    [GeneratedRegex(@"\$\{([^}]*)\}")]
    private static partial Regex VariablePattern();

    // Replaces ${NAME}; unknown or malformed names are reported and left as they are
    public static string Substitute(string text, IReadOnlyDictionary<string, string> variables, Action<string> error) =>
        VariablePattern().Replace(text, match =>
        {
            var name = match.Groups[1].Value;
            if (variables.TryGetValue(name, out var value))
                return value;
            error(variables.Count == 0
                ? $"unknown variable '{name}': this plugin has no .env file"
                : $"unknown variable '{name}' (not in this plugin's .env)");
            return match.Value;
        });

    public static bool ContainsVariable(string text) => text.Contains("${", StringComparison.Ordinal);
}
