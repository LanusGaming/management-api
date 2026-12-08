using System.Text.RegularExpressions;

namespace Management.Api.Plugins.Language;

// What an expression can see while it is evaluated
public interface IEvaluationContext
{
    // A bare name: a trigger, the raw input variable, a data field in a message. Unknown names give null.
    Value Identifier(string name);

    // within/count/first/last over the event history, relative to the time of the event being evaluated
    Value Window(WindowFunction function, TimeSpan duration, string eventName);

    DateTimeOffset Now { get; }
}

// Evaluates checked expressions. Type mismatches that the checker couldn't see (raw input is untyped)
// don't throw: comparisons are false, arithmetic gives null (spec 5.2/5.3).
public static class Evaluator
{
    public static Value Evaluate(Expr expr, IEvaluationContext context) => expr switch
    {
        LiteralExpr literal => literal.Value,
        IdentifierExpr identifier => context.Identifier(identifier.Name),
        MemberExpr member => Evaluate(member.Target, context).Field(member.Member),
        IndexExpr index => Index(Evaluate(index.Target, context), Evaluate(index.Index, context)),
        UnaryExpr unary => Unary(unary, context),
        BinaryExpr binary => Binary(binary, context),
        CallExpr call => Call(call, context),
        _ => throw new InvalidOperationException($"unknown expression {expr.GetType().Name}")
    };

    // A condition holds only if it evaluates to true; null and false don't
    public static bool IsTrue(Expr condition, IEvaluationContext context) => Evaluate(condition, context).IsTrue;

    // list[i]: counts from 0; negative counts from the end (-1 = last); out of range gives null
    private static Value Index(Value target, Value index)
    {
        if (target.Kind != ValueKind.List || index.Kind != ValueKind.Number)
            return Value.Null;
        var items = target.AsList;
        var i = (int)Math.Truncate(index.AsNumber);
        if (i < 0)
            i += items.Count;
        return i >= 0 && i < items.Count ? items[i] : Value.Null;
    }

    private static Value Unary(UnaryExpr unary, IEvaluationContext context)
    {
        var operand = Evaluate(unary.Operand, context);
        if (unary.Operator == TokenKind.Bang)
            return Value.Bool(!operand.IsTrue);

        return operand.Kind switch
        {
            ValueKind.Number => Value.Number(-operand.AsNumber),
            ValueKind.Duration => Value.Duration(-operand.AsDuration),
            _ => Value.Null
        };
    }

    private static Value Binary(BinaryExpr binary, IEvaluationContext context)
    {
        switch (binary.Operator)
        {
            case TokenKind.AndAnd:
                return Value.Bool(Evaluate(binary.Left, context).IsTrue && Evaluate(binary.Right, context).IsTrue);
            case TokenKind.OrOr:
                return Value.Bool(Evaluate(binary.Left, context).IsTrue || Evaluate(binary.Right, context).IsTrue);
        }

        var left = Evaluate(binary.Left, context);
        var right = Evaluate(binary.Right, context);

        return binary.Operator switch
        {
            TokenKind.EqualEqual => Value.Bool(left.Equals(right)),
            TokenKind.BangEqual => Value.Bool(!left.Equals(right)),
            TokenKind.Less => Value.Bool(Compare(left, right) is < 0),
            TokenKind.LessEqual => Value.Bool(Compare(left, right) is <= 0),
            TokenKind.Greater => Value.Bool(Compare(left, right) is > 0),
            TokenKind.GreaterEqual => Value.Bool(Compare(left, right) is >= 0),
            TokenKind.Plus => Add(left, right),
            TokenKind.Minus => Subtract(left, right),
            _ => Multiply(binary.Operator, left, right)
        };
    }

    // null when the two can't be compared (different kinds, null, records, true/false)
    private static int? Compare(Value left, Value right)
    {
        if (left.Kind != right.Kind)
            return null;

        return left.Kind switch
        {
            ValueKind.Number => left.AsNumber.CompareTo(right.AsNumber),
            ValueKind.String => string.CompareOrdinal(left.AsString, right.AsString),
            ValueKind.Duration => left.AsDuration.CompareTo(right.AsDuration),
            ValueKind.Time => left.AsTime.CompareTo(right.AsTime),
            _ => null
        };
    }

    private static Value Add(Value left, Value right) => (left.Kind, right.Kind) switch
    {
        (ValueKind.Number, ValueKind.Number) => Value.Number(left.AsNumber + right.AsNumber),
        (ValueKind.String, ValueKind.String) => Value.String(left.AsString + right.AsString),
        (ValueKind.Duration, ValueKind.Duration) => Safe(() => Value.Duration(left.AsDuration + right.AsDuration)),
        (ValueKind.Time, ValueKind.Duration) => Safe(() => Value.Time(left.AsTime + right.AsDuration)),
        (ValueKind.Duration, ValueKind.Time) => Safe(() => Value.Time(right.AsTime + left.AsDuration)),
        _ => Value.Null
    };

    private static Value Subtract(Value left, Value right) => (left.Kind, right.Kind) switch
    {
        (ValueKind.Number, ValueKind.Number) => Value.Number(left.AsNumber - right.AsNumber),
        (ValueKind.Duration, ValueKind.Duration) => Safe(() => Value.Duration(left.AsDuration - right.AsDuration)),
        (ValueKind.Time, ValueKind.Duration) => Safe(() => Value.Time(left.AsTime - right.AsDuration)),
        (ValueKind.Time, ValueKind.Time) => Safe(() => Value.Duration(left.AsTime - right.AsTime)),
        _ => Value.Null
    };

    // Division or remainder by 0 gives null
    private static Value Multiply(TokenKind op, Value left, Value right)
    {
        if (left.Kind != ValueKind.Number || right.Kind != ValueKind.Number)
            return Value.Null;

        var (a, b) = (left.AsNumber, right.AsNumber);
        return op switch
        {
            TokenKind.Star => Value.Number(a * b),
            TokenKind.Slash => b == 0 ? Value.Null : Value.Number(a / b),
            _ => b == 0 ? Value.Null : Value.Number(a % b)
        };
    }

    // Overflowing times and durations give null instead of an exception
    private static Value Safe(Func<Value> f)
    {
        try
        {
            return f();
        }
        catch (Exception e) when (e is OverflowException or ArgumentOutOfRangeException)
        {
            return Value.Null;
        }
    }

    private static Value Call(CallExpr call, IEvaluationContext context)
    {
        if (Functions.Windows.TryGetValue(call.Function, out var window))
        {
            var duration = Checker.ConstantDuration(call.Arguments[0])
                ?? throw new EvaluationException($"{call.Function}() needs a fixed duration", call.Position);
            var eventName = (call.Arguments[1] as IdentifierExpr)?.Name
                ?? throw new EvaluationException($"{call.Function}() needs an event name", call.Position);
            return context.Window(window, duration, eventName);
        }

        if (call.Function == "now")
            return Value.Time(context.Now);

        // Only the chosen value is evaluated
        if (call.Function == "choose")
            return Evaluate(call.Arguments[0], context).IsTrue
                ? Evaluate(call.Arguments[1], context)
                : Evaluate(call.Arguments[2], context);

        var function = Functions.All[call.Function];
        var arguments = call.Arguments.Select(argument => Evaluate(argument, context)).ToList();
        if (function.PropagatesNull && arguments.Any(argument => argument.IsNull))
            return Value.Null;

        try
        {
            return function.Invoke(arguments);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new EvaluationException(
                $"the regular expression in {call.Function}() took longer than {Functions.RegexTimeout.TotalSeconds:0} s", call.Position);
        }
        catch (ArgumentException e)
        {
            throw new EvaluationException($"{call.Function}(): {e.Message}", call.Position);
        }
    }
}
