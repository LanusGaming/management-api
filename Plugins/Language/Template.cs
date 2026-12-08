using System.Text;

namespace Management.Api.Plugins.Language;

public abstract record TemplatePart;

public sealed record TextPart(string Text) : TemplatePart;

public sealed record ExpressionPart(Expr Expression) : TemplatePart;

// A message with {{ expression }} placeholders. \{{ gives a literal {{.
public sealed class Template
{
    private Template(IReadOnlyList<TemplatePart> parts) => Parts = parts;

    public IReadOnlyList<TemplatePart> Parts { get; }

    public IEnumerable<Expr> Expressions => Parts.OfType<ExpressionPart>().Select(p => p.Expression);

    public static Template Parse(MessageText message) => Parse(message.Text, message.Position, message.ContinuationColumn);

    public static Template Parse(string text, TextPosition origin, int continuationColumn = 1)
    {
        var parts = new List<TemplatePart>();
        var literal = new StringBuilder();
        var i = 0;

        while (i < text.Length)
        {
            if (text[i] == '\\' && string.CompareOrdinal(text, i + 1, "{{", 0, 2) == 0)
            {
                literal.Append("{{");
                i += 3;
                continue;
            }

            if (string.CompareOrdinal(text, i, "{{", 0, 2) != 0)
            {
                literal.Append(text[i]);
                i++;
                continue;
            }

            var close = FindClose(text, i + 2);
            if (close < 0)
                throw new LanguageException("'{{' isn't closed with '}}'", PositionAt(text, i, origin, continuationColumn));

            var inner = text[(i + 2)..close];
            if (string.IsNullOrWhiteSpace(inner))
                throw new LanguageException("'{{ }}' is empty; put a value inside, e.g. {{ key }}",
                    PositionAt(text, i, origin, continuationColumn));

            if (literal.Length > 0)
            {
                parts.Add(new TextPart(literal.ToString()));
                literal.Clear();
            }
            parts.Add(new ExpressionPart(
                Parser.ParseExpression(inner, PositionAt(text, i + 2, origin, continuationColumn), continuationColumn)));
            i = close + 2;
        }

        if (literal.Length > 0)
            parts.Add(new TextPart(literal.ToString()));
        return new Template(parts);
    }

    public string Render(IEvaluationContext context, TimeZoneInfo zone)
    {
        var builder = new StringBuilder();
        foreach (var part in Parts)
        {
            builder.Append(part switch
            {
                TextPart text => text.Text,
                ExpressionPart expression => ValueFormatter.Format(
                    Evaluator.Evaluate(expression.Expression, context), zone, context.Now),
                _ => ""
            });
        }
        return builder.ToString();
    }

    // The closing }} of a placeholder, skipping text in double quotes inside the expression
    private static int FindClose(string text, int start)
    {
        var inString = false;
        for (var j = start; j < text.Length; j++)
        {
            var c = text[j];
            if (inString)
            {
                if (c == '\\')
                    j++;
                else if (c == '"')
                    inString = false;
            }
            else if (c == '"')
                inString = true;
            else if (c == '}' && j + 1 < text.Length && text[j + 1] == '}')
                return j;
        }
        return -1;
    }

    private static TextPosition PositionAt(string text, int index, TextPosition origin, int continuationColumn)
    {
        var line = origin.Line;
        var column = origin.Column;
        for (var j = 0; j < index; j++)
        {
            if (text[j] == '\n')
            {
                line++;
                column = continuationColumn;
            }
            else
                column++;
        }
        return new TextPosition(origin.Offset + index, line, column);
    }
}
