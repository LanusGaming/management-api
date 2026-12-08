using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Management.Api.Plugins.Language;

public enum WindowFunction { Within, Count, First, Last }

// The functions of the language. The four window functions (within, count, first, last) need the event
// history and are handled by the checker and evaluator themselves; everything else is defined here.
public static class Functions
{
    public static readonly IReadOnlyDictionary<string, WindowFunction> Windows = new Dictionary<string, WindowFunction>
    {
        ["within"] = WindowFunction.Within,
        ["count"] = WindowFunction.Count,
        ["first"] = WindowFunction.First,
        ["last"] = WindowFunction.Last,
    };

    public static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    // Argument kinds per position (Any = not checked); the last entry repeats for variadic functions.
    // PropagatesNull: the result is null when any argument is null.
    internal sealed record Definition(
        int MinArguments,
        int MaxArguments,
        TypeKind[] ArgumentKinds,
        bool PropagatesNull,
        Func<IReadOnlyList<StaticType>, StaticType> ResultType,
        Func<IReadOnlyList<Value>, Value> Invoke);

    internal static readonly IReadOnlyDictionary<string, Definition> All = new Dictionary<string, Definition>
    {
        ["now"] = new(0, 0, [], false, _ => StaticType.Time, _ => throw new InvalidOperationException("now() is evaluated by the evaluator")),
        ["int"] = new(1, 1, [TypeKind.Any], true, _ => StaticType.Number, a => ToNumber(a[0], truncate: true)),
        ["float"] = new(1, 1, [TypeKind.Any], true, _ => StaticType.Number, a => ToNumber(a[0], truncate: false)),
        ["string"] = new(1, 1, [TypeKind.Any], false, _ => StaticType.String, a => Value.String(ToText(a[0]))),
        ["choose"] = new(3, 3, [TypeKind.Any], false, a => CommonType([a[1], a[2]]),
            _ => throw new InvalidOperationException("choose() is evaluated by the evaluator")),
        ["length"] = new(1, 1, [TypeKind.Any], true, _ => StaticType.Number, a => a[0].Kind switch
        {
            ValueKind.List => Value.Number(a[0].AsList.Count),
            ValueKind.String => Value.Number(a[0].AsString.Length),
            _ => Value.Null
        }),
        ["join"] = new(2, 2, [TypeKind.List, TypeKind.String], true, _ => StaticType.String, a =>
            a[0].Kind == ValueKind.List && a[1].Kind == ValueKind.String
                ? Value.String(string.Join(a[1].AsString, a[0].AsList.Select(item => item.IsNull ? "" : ToText(item))))
                : Value.Null),
        ["coalesce"] = new(1, int.MaxValue, [TypeKind.Any], false, CommonType, a => a.FirstOrDefault(v => !v.IsNull) ?? Value.Null),
        ["before"] = new(2, 2, [TypeKind.String, TypeKind.String], true, _ => StaticType.String, a => Text(a, (s, sep) =>
        {
            var index = s.IndexOf(sep, StringComparison.Ordinal);
            return Value.String(index < 0 ? s : s[..index]);
        })),
        ["after"] = new(2, 2, [TypeKind.String, TypeKind.String], true, _ => StaticType.String, a => Text(a, (s, sep) =>
        {
            var index = s.IndexOf(sep, StringComparison.Ordinal);
            return index < 0 ? Value.Null : Value.String(s[(index + sep.Length)..]);
        })),
        ["contains"] = new(2, 2, [TypeKind.String, TypeKind.String], true, _ => StaticType.Bool,
            a => Text(a, (s, part) => Value.Bool(s.Contains(part, StringComparison.Ordinal)))),
        ["starts_with"] = new(2, 2, [TypeKind.String, TypeKind.String], true, _ => StaticType.Bool,
            a => Text(a, (s, part) => Value.Bool(s.StartsWith(part, StringComparison.Ordinal)))),
        ["ends_with"] = new(2, 2, [TypeKind.String, TypeKind.String], true, _ => StaticType.Bool,
            a => Text(a, (s, part) => Value.Bool(s.EndsWith(part, StringComparison.Ordinal)))),
        ["lower"] = new(1, 1, [TypeKind.String], true, _ => StaticType.String, a => Text(a[0], s => s.ToLowerInvariant())),
        ["upper"] = new(1, 1, [TypeKind.String], true, _ => StaticType.String, a => Text(a[0], s => s.ToUpperInvariant())),
        ["trim"] = new(1, 1, [TypeKind.String], true, _ => StaticType.String, a => Text(a[0], s => s.Trim())),
        ["matches"] = new(2, 2, [TypeKind.String, TypeKind.String], true, _ => StaticType.Bool,
            a => Text(a, (s, pattern) => Value.Bool(Regex(pattern).IsMatch(s)))),
        ["capture"] = new(3, 3, [TypeKind.String, TypeKind.String, TypeKind.Any], true, _ => StaticType.String, Capture),
    };

    public static bool Exists(string name) => All.ContainsKey(name) || Windows.ContainsKey(name);

    public static IEnumerable<string> Names => All.Keys.Concat(Windows.Keys);

    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new();

    // Compiled once per pattern; throws ArgumentException for an invalid pattern
    public static Regex Regex(string pattern) =>
        RegexCache.GetOrAdd(pattern, p => new Regex(p, RegexOptions.CultureInvariant, RegexTimeout));

    private static StaticType CommonType(IReadOnlyList<StaticType> types)
    {
        var known = types.Where(t => t.Kind != TypeKind.Null).ToList();
        return known.Count > 0 && known.All(t => t.Kind == known[0].Kind && t.Kind != TypeKind.Record)
            ? known[0]
            : StaticType.Any;
    }

    private static Value ToNumber(Value value, bool truncate)
    {
        double? number = value.Kind switch
        {
            ValueKind.Number => value.AsNumber,
            ValueKind.String when double.TryParse(value.AsString.Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
        return number is { } n ? Value.Number(truncate ? Math.Truncate(n) : n) : Value.Null;
    }

    public static string ToText(Value value) => value.Kind switch
    {
        ValueKind.Null => "null",
        ValueKind.String => value.AsString,
        ValueKind.Time => value.AsTime.ToString("O", CultureInfo.InvariantCulture),
        _ => ValueFormatter.Format(value, TimeZoneInfo.Utc, DateTimeOffset.MinValue)
    };

    private static Value Text(Value value, Func<string, string> f) =>
        value.Kind == ValueKind.String ? Value.String(f(value.AsString)) : Value.Null;

    private static Value Text(IReadOnlyList<Value> a, Func<string, string, Value> f) =>
        a[0].Kind == ValueKind.String && a[1].Kind == ValueKind.String ? f(a[0].AsString, a[1].AsString) : Value.Null;

    private static Value Capture(IReadOnlyList<Value> a)
    {
        if (a[0].Kind != ValueKind.String || a[1].Kind != ValueKind.String)
            return Value.Null;

        var match = Regex(a[1].AsString).Match(a[0].AsString);
        if (!match.Success)
            return Value.Null;

        var group = a[2].Kind switch
        {
            ValueKind.Number => match.Groups[(int)a[2].AsNumber],
            ValueKind.String => match.Groups[a[2].AsString],
            _ => null
        };
        return group is { Success: true } ? Value.String(group.Value) : Value.Null;
    }
}
