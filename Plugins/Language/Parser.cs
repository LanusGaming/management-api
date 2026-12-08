namespace Management.Api.Plugins.Language;

// Recursive-descent parser for expressions and the parts of event definitions.
//
// Precedence, lowest first: ||  &&  == !=  < <= > >=  + -  * / %  unary ! -  .field / [index] / call
public sealed class Parser
{
    public static readonly IReadOnlyList<string> Severities = ["debug", "info", "warning", "critical"];

    private static readonly HashSet<string> Keywords =
        ["on", "if", "end", "message", "true", "false", "null", .. Severities];

    private readonly List<Token> _tokens;
    private int _index;

    private Parser(List<Token> tokens) => _tokens = tokens;

    private static Parser For(string text, TextPosition? origin, int continuationColumn) =>
        new(Lexer.Tokenize(text, origin ?? TextPosition.Start, continuationColumn));

    public static bool IsKeyword(string word) => Keywords.Contains(word);

    // A complete expression, e.g. an `if:` value
    public static Expr ParseExpression(string text, TextPosition? origin = null, int continuationColumn = 1)
    {
        var parser = For(text, origin, continuationColumn);
        var expr = parser.Expression();
        parser.ExpectEndOfText("the end of the expression");
        return expr;
    }

    // The inline form of an event:
    // [severity] on <triggers> [if <condition>] [-> <data>] [message "…"] [end on <triggers> [if …] [message "…"]]
    public static EventStatement ParseEventStatement(string text, TextPosition? origin = null, int continuationColumn = 1)
    {
        var parser = For(text, origin, continuationColumn);
        var start = parser.Current.Position;

        string? severity = null;
        if (parser.Current.Kind == TokenKind.Identifier && Severities.Contains(parser.Current.Text))
            severity = parser.Next().Text;

        parser.ExpectWord("on", severity is null ? "'on' or a severity (debug, info, warning, critical)" : "'on'");
        var on = parser.OnRest();
        var message = parser.AtWord("message") ? parser.MessageClause() : null;
        var end = parser.AtWord("end") ? parser.EndClauseAfterWord() : null;

        if (parser.Current.Kind != TokenKind.EndOfText)
        {
            var expected = new List<string>();
            if (on.Condition is null && on.Data is null && message is null && end is null) expected.Add("'if'");
            if (on.Data is null && message is null && end is null) expected.Add("'->'");
            if (message is null && end is null) expected.Add("'message'");
            if (end is null) expected.Add("'end'");
            expected.Add("the end of the definition");
            throw parser.Unexpected(expected.Count == 1
                ? expected[0]
                : $"{JoinOr(expected)} (the parts go in this order: severity, on, if, ->, message, end)");
        }

        return new EventStatement(severity, start, on, message, end);
    }

    // The value of a block-form `on:` key: <triggers> [if <condition>] [-> <data>]
    public static OnClause ParseOnClause(string text, TextPosition? origin = null, int continuationColumn = 1)
    {
        var parser = For(text, origin, continuationColumn);
        var on = parser.OnRest();
        parser.ExpectEndOfText(on.Data is not null ? "the end of the value"
            : on.Condition is not null ? "'->' or the end of the value"
            : "'if', '->' or the end of the value");
        return on;
    }

    // The string form of `end:`: on <triggers> [if <condition>] [message "…"]
    public static EndClause ParseEndClause(string text, TextPosition? origin = null, int continuationColumn = 1)
    {
        var parser = For(text, origin, continuationColumn);
        var end = parser.EndClauseBody(parser.Current.Position);
        parser.ExpectEndOfText(end.Message is not null ? "the end of the value"
            : end.Condition is not null ? "'message' or the end of the value"
            : "'if', 'message' or the end of the value");
        return end;
    }

    // Triggers only, e.g. the `on:` key inside a block-form `end:`
    public static IReadOnlyList<TriggerRef> ParseTriggers(string text, TextPosition? origin = null, int continuationColumn = 1)
    {
        var parser = For(text, origin, continuationColumn);
        var triggers = parser.Triggers();
        parser.ExpectEndOfText("',' or the end of the value");
        return triggers;
    }

    // The string form of `data:`: `*`, `name = expression`, … (the same as after `->`)
    public static DataSpec ParseDataSpec(string text, TextPosition? origin = null, int continuationColumn = 1)
    {
        var parser = For(text, origin, continuationColumn);
        var data = parser.Data();
        parser.ExpectEndOfText("',' or the end of the value");
        return data;
    }

    // --- event definition parts ---

    private OnClause OnRest()
    {
        var triggers = Triggers();
        Expr? condition = null;
        DataSpec? data = null;

        if (AtWord("if"))
        {
            Next();
            condition = Expression();
        }
        if (Current.Kind == TokenKind.Arrow)
        {
            Next();
            data = Data();
        }

        return new OnClause(triggers, condition, data);
    }

    private List<TriggerRef> Triggers()
    {
        var triggers = new List<TriggerRef> { Trigger() };
        while (Current.Kind == TokenKind.Comma)
        {
            Next();
            triggers.Add(Trigger());
        }
        return triggers;
    }

    private TriggerRef Trigger()
    {
        var first = ExpectName("a trigger (an event, or a source output like docker.event)");
        if (Current.Kind != TokenKind.Dot)
            return new TriggerRef(null, first.Text, first.Position);

        Next();
        var second = ExpectName("the output name after the '.'");
        return new TriggerRef(first.Text, second.Text, first.Position);
    }

    private DataSpec Data()
    {
        var start = Current.Position;
        var passThrough = false;
        var fields = new List<DataField>();

        if (Current.Kind == TokenKind.Star)
        {
            Next();
            passThrough = true;
            while (Current.Kind == TokenKind.Comma)
            {
                Next();
                fields.Add(Field());
            }
        }
        else
        {
            fields.Add(Field());
            while (Current.Kind == TokenKind.Comma)
            {
                Next();
                fields.Add(Field());
            }
        }

        return new DataSpec(passThrough, fields, start);
    }

    private DataField Field()
    {
        var name = ExpectName("'*' or a field name");
        Expect(TokenKind.Equal, $"'=' after the field name '{name.Text}' (data fields are written as name = value)");
        return new DataField(name.Text, Expression(), name.Position);
    }

    private MessageText MessageClause()
    {
        Next(); // message
        var text = Expect(TokenKind.String, "the message in double quotes after 'message'");
        var inside = text.Position with { Offset = text.Position.Offset + 1, Column = text.Position.Column + 1 };
        return new MessageText((string)text.Value!, inside);
    }

    private EndClause EndClauseAfterWord()
    {
        var start = Next().Position; // end
        return EndClauseBody(start);
    }

    private EndClause EndClauseBody(TextPosition start)
    {
        ExpectWord("on", "'on'");
        var triggers = Triggers();
        Expr? condition = null;
        if (AtWord("if"))
        {
            Next();
            condition = Expression();
        }
        var message = AtWord("message") ? MessageClause() : null;
        return new EndClause(triggers, condition, message, start);
    }

    // --- expressions ---

    private Expr Expression()
    {
        var expr = Or();
        // A lone '=' inside an expression is almost always a mistyped comparison
        if (Current.Kind == TokenKind.Equal)
            throw new LanguageException("'=' alone isn't an operator; use '==' to compare", Current.Position);
        return expr;
    }

    private Expr Or() => LeftAssociative(And, TokenKind.OrOr);
    private Expr And() => LeftAssociative(Equality, TokenKind.AndAnd);
    private Expr Equality() => LeftAssociative(Comparison, TokenKind.EqualEqual, TokenKind.BangEqual);
    private Expr Comparison() => LeftAssociative(Additive,
        TokenKind.Less, TokenKind.LessEqual, TokenKind.Greater, TokenKind.GreaterEqual);
    private Expr Additive() => LeftAssociative(Multiplicative, TokenKind.Plus, TokenKind.Minus);
    private Expr Multiplicative() => LeftAssociative(Unary, TokenKind.Star, TokenKind.Slash, TokenKind.Percent);

    private Expr LeftAssociative(Func<Expr> operand, params TokenKind[] operators)
    {
        var left = operand();
        while (operators.Contains(Current.Kind))
        {
            var op = Next();
            var right = operand();
            left = new BinaryExpr(op.Kind, left, right, op.Position);
        }
        return left;
    }

    private Expr Unary()
    {
        if (Current.Kind is TokenKind.Bang or TokenKind.Minus)
        {
            var op = Next();
            return new UnaryExpr(op.Kind, Unary(), op.Position);
        }
        return Postfix();
    }

    private Expr Postfix()
    {
        var expr = Primary();
        while (Current.Kind is TokenKind.Dot or TokenKind.LeftBracket)
        {
            if (Next() is { Kind: TokenKind.LeftBracket } bracket)
            {
                var index = Expression();
                Expect(TokenKind.RightBracket, "']'");
                expr = new IndexExpr(expr, index, bracket.Position);
                continue;
            }
            var name = Expect(TokenKind.Identifier, "a field name after the '.'");
            expr = new MemberExpr(expr, name.Text, name.Position);
        }
        return expr;
    }

    private Expr Primary()
    {
        var token = Current;
        switch (token.Kind)
        {
            case TokenKind.Number:
                Next();
                return new LiteralExpr(Value.Number((double)token.Value!), token.Position);
            case TokenKind.String:
                Next();
                return new LiteralExpr(Value.String((string)token.Value!), token.Position);
            case TokenKind.Duration:
                Next();
                return new LiteralExpr(Value.Duration((TimeSpan)token.Value!), token.Position);
            case TokenKind.LeftParen:
            {
                Next();
                var inner = Expression();
                Expect(TokenKind.RightParen, "')'");
                return inner;
            }
            case TokenKind.Identifier:
                switch (token.Text)
                {
                    case "true":
                        Next();
                        return new LiteralExpr(Value.True, token.Position);
                    case "false":
                        Next();
                        return new LiteralExpr(Value.False, token.Position);
                    case "null":
                        Next();
                        return new LiteralExpr(Value.Null, token.Position);
                }
                if (IsKeyword(token.Text))
                    throw Unexpected("a value");

                Next();
                if (Current.Kind != TokenKind.LeftParen)
                    return new IdentifierExpr(token.Text, token.Position);

                Next();
                var arguments = new List<Expr>();
                if (Current.Kind != TokenKind.RightParen)
                {
                    arguments.Add(Expression());
                    while (Current.Kind == TokenKind.Comma)
                    {
                        Next();
                        arguments.Add(Expression());
                    }
                }
                Expect(TokenKind.RightParen, "',' or ')' in the argument list");
                return new CallExpr(token.Text, arguments, token.Position);
            default:
                throw Unexpected("a value");
        }
    }

    // --- helpers ---

    private Token Current => _tokens[_index];

    private Token Next()
    {
        var token = _tokens[_index];
        if (token.Kind != TokenKind.EndOfText)
            _index++;
        return token;
    }

    private bool AtWord(string word) => Current.Kind == TokenKind.Identifier && Current.Text == word;

    private Token Expect(TokenKind kind, string expected)
    {
        if (Current.Kind != kind)
            throw Unexpected(expected);
        return Next();
    }

    private void ExpectWord(string word, string expected)
    {
        if (!AtWord(word))
            throw Unexpected(expected);
        Next();
    }

    private Token ExpectName(string expected)
    {
        if (Current.Kind != TokenKind.Identifier)
            throw Unexpected(expected);
        if (IsKeyword(Current.Text))
            throw new LanguageException($"'{Current.Text}' is a reserved word and can't be used as a name here", Current.Position);
        return Next();
    }

    private void ExpectEndOfText(string expected)
    {
        if (Current.Kind != TokenKind.EndOfText)
            throw Unexpected(expected);
    }

    private LanguageException Unexpected(string expected) =>
        new($"expected {expected}, but found {Describe(Current)}", Current.Position);

    private static string Describe(Token token) => token.Kind switch
    {
        TokenKind.EndOfText => "the end",
        TokenKind.String => "text in quotes",
        TokenKind.Number => $"the number {token.Text}",
        TokenKind.Duration => $"the duration {token.Text}",
        _ => $"'{token.Text}'"
    };

    private static string JoinOr(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : string.Join(", ", items.Take(items.Count - 1)) + " or " + items[^1];
}
