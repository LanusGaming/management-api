using Management.Api.Plugins.Language;
using static Management.Api.Tests.Language.Helpers;

namespace Management.Api.Tests.Language;

public class ParserTests
{
    [Theory]
    [InlineData("a || b && c", "(|| a (&& b c))")]
    [InlineData("(a || b) && c", "(&& (|| a b) c)")]
    [InlineData("1 + 2 * 3", "(+ 1 (* 2 3))")]
    [InlineData("1 - 2 - 3", "(- (- 1 2) 3)")]
    [InlineData("!a.b == c", "(== (! a.b) c)")]
    [InlineData("a < b == c > d", "(== (< a b) (> c d))")]
    [InlineData("choose(a, b, choose(c, d, e))", "choose(a, b, choose(c, d, e))")]
    [InlineData("-30s", "(- 30 s)")]
    [InlineData("within(-30s, kill)", "within((- 30 s), kill)")]
    [InlineData("last(-30s, die).exit_code", "last((- 30 s), die).exit_code")]
    [InlineData("docker.event.action == \"die\"", "(== docker.event.action \"die\")")]
    [InlineData("true && null != false", "(&& true (!= null false))")]
    [InlineData("now()", "now()")]
    [InlineData("request.body.episodes[0].title", "request.body.episodes[0].title")]
    [InlineData("a[length(a) - 1]", "a[(- length(a) 1)]")]
    public void Respects_precedence_and_structure(string expression, string structure)
    {
        Assert.Equal(structure, Parse(expression));
    }

    [Theory]
    [InlineData("a &&", "expected a value, but found the end")]
    [InlineData("a == if", "expected a value, but found 'if'")]
    [InlineData("f(a b)", "expected ',' or ')' in the argument list, but found 'b'")]
    [InlineData("a b", "expected the end of the expression, but found 'b'")]
    [InlineData("a = b", "use '==' to compare")]
    [InlineData("a == b = c", "use '==' to compare")]
    [InlineData("(a", "expected ')'")]
    [InlineData("a[0", "expected ']'")]
    [InlineData("a.", "a field name after the '.'")]
    public void Explains_syntax_errors(string expression, string message)
    {
        Assert.Contains(message, ParseError(expression).Message);
    }

    [Fact]
    public void Error_positions_point_at_the_problem()
    {
        var error = ParseError("a &&\n  b c");

        Assert.Equal(2, error.Position.Line);
        Assert.Equal(5, error.Position.Column);
    }
}
