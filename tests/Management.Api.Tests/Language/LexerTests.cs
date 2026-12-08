using Management.Api.Plugins.Language;

namespace Management.Api.Tests.Language;

public class LexerTests
{
    private static List<Token> Lex(string text) => Lexer.Tokenize(text, TextPosition.Start);

    [Fact]
    public void Splits_operators_names_and_values()
    {
        var kinds = Lex("a.b >= 30s && !x -> y != \"z\"").Select(t => t.Kind);

        Assert.Equal(
            [TokenKind.Identifier, TokenKind.Dot, TokenKind.Identifier, TokenKind.GreaterEqual, TokenKind.Duration,
             TokenKind.AndAnd, TokenKind.Bang, TokenKind.Identifier, TokenKind.Arrow, TokenKind.Identifier,
             TokenKind.BangEqual, TokenKind.String, TokenKind.EndOfText],
            kinds);
    }

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("10m", 600)]
    [InlineData("26h", 93600)]
    [InlineData("7d", 604800)]
    [InlineData("2w", 1209600)]
    [InlineData("1.5h", 5400)]
    public void Reads_durations(string text, double seconds)
    {
        var token = Lex(text)[0];

        Assert.Equal(TokenKind.Duration, token.Kind);
        Assert.Equal(TimeSpan.FromSeconds(seconds), token.Value);
    }

    [Fact]
    public void Reads_numbers()
    {
        Assert.Equal(137.0, Lex("137")[0].Value);
        Assert.Equal(2.5, Lex("2.5")[0].Value);
    }

    [Fact]
    public void Reads_text_with_escapes()
    {
        Assert.Equal("a\"b\\c\nd", Lex("\"a\\\"b\\\\c\\nd\"")[0].Value);
        // Unknown escapes stay as they are, so \{{ reaches message templates
        Assert.Equal("\\{{ x", Lex("\"\\{{ x\"")[0].Value);
    }

    [Fact]
    public void Positions_follow_the_origin_and_the_block_indentation()
    {
        var tokens = Lexer.Tokenize("a\n  b", new TextPosition(0, 5, 10), continuationColumn: 7);

        Assert.Equal((5, 10), (tokens[0].Position.Line, tokens[0].Position.Column));
        Assert.Equal((6, 9), (tokens[1].Position.Line, tokens[1].Position.Column));
    }

    [Theory]
    [InlineData("a: b", "data fields are written as name = value")]
    [InlineData("a ? b", "write choose(condition, value if true, value if false)")]
    [InlineData("a & b", "use '&&'")]
    [InlineData("a | b", "use '||'")]
    [InlineData("10x", "neither a number nor a duration")]
    [InlineData("\"open", "isn't closed")]
    [InlineData("'single'", "double quotes")]
    [InlineData("a # b", "unexpected character '#'")]
    public void Explains_invalid_text(string text, string message)
    {
        var error = Assert.Throws<LanguageException>(() => Lex(text));

        Assert.Contains(message, error.Message);
    }
}
