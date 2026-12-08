using System.Globalization;
using System.Text;

namespace Management.Api.Plugins.Language;

public enum TokenKind
{
    Identifier, Number, String, Duration,
    Dot, Comma, LeftParen, RightParen, LeftBracket, RightBracket,
    Bang, Minus, Plus, Star, Slash, Percent,
    Less, LessEqual, Greater, GreaterEqual, EqualEqual, BangEqual,
    AndAnd, OrOr, Equal, Arrow,
    EndOfText
}

public sealed record Token(TokenKind Kind, string Text, TextPosition Position, object? Value = null);

public static class Lexer
{
    // origin: where the text starts in the plugin file. continuationColumn: the column lines after the
    // first one start at (the indentation of a YAML `|` block), so positions stay correct on every line.
    public static List<Token> Tokenize(string text, TextPosition origin, int continuationColumn = 1)
    {
        var tokens = new List<Token>();
        var i = 0;
        var line = origin.Line;
        var column = origin.Column;

        TextPosition Here() => new(origin.Offset + i, line, column);

        void Advance(int count)
        {
            for (var k = 0; k < count; k++)
            {
                if (text[i] == '\n')
                {
                    line++;
                    column = continuationColumn;
                }
                else
                    column++;
                i++;
            }
        }

        void Add(TokenKind kind, int length, object? value = null)
        {
            tokens.Add(new Token(kind, text.Substring(i, length), Here(), value));
            Advance(length);
        }

        while (i < text.Length)
        {
            var c = text[i];

            if (char.IsWhiteSpace(c))
            {
                Advance(1);
                continue;
            }

            if (IsIdentifierStart(c))
            {
                var end = i + 1;
                while (end < text.Length && IsIdentifierPart(text[end]))
                    end++;
                Add(TokenKind.Identifier, end - i);
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                LexNumber(text, i, Here(), out var kind, out var length, out var value);
                Add(kind, length, value);
                continue;
            }

            if (c == '"')
            {
                var (length, value) = LexString(text, i, Here());
                Add(TokenKind.String, length, value);
                continue;
            }

            var two = i + 1 < text.Length ? text.Substring(i, 2) : "";
            TokenKind? twoKind = two switch
            {
                "->" => TokenKind.Arrow,
                "<=" => TokenKind.LessEqual,
                ">=" => TokenKind.GreaterEqual,
                "==" => TokenKind.EqualEqual,
                "!=" => TokenKind.BangEqual,
                "&&" => TokenKind.AndAnd,
                "||" => TokenKind.OrOr,
                _ => null
            };
            if (twoKind is { } kindOfTwo)
            {
                Add(kindOfTwo, 2);
                continue;
            }

            TokenKind? oneKind = c switch
            {
                '.' => TokenKind.Dot,
                ',' => TokenKind.Comma,
                '(' => TokenKind.LeftParen,
                ')' => TokenKind.RightParen,
                '[' => TokenKind.LeftBracket,
                ']' => TokenKind.RightBracket,
                '!' => TokenKind.Bang,
                '-' => TokenKind.Minus,
                '+' => TokenKind.Plus,
                '*' => TokenKind.Star,
                '/' => TokenKind.Slash,
                '%' => TokenKind.Percent,
                '<' => TokenKind.Less,
                '>' => TokenKind.Greater,
                '=' => TokenKind.Equal,
                _ => null
            };
            if (oneKind is { } kindOfOne)
            {
                Add(kindOfOne, 1);
                continue;
            }

            throw c switch
            {
                ':' => new LanguageException("':' isn't used here: data fields are written as name = value", Here()),
                '?' => new LanguageException("'?' isn't used here: write choose(condition, value if true, value if false)", Here()),
                '&' => new LanguageException("'&' alone isn't an operator; use '&&' for \"and\"", Here()),
                '|' => new LanguageException("'|' alone isn't an operator; use '||' for \"or\"", Here()),
                '\'' => new LanguageException("text must be in double quotes (\"…\"), not single quotes", Here()),
                _ => new LanguageException($"unexpected character '{c}'", Here())
            };
        }

        tokens.Add(new Token(TokenKind.EndOfText, "", Here()));
        return tokens;
    }

    public static bool IsIdentifierStart(char c) => char.IsAsciiLetter(c) || c == '_';
    public static bool IsIdentifierPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    // A number, or a duration when a unit letter follows directly (30s, 10m, 26h, 7d, 2w, 1.5h)
    private static void LexNumber(string text, int start, TextPosition position,
        out TokenKind kind, out int length, out object value)
    {
        var end = start;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
            end++;
        if (end + 1 < text.Length && text[end] == '.' && char.IsAsciiDigit(text[end + 1]))
        {
            end++;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
                end++;
        }

        var number = double.Parse(text.AsSpan(start, end - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        var unitFollows = end < text.Length && "smhdw".Contains(text[end])
            && (end + 1 >= text.Length || !IsIdentifierPart(text[end + 1]));

        if (unitFollows)
        {
            try
            {
                value = text[end] switch
                {
                    's' => TimeSpan.FromSeconds(number),
                    'm' => TimeSpan.FromMinutes(number),
                    'h' => TimeSpan.FromHours(number),
                    'd' => TimeSpan.FromDays(number),
                    _ => TimeSpan.FromDays(number * 7)
                };
            }
            catch (OverflowException)
            {
                throw new LanguageException($"the duration '{text[start..(end + 1)]}' is too long", position);
            }
            kind = TokenKind.Duration;
            length = end + 1 - start;
            return;
        }

        if (end < text.Length && IsIdentifierPart(text[end]))
        {
            var wordEnd = end;
            while (wordEnd < text.Length && IsIdentifierPart(text[wordEnd]))
                wordEnd++;
            throw new LanguageException(
                $"'{text[start..wordEnd]}' is neither a number nor a duration (durations use s, m, h, d or w, e.g. 30s or 10m)",
                position);
        }

        kind = TokenKind.Number;
        length = end - start;
        value = number;
    }

    // "…" with the escapes \" \\ \n; any other backslash is kept as it is (so \{{ reaches templates)
    private static (int Length, string Value) LexString(string text, int start, TextPosition position)
    {
        var builder = new StringBuilder();
        var j = start + 1;
        while (true)
        {
            if (j >= text.Length || text[j] == '\n')
                throw new LanguageException("the text in double quotes isn't closed on the same line", position);

            var c = text[j];
            if (c == '"')
                break;

            if (c == '\\' && j + 1 < text.Length)
            {
                switch (text[j + 1])
                {
                    case '"':
                        builder.Append('"');
                        j += 2;
                        continue;
                    case '\\':
                        builder.Append('\\');
                        j += 2;
                        continue;
                    case 'n':
                        builder.Append('\n');
                        j += 2;
                        continue;
                }
            }

            builder.Append(c);
            j++;
        }

        return (j + 1 - start, builder.ToString());
    }
}
