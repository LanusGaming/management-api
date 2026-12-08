using System.Text.Json;
using Management.Api.Plugins.Language;
using static Management.Api.Tests.Language.Helpers;

namespace Management.Api.Tests.Language;

public class EvaluatorTests
{
    private static Value Eval(string expression) => new TestContext().Eval(expression);

    [Theory]
    [InlineData("null == null", true)]
    [InlineData("null != 0", true)]
    [InlineData("missing < 3", false)]
    [InlineData("missing >= 3", false)]
    [InlineData("!missing", true)]
    [InlineData("missing && true", false)]
    [InlineData("missing || true", true)]
    [InlineData("missing.field == null", true)]
    [InlineData("1 == 1 && \"a\" == \"a\"", true)]
    [InlineData("1 == \"1\"", false)]
    [InlineData("\"a\" < \"b\"", true)]
    [InlineData("30s < 1m", true)]
    [InlineData("true < false", false)]
    [InlineData("10m - 30s == 9.5m", true)]
    [InlineData("now() - 1h < now()", true)]
    [InlineData("now() - (now() - 90s) == 90s", true)]
    public void Evaluates_conditions(string expression, bool expected)
    {
        Assert.Equal(Value.Bool(expected), Eval(expression));
    }

    [Theory]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("7 % 4", 3)]
    [InlineData("-(2 - 5)", 3)]
    [InlineData("int(\"2.7\")", 2)]
    [InlineData("int(2.7)", 2)]
    [InlineData("float(\"2.5\")", 2.5)]
    [InlineData("coalesce(null, missing, 3)", 3)]
    [InlineData("choose(true, 1, 2)", 1)]
    [InlineData("choose(missing, 1, 2)", 2)]
    public void Evaluates_numbers(string expression, double expected)
    {
        Assert.Equal(Value.Number(expected), Eval(expression));
    }

    [Theory]
    [InlineData("1 / 0")]
    [InlineData("1 % 0")]
    [InlineData("missing + 1")]
    [InlineData("\"a\" - \"b\"")]
    [InlineData("int(\"x\")")]
    [InlineData("after(\"start\", \": \")")]
    [InlineData("lower(missing)")]
    [InlineData("capture(\"abc\", \"(\\\\d+)\", 1)")]
    public void Gives_null_for_impossible_results(string expression)
    {
        Assert.Equal(Value.Null, Eval(expression));
    }

    [Theory]
    [InlineData("\"a\" + \"b\"", "ab")]
    [InlineData("before(\"health_status: unhealthy\", \":\")", "health_status")]
    [InlineData("after(\"health_status: unhealthy\", \": \")", "unhealthy")]
    [InlineData("before(\"start\", \":\")", "start")]
    [InlineData("lower(\"AbC\") + upper(\"x\") + trim(\"  y \")", "abcXy")]
    [InlineData("string(3) + string(null) + string(true)", "3nulltrue")]
    [InlineData("capture(\"disk1: 45 C\", \"(?<temp>\\\\d+) C\", \"temp\")", "45")]
    [InlineData("capture(\"disk1: 45 C\", \"(\\\\d+) C\", 1)", "45")]
    public void Evaluates_text(string expression, string expected)
    {
        Assert.Equal(Value.String(expected), Eval(expression));
    }

    [Theory]
    [InlineData("contains(\"abc\", \"b\")", true)]
    [InlineData("starts_with(\"abc\", \"ab\")", true)]
    [InlineData("ends_with(\"abc\", \"ab\")", false)]
    [InlineData("matches(\"abc123\", \"\\\\d+$\")", true)]
    [InlineData("matches(\"abc\", \"\\\\d\")", false)]
    public void Evaluates_text_tests(string expression, bool expected)
    {
        Assert.Equal(Value.Bool(expected), Eval(expression));
    }

    [Fact]
    public void Raw_input_needs_explicit_conversion()
    {
        var context = new TestContext();
        context.Names["event"] = Value.FromJson(JsonDocument.Parse("""{"Actor":{"Attributes":{"exitCode":"137"}}}""").RootElement);

        Assert.Equal(Value.False, context.Eval("event.Actor.Attributes.exitCode == 137"));
        Assert.Equal(Value.True, context.Eval("int(event.Actor.Attributes.exitCode) == 137"));
        Assert.Equal(Value.Null, context.Eval("event.Actor.Attributes.signal"));
    }

    [Fact]
    public void Reads_lists()
    {
        var context = new TestContext();
        context.Names["body"] = Value.FromJson(JsonDocument.Parse(
            """{"episodes":[{"title":"Pilot"},{"title":"Two"}],"tags":["a","b",null,3]}""").RootElement);

        Assert.Equal(Value.String("Pilot"), context.Eval("body.episodes[0].title"));
        Assert.Equal(Value.String("Two"), context.Eval("body.episodes[-1].title"));
        Assert.Equal(Value.Null, context.Eval("body.episodes[5].title"));
        Assert.Equal(Value.Null, context.Eval("body.title[0]"));
        Assert.Equal(Value.Number(2), context.Eval("length(body.episodes)"));
        Assert.Equal(Value.Number(5), context.Eval("length(\"Pilot\")"));
        Assert.Equal(Value.String("a, b, , 3"), context.Eval("join(body.tags, \", \")"));
        Assert.Equal(Value.True, context.Eval("body.tags[0] == \"a\""));
    }

    [Fact]
    public void Reads_fields_of_records()
    {
        var context = new TestContext();
        context.Names["die"] = RecordValue(("exit_code", Value.Number(137)));

        Assert.Equal(Value.True, context.Eval("die.exit_code != 0"));
        Assert.Equal(Value.Null, context.Eval("die.signal"));
    }

    [Fact]
    public void Passes_windows_to_the_history()
    {
        var calls = new List<(WindowFunction, TimeSpan, string)>();
        var context = new TestContext
        {
            Windows = (function, duration, name) =>
            {
                calls.Add((function, duration, name));
                return function switch
                {
                    WindowFunction.Within => Value.False,
                    WindowFunction.Count => Value.Number(3),
                    _ => RecordValue(("exit_code", Value.Number(1)))
                };
            }
        };

        Assert.Equal(Value.True, context.Eval("!within(-30s, kill) && count(-10m, die) >= 3 && last(-1m, die).exit_code == 1"));
        Assert.Equal(
            [(WindowFunction.Within, TimeSpan.FromSeconds(-30), "kill"),
             (WindowFunction.Count, TimeSpan.FromMinutes(-10), "die"),
             (WindowFunction.Last, TimeSpan.FromMinutes(-1), "die")],
            calls);
    }

    [Fact]
    public void And_or_stop_early()
    {
        var calls = 0;
        var context = new TestContext { Windows = (_, _, _) => { calls++; return Value.True; } };

        context.Eval("false && within(-1m, a)");
        context.Eval("true || within(-1m, a)");
        context.Eval("choose(true, 1, count(-1m, a))");

        Assert.Equal(0, calls);
    }
}
