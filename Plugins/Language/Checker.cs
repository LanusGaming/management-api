namespace Management.Api.Plugins.Language;

// What a checker needs to know about the place an expression is used in
public interface ICheckScope
{
    // Type of a bare name (a trigger, the raw input variable, a data field in a message); null if unknown
    StaticType? Identifier(string name);

    // Type of an event usable in within/count/first/last; null if there is no such event
    StaticType? Event(string name);

    // Window functions only make sense in events (not in source data mappings)
    bool WindowsAllowed { get; }

    // Names offered as suggestions when a name is unknown
    IEnumerable<string> KnownNames { get; }

    // A better message than "unknown name" for names that exist but can't be used here
    string? Explain(string name) => null;
}

// A use of within/count/first/last. Duration is the constant window: negative looks into the past,
// positive into the future.
public sealed record WindowUse(WindowFunction Function, TimeSpan Duration, string Event, TextPosition Position);

public sealed record CheckResult(StaticType Type, IReadOnlyList<WindowUse> Windows, IReadOnlyList<Diagnostic> Errors)
{
    public bool Ok => Errors.Count == 0;

    // The longest future window, or zero; a condition with future windows is decided this long after its trigger
    public TimeSpan Delay => Windows.Select(w => w.Duration).Where(d => d > TimeSpan.Zero).DefaultIfEmpty().Max();
}

// Load-time checks: every name is resolved and every operation is checked against the types that are
// known. Raw input is `Any`, so only declared data gets the full checks.
public static class Checker
{
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);

    public static CheckResult Check(Expr expr, ICheckScope scope)
    {
        var state = new State(scope);
        var type = state.Visit(expr);
        return new CheckResult(type, state.Windows, state.Errors);
    }

    // Checks that an expression can be used as a condition (`if`)
    public static CheckResult CheckCondition(Expr expr, ICheckScope scope)
    {
        var result = Check(expr, scope);
        if (result.Type.IsKnown && result.Type.Kind != TypeKind.Bool)
        {
            var errors = result.Errors.Append(new Diagnostic(
                $"a condition must be true or false, but this is {result.Type.Describe()}", expr.Position)).ToList();
            return result with { Errors = errors };
        }
        return result;
    }

    private sealed class State(ICheckScope scope)
    {
        public readonly List<WindowUse> Windows = [];
        public readonly List<Diagnostic> Errors = [];

        private StaticType Error(string message, TextPosition position)
        {
            Errors.Add(new Diagnostic(message, position));
            return StaticType.Any;
        }

        public StaticType Visit(Expr expr) => expr switch
        {
            LiteralExpr literal => StaticType.Of(literal.Value.Kind),
            IdentifierExpr identifier => VisitIdentifier(identifier),
            MemberExpr member => VisitMember(member),
            IndexExpr index => VisitIndex(index),
            UnaryExpr unary => VisitUnary(unary),
            BinaryExpr binary => VisitBinary(binary),
            CallExpr call => VisitCall(call),
            _ => throw new InvalidOperationException($"unknown expression {expr.GetType().Name}")
        };

        private StaticType VisitIdentifier(IdentifierExpr identifier)
        {
            if (scope.Identifier(identifier.Name) is { } type)
                return type;

            if (Functions.Exists(identifier.Name))
                return Error($"there is no '{identifier.Name}' here; if you meant the function, call it with parentheses: {identifier.Name}(…)",
                    identifier.Position);

            return Error(scope.Explain(identifier.Name)
                ?? $"unknown name '{identifier.Name}'{Suggest(identifier.Name, scope.KnownNames)}", identifier.Position);
        }

        private StaticType VisitMember(MemberExpr member)
        {
            var target = Visit(member.Target);
            switch (target.Kind)
            {
                case TypeKind.Any:
                    return StaticType.Any;
                case TypeKind.Null:
                    return StaticType.Null;
                case TypeKind.Record when target.Fields is null:
                    return StaticType.Any;
                case TypeKind.Record:
                    if (target.Fields.TryGetValue(member.Member, out var field))
                        return field;
                    var fields = target.Fields.Keys.Order(StringComparer.Ordinal).ToList();
                    return Error(fields.Count == 0
                            ? $"'{Describe(member.Target)}' has no fields"
                            : $"'{Describe(member.Target)}' has no field '{member.Member}' (it has: {string.Join(", ", fields)})",
                        member.Position);
                default:
                    return Error($"'{Describe(member.Target)}' is {target.Describe()}, which has no fields", member.Position);
            }
        }

        private StaticType VisitIndex(IndexExpr index)
        {
            var target = Visit(index.Target);
            var position = Visit(index.Index);
            if (position.IsKnown && position.Kind != TypeKind.Number)
                Error($"a list index must be a number, but this is {position.Describe()}", index.Index.Position);

            return target.Kind switch
            {
                TypeKind.Any or TypeKind.List => StaticType.Any,
                TypeKind.Null => StaticType.Null,
                TypeKind.Record => Error($"'{Describe(index.Target)}' is an event; read its fields with '.', not '[…]'", index.Position),
                _ => Error($"'{Describe(index.Target)}' is {target.Describe()}, which can't be indexed with '[…]'", index.Position)
            };
        }

        private StaticType VisitUnary(UnaryExpr unary)
        {
            var operand = Visit(unary.Operand);
            if (unary.Operator == TokenKind.Bang)
            {
                if (operand.IsKnown && operand.Kind != TypeKind.Bool)
                    Error($"'!' needs true/false, but this is {operand.Describe()}", unary.Position);
                return StaticType.Bool;
            }

            if (operand.IsKnown && operand.Kind is not (TypeKind.Number or TypeKind.Duration))
                return Error($"'-' needs a number or a duration, but this is {operand.Describe()}", unary.Position);
            return operand.Kind == TypeKind.Null ? StaticType.Null : operand;
        }

        private StaticType VisitBinary(BinaryExpr binary)
        {
            var left = Visit(binary.Left);
            var right = Visit(binary.Right);
            var op = Symbol(binary.Operator);
            var bothKnown = left.IsKnown && right.IsKnown;

            switch (binary.Operator)
            {
                case TokenKind.AndAnd or TokenKind.OrOr:
                    if (left.IsKnown && left.Kind != TypeKind.Bool)
                        Error($"'{op}' needs true/false on its left, but this is {left.Describe()}", binary.Position);
                    if (right.IsKnown && right.Kind != TypeKind.Bool)
                        Error($"'{op}' needs true/false on its right, but this is {right.Describe()}", binary.Position);
                    return StaticType.Bool;

                case TokenKind.EqualEqual or TokenKind.BangEqual:
                    if (bothKnown && left.Kind != right.Kind)
                        Error($"{left.Describe()} is never equal to {right.Describe()}; convert one side first, e.g. with int() or string()",
                            binary.Position);
                    return StaticType.Bool;

                case TokenKind.Less or TokenKind.LessEqual or TokenKind.Greater or TokenKind.GreaterEqual:
                    foreach (var side in new[] { left, right })
                        if (side.IsKnown && side.Kind is not (TypeKind.Number or TypeKind.String or TypeKind.Duration or TypeKind.Time))
                            return Error($"'{op}' can't compare {side.Describe()}", binary.Position);
                    if (bothKnown && left.Kind != right.Kind)
                        Error($"'{op}' can't compare {left.Describe()} with {right.Describe()}", binary.Position);
                    return StaticType.Bool;

                case TokenKind.Plus or TokenKind.Minus:
                    return Arithmetic(binary, left, right, op, binary.Operator == TokenKind.Plus
                        ? [(TypeKind.Number, TypeKind.Number, StaticType.Number), (TypeKind.String, TypeKind.String, StaticType.String),
                           (TypeKind.Duration, TypeKind.Duration, StaticType.Duration), (TypeKind.Time, TypeKind.Duration, StaticType.Time),
                           (TypeKind.Duration, TypeKind.Time, StaticType.Time)]
                        : [(TypeKind.Number, TypeKind.Number, StaticType.Number), (TypeKind.Duration, TypeKind.Duration, StaticType.Duration),
                           (TypeKind.Time, TypeKind.Duration, StaticType.Time), (TypeKind.Time, TypeKind.Time, StaticType.Duration)]);

                default: // * / %
                    return Arithmetic(binary, left, right, op, [(TypeKind.Number, TypeKind.Number, StaticType.Number)]);
            }
        }

        private StaticType Arithmetic(BinaryExpr binary, StaticType left, StaticType right, string op,
            (TypeKind Left, TypeKind Right, StaticType Result)[] allowed)
        {
            if (left.Kind == TypeKind.Null || right.Kind == TypeKind.Null)
                return StaticType.Null;

            if (left.IsKnown && right.IsKnown)
            {
                foreach (var (l, r, result) in allowed)
                    if (left.Kind == l && right.Kind == r)
                        return result;
                return Error($"'{op}' can't combine {left.Describe()} and {right.Describe()}", binary.Position);
            }

            var kinds = allowed.Select(a => a.Left).Concat(allowed.Select(a => a.Right)).ToHashSet();
            foreach (var side in new[] { left, right })
                if (side.IsKnown && !kinds.Contains(side.Kind))
                    return Error($"'{op}' can't be used with {side.Describe()}", binary.Position);
            return StaticType.Any;
        }

        private StaticType VisitCall(CallExpr call)
        {
            if (Functions.Windows.TryGetValue(call.Function, out var window))
                return VisitWindow(call, window);

            if (!Functions.All.TryGetValue(call.Function, out var function))
                return Error($"unknown function '{call.Function}'{Suggest(call.Function, Functions.Names)}", call.Position);

            var count = call.Arguments.Count;
            if (count < function.MinArguments || count > function.MaxArguments)
            {
                var expected = function.MinArguments == function.MaxArguments
                    ? $"{function.MinArguments}"
                    : function.MaxArguments == int.MaxValue ? $"at least {function.MinArguments}"
                    : $"{function.MinArguments} to {function.MaxArguments}";
                foreach (var argument in call.Arguments)
                    Visit(argument);
                return Error($"{call.Function}() takes {expected} argument{(expected == "1" ? "" : "s")}, not {count}", call.Position);
            }

            var types = new List<StaticType>();
            for (var i = 0; i < count; i++)
            {
                var type = Visit(call.Arguments[i]);
                types.Add(type);
                var expectedKind = function.ArgumentKinds.Length == 0 ? TypeKind.Any
                    : function.ArgumentKinds[Math.Min(i, function.ArgumentKinds.Length - 1)];
                if (expectedKind != TypeKind.Any && type.IsKnown && type.Kind != expectedKind)
                    Error($"argument {i + 1} of {call.Function}() must be {StaticType.FromKind(expectedKind).Describe()}, but this is {type.Describe()}",
                        call.Arguments[i].Position);
            }

            if (call.Function is "matches" or "capture" && call.Arguments[1] is LiteralExpr { Value.Kind: ValueKind.String } pattern)
            {
                try
                {
                    Functions.Regex(pattern.Value.AsString);
                }
                catch (ArgumentException e)
                {
                    Error($"invalid regular expression: {e.Message}", pattern.Position);
                }
            }

            if (call.Function == "choose" && types[0].IsKnown && types[0].Kind != TypeKind.Bool)
                Error($"the first argument of choose() must be true or false, but this is {types[0].Describe()}", call.Arguments[0].Position);

            if (call.Function == "capture" && types[2].IsKnown && types[2].Kind is not (TypeKind.Number or TypeKind.String))
                Error("argument 3 of capture() must be a group number or a group name", call.Arguments[2].Position);

            return function.ResultType(types);
        }

        private StaticType VisitWindow(CallExpr call, WindowFunction window)
        {
            var name = call.Function;
            if (!scope.WindowsAllowed)
                return Error($"{name}() can only be used in events, not here", call.Position);

            if (call.Arguments.Count != 2)
                return Error($"{name}() takes 2 arguments: a duration and an event name, e.g. {name}(-30s, kill)", call.Position);

            var duration = ConstantDuration(call.Arguments[0]);
            if (duration is null)
                Error($"the first argument of {name}() must be a fixed duration like -30s or 10m", call.Arguments[0].Position);
            else if (duration == TimeSpan.Zero)
                Error($"the window of {name}() can't be 0; use a negative duration for the past, a positive one for the future",
                    call.Arguments[0].Position);
            else if (duration.Value.Duration() > MaxWindow)
                Error($"windows can reach at most 30 days, but this one is {ValueFormatter.FormatDuration(duration.Value.Duration())}",
                    call.Arguments[0].Position);

            StaticType? eventType = null;
            if (call.Arguments[1] is IdentifierExpr eventName)
            {
                eventType = scope.Event(eventName.Name);
                if (eventType is null)
                    Error($"unknown event '{eventName.Name}'{Suggest(eventName.Name, scope.KnownNames)}", eventName.Position);
                else if (duration is { } d && d != TimeSpan.Zero && d.Duration() <= MaxWindow)
                    Windows.Add(new WindowUse(window, d, eventName.Name, call.Position));
            }
            else
                Error($"the second argument of {name}() must be the name of an event; for anything more specific, " +
                      "define a building-block event and use its name", call.Arguments[1].Position);

            return window switch
            {
                WindowFunction.Within => StaticType.Bool,
                WindowFunction.Count => StaticType.Number,
                _ => eventType ?? StaticType.Any
            };
        }

        // -30s, 10m, 26h; nothing computed
        public static TimeSpan? ConstantDuration(Expr expr) => expr switch
        {
            LiteralExpr { Value.Kind: ValueKind.Duration } literal => literal.Value.AsDuration,
            UnaryExpr { Operator: TokenKind.Minus, Operand: LiteralExpr { Value.Kind: ValueKind.Duration } literal } => -literal.Value.AsDuration,
            _ => null
        };
    }

    public static TimeSpan? ConstantDuration(Expr expr) => State.ConstantDuration(expr);

    public static string Symbol(TokenKind kind) => kind switch
    {
        TokenKind.AndAnd => "&&",
        TokenKind.OrOr => "||",
        TokenKind.EqualEqual => "==",
        TokenKind.BangEqual => "!=",
        TokenKind.Less => "<",
        TokenKind.LessEqual => "<=",
        TokenKind.Greater => ">",
        TokenKind.GreaterEqual => ">=",
        TokenKind.Plus => "+",
        TokenKind.Minus => "-",
        TokenKind.Star => "*",
        TokenKind.Slash => "/",
        TokenKind.Percent => "%",
        TokenKind.Bang => "!",
        _ => kind.ToString()
    };

    private static string Describe(Expr expr) => expr switch
    {
        IdentifierExpr identifier => identifier.Name,
        MemberExpr member => $"{Describe(member.Target)}.{member.Member}",
        IndexExpr index => $"{Describe(index.Target)}[…]",
        CallExpr call => $"{call.Function}(…)",
        _ => "this value"
    };

    // " (did you mean 'x'?)" for names close to a known one
    public static string Suggest(string name, IEnumerable<string> known)
    {
        var best = known
            .Select(candidate => (candidate, distance: Distance(name, candidate)))
            .Where(c => c.distance <= Math.Max(1, name.Length / 3))
            .OrderBy(c => c.distance)
            .Select(c => c.candidate)
            .FirstOrDefault();
        return best is null ? "" : $" (did you mean '{best}'?)";
    }

    private static int Distance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return previous[b.Length];
    }
}
