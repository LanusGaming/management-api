using Management.Api.Plugins.Language;

namespace Management.Api.Tests.Language;

// Names and events an expression can see in a test
internal sealed class TestScope : ICheckScope
{
    public Dictionary<string, StaticType> Names { get; } = new();
    public Dictionary<string, StaticType> Events { get; } = new();
    public bool WindowsAllowed { get; set; } = true;

    public StaticType? Identifier(string name) => Names.GetValueOrDefault(name);
    public StaticType? Event(string name) => Events.GetValueOrDefault(name);
    public IEnumerable<string> KnownNames => Names.Keys.Concat(Events.Keys);

    public CheckResult Check(string expression) => Checker.Check(Parser.ParseExpression(expression), this);
}

internal sealed class TestContext : IEvaluationContext
{
    public Dictionary<string, Value> Names { get; } = new();
    public Func<WindowFunction, TimeSpan, string, Value> Windows { get; set; } = (_, _, _) => Value.Null;
    public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    public Value Identifier(string name) => Names.GetValueOrDefault(name) ?? Value.Null;
    public Value Window(WindowFunction function, TimeSpan duration, string eventName) => Windows(function, duration, eventName);

    public Value Eval(string expression) => Evaluator.Evaluate(Parser.ParseExpression(expression), this);
}

internal static class Helpers
{
    public static StaticType RecordType(params (string Name, StaticType Type)[] fields) =>
        StaticType.Record(fields.ToDictionary(f => f.Name, f => f.Type));

    public static Value RecordValue(params (string Name, Value Value)[] fields) =>
        Value.Record(fields.ToDictionary(f => f.Name, f => f.Value));

    // Shows the structure of a parsed expression, e.g. (&& a (! b))
    public static string Print(Expr expr) => expr switch
    {
        LiteralExpr literal => literal.Value.ToString(),
        IdentifierExpr identifier => identifier.Name,
        MemberExpr member => $"{Print(member.Target)}.{member.Member}",
        IndexExpr index => $"{Print(index.Target)}[{Print(index.Index)}]",
        UnaryExpr unary => $"({Checker.Symbol(unary.Operator)} {Print(unary.Operand)})",
        BinaryExpr binary => $"({Checker.Symbol(binary.Operator)} {Print(binary.Left)} {Print(binary.Right)})",
        CallExpr call => $"{call.Function}({string.Join(", ", call.Arguments.Select(Print))})",
        _ => "?"
    };

    public static string Parse(string expression) => Print(Parser.ParseExpression(expression));

    public static LanguageException ParseError(string expression) =>
        Assert.Throws<LanguageException>(() => Parser.ParseExpression(expression));
}
