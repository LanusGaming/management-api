namespace Management.Api.Plugins.Language;

// Expressions. Position is where the expression starts (for operators: the operator itself), so
// errors can point at the right spot.
public abstract record Expr(TextPosition Position);

public sealed record LiteralExpr(Value Value, TextPosition Position) : Expr(Position);

public sealed record IdentifierExpr(string Name, TextPosition Position) : Expr(Position);

// target.member; Position is the member name
public sealed record MemberExpr(Expr Target, string Member, TextPosition Position) : Expr(Position);

// target[index]; Position is the '['
public sealed record IndexExpr(Expr Target, Expr Index, TextPosition Position) : Expr(Position);

public sealed record UnaryExpr(TokenKind Operator, Expr Operand, TextPosition Position) : Expr(Position);

public sealed record BinaryExpr(TokenKind Operator, Expr Left, Expr Right, TextPosition Position) : Expr(Position);

public sealed record CallExpr(string Function, IReadOnlyList<Expr> Arguments, TextPosition Position) : Expr(Position);

// Parts of an event definition (inline form `[severity] on … if … -> … message "…" end on …`, or the
// same parts given as YAML keys)

// A trigger: a source output (`docker.event`) or an event of the plugin (`unexpected_die`)
public sealed record TriggerRef(string? Source, string Name, TextPosition Position)
{
    public override string ToString() => Source is null ? Name : $"{Source}.{Name}";
}

public sealed record DataField(string Name, Expr Value, TextPosition Position);

// `*` (pass on all fields of the trigger) and/or explicit `name = expression` fields
public sealed record DataSpec(bool PassThrough, IReadOnlyList<DataField> Fields, TextPosition Position);

// A message template's text and where it starts in the file
public sealed record MessageText(string Text, TextPosition Position, int ContinuationColumn = 1);

public sealed record OnClause(IReadOnlyList<TriggerRef> Triggers, Expr? Condition, DataSpec? Data);

public sealed record EndClause(IReadOnlyList<TriggerRef> Triggers, Expr? Condition, MessageText? Message, TextPosition Position);

public sealed record EventStatement(
    string? Severity,
    TextPosition Position,
    OnClause On,
    MessageText? Message,
    EndClause? End);
