using Management.Api.Plugins.Language;
using static Management.Api.Tests.Language.Helpers;

namespace Management.Api.Tests.Language;

public class StatementTests
{
    [Fact]
    public void Reads_a_complete_inline_event()
    {
        var statement = Parser.ParseEventStatement("""
            critical on unexpected_die if !within(60s, start) -> *
            message "{{ key }} is down"
            end on start, running if !within(2m, die) message "back after {{ duration }}"
            """);

        Assert.Equal("critical", statement.Severity);
        Assert.Equal(["unexpected_die"], statement.On.Triggers.Select(t => t.ToString()));
        Assert.Equal("(! within(1 min, start))", Print(statement.On.Condition!));
        Assert.True(statement.On.Data!.PassThrough);
        Assert.Empty(statement.On.Data.Fields);
        Assert.Equal("{{ key }} is down", statement.Message!.Text);
        Assert.Equal(["start", "running"], statement.End!.Triggers.Select(t => t.ToString()));
        Assert.Equal("(! within(2 min, die))", Print(statement.End.Condition!));
        Assert.Equal("back after {{ duration }}", statement.End.Message!.Text);
    }

    [Fact]
    public void Reads_source_outputs_and_data_fields()
    {
        var statement = Parser.ParseEventStatement(
            "on docker.event if docker.event.action == \"die\" -> exit_code = docker.event.exit_code, x = 1 + 2");

        Assert.Null(statement.Severity);
        var trigger = Assert.Single(statement.On.Triggers);
        Assert.Equal(("docker", "event"), (trigger.Source, trigger.Name));
        Assert.False(statement.On.Data!.PassThrough);
        Assert.Equal(["exit_code", "x"], statement.On.Data.Fields.Select(f => f.Name));
        Assert.Equal("(+ 1 2)", Print(statement.On.Data.Fields[1].Value));
    }

    [Fact]
    public void Minimal_event_has_only_triggers()
    {
        var statement = Parser.ParseEventStatement("on oom");

        Assert.Null(statement.On.Condition);
        Assert.Null(statement.On.Data);
        Assert.Null(statement.Message);
        Assert.Null(statement.End);
    }

    [Fact]
    public void Data_can_pass_through_and_add_fields()
    {
        var data = Parser.ParseDataSpec("*, restarts = count(-1h, die)");

        Assert.True(data.PassThrough);
        Assert.Equal("restarts", Assert.Single(data.Fields).Name);
    }

    [Fact]
    public void Reads_the_block_form_parts()
    {
        var on = Parser.ParseOnClause("unexpected_die if !within(60s, start) -> *");
        Assert.Equal("unexpected_die", Assert.Single(on.Triggers).Name);
        Assert.NotNull(on.Condition);

        var end = Parser.ParseEndClause("on start if !within(2m, die)");
        Assert.Equal("start", Assert.Single(end.Triggers).Name);
        Assert.Null(end.Message);

        Assert.Equal(["start", "running"], Parser.ParseTriggers("start, running").Select(t => t.Name));
    }

    [Theory]
    [InlineData("on a message \"m\" -> *", "expected 'end' or the end of the definition")]
    [InlineData("on a -> * if x", "expected 'message', 'end' or the end of the definition")]
    [InlineData("warning if x", "expected 'on', but found 'if'")]
    [InlineData("crashed", "expected 'on' or a severity (debug, info, warning, critical)")]
    [InlineData("on end", "'end' is a reserved word")]
    [InlineData("on a, ", "expected a trigger")]
    [InlineData("on a message x", "the message in double quotes")]
    [InlineData("on a end start", "expected 'on', but found 'start'")]
    [InlineData("on a -> b", "'=' after the field name 'b'")]
    [InlineData("on a -> b: 1", "data fields are written as name = value")]
    public void Explains_mistakes_in_event_definitions(string text, string message)
    {
        var error = Assert.Throws<LanguageException>(() => Parser.ParseEventStatement(text));

        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void Positions_are_translated_into_the_file()
    {
        var statement = Parser.ParseEventStatement("warning on a\nend on b", new TextPosition(0, 10, 5), continuationColumn: 5);

        Assert.Equal((10, 5), (statement.Position.Line, statement.Position.Column));
        Assert.Equal((11, 5), (statement.End!.Position.Line, statement.End.Position.Column));
        Assert.Equal((11, 12), (statement.End.Triggers[0].Position.Line, statement.End.Triggers[0].Position.Column));
    }
}
