using Management.Api.Plugins.Language;
using static Management.Api.Tests.Language.Helpers;

namespace Management.Api.Tests.Language;

public class CheckerTests
{
    private static TestScope Scope()
    {
        var scope = new TestScope();
        scope.Names["exit_code"] = StaticType.Number;
        scope.Names["die"] = RecordType(("exit_code", StaticType.Number), ("container", StaticType.String));
        scope.Names["event"] = StaticType.Any;
        scope.Names["items"] = StaticType.List;
        scope.Events["kill"] = RecordType();
        scope.Events["die"] = RecordType(("exit_code", StaticType.Number));
        scope.Events["start"] = RecordType();
        return scope;
    }

    private static string Error(string expression)
    {
        var result = Scope().Check(expression);
        return Assert.Single(result.Errors).Message;
    }

    [Theory]
    [InlineData("die.exit_code != 0 && !within(-30s, kill)")]
    [InlineData("event.Actor.Attributes.exitCode == 137")]       // raw input isn't typed
    [InlineData("int(event.x) > 1 && lower(event.y) == \"a\"")]
    [InlineData("last(-30s, die).exit_code != 0")]
    [InlineData("count(-10m, die) >= 3")]
    [InlineData("exit_code == null || exit_code > 0")]
    [InlineData("now() - 1h < now()")]
    [InlineData("event.list[0].title == \"x\" && length(items) > 0 && join(items, \", \") != \"\"")]
    [InlineData("choose(die.exit_code == 137, \"killed\", \"failed\") == \"killed\"")]
    public void Accepts_valid_expressions(string expression)
    {
        Assert.Empty(Scope().Check(expression).Errors);
    }

    [Theory]
    [InlineData("exit_cod == 1", "unknown name 'exit_cod' (did you mean 'exit_code'?)")]
    [InlineData("die.exitcode == 1", "'die' has no field 'exitcode' (it has: container, exit_code)")]
    [InlineData("die.exit_code == \"1\"", "a number is never equal to text")]
    [InlineData("true < 1", "can't compare true/false")]
    [InlineData("\"a\" + 1", "'+' can't combine text and a number")]
    [InlineData("!exit_code", "'!' needs true/false")]
    [InlineData("exit_code && true", "'&&' needs true/false on its left")]
    [InlineData("exit_code.x", "'exit_code' is a number, which has no fields")]
    [InlineData("within(exit_code, kill)", "must be a fixed duration")]
    [InlineData("within(-30s, kill && start)", "must be the name of an event")]
    [InlineData("within(-1m, kil)", "unknown event 'kil' (did you mean 'kill'?)")]
    [InlineData("within(-31d, kill)", "at most 30 days")]
    [InlineData("within(0s, kill)", "can't be 0")]
    [InlineData("within(-1m)", "takes 2 arguments")]
    [InlineData("last(-30s, die).exitcode == 1", "has no field 'exitcode'")]
    [InlineData("lower(1) == \"a\"", "argument 1 of lower() must be text")]
    [InlineData("before(\"a\") == \"a\"", "before() takes 2 arguments, not 1")]
    [InlineData("nope(1)", "unknown function 'nope'")]
    [InlineData("matches(event.x, \"(\")", "invalid regular expression")]
    [InlineData("within == 1", "if you meant the function, call it with parentheses: within(…)")]
    [InlineData("choose(1, 2, 3) == 2", "the first argument of choose() must be true or false")]
    [InlineData("items[\"a\"] == 1", "a list index must be a number")]
    [InlineData("die[0] == 1", "read its fields with '.'")]
    [InlineData("exit_code[0] == 1", "can't be indexed")]
    [InlineData("items < 1", "can't compare a list")]
    [InlineData("join(1, \",\") == \"\"", "argument 1 of join() must be a list")]
    public void Reports_mistakes(string expression, string message)
    {
        Assert.Contains(message, Error(expression));
    }

    [Fact]
    public void Conditions_must_be_true_or_false()
    {
        var result = Checker.CheckCondition(Parser.ParseExpression("die.exit_code"), Scope());

        Assert.Contains("a condition must be true or false", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public void Collects_windows_and_the_delay()
    {
        var result = Scope().Check("!within(60s, start) && !within(-30s, kill) && count(2m, die) == 0");

        Assert.Equal(
            [(WindowFunction.Within, TimeSpan.FromSeconds(60), "start"),
             (WindowFunction.Within, TimeSpan.FromSeconds(-30), "kill"),
             (WindowFunction.Count, TimeSpan.FromMinutes(2), "die")],
            result.Windows.Select(w => (w.Function, w.Duration, w.Event)));
        Assert.Equal(TimeSpan.FromMinutes(2), result.Delay);
    }

    [Fact]
    public void Past_windows_need_no_delay()
    {
        Assert.Equal(TimeSpan.Zero, Scope().Check("within(-30s, kill)").Delay);
    }

    [Fact]
    public void Windows_are_rejected_where_there_is_no_history()
    {
        var scope = Scope();
        scope.WindowsAllowed = false;

        Assert.Contains("can only be used in events", Assert.Single(scope.Check("within(-1m, kill)").Errors).Message);
    }

    [Fact]
    public void Infers_result_types()
    {
        var scope = Scope();

        Assert.Equal(TypeKind.Number, scope.Check("count(-1h, die) + 1").Type.Kind);
        Assert.Equal(TypeKind.Duration, scope.Check("now() - now()").Type.Kind);
        Assert.Equal(TypeKind.String, scope.Check("coalesce(null, \"a\")").Type.Kind);
        Assert.Equal(TypeKind.Any, scope.Check("event.x").Type.Kind);
        Assert.Equal(TypeKind.Number, scope.Check("last(-1h, die).exit_code").Type.Kind);
    }
}
