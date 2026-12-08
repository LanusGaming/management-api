using Management.Api.Plugins.Language;

namespace Management.Api.Tests.Language;

public class TemplateTests
{
    private static readonly TimeZoneInfo PlusOne =
        TimeZoneInfo.CreateCustomTimeZone("plus-one", TimeSpan.FromHours(1), "plus-one", "plus-one");

    private static string Render(string template, TestContext? context = null) =>
        Template.Parse(template, TextPosition.Start).Render(context ?? new TestContext(), PlusOne);

    [Fact]
    public void Fills_in_placeholders()
    {
        var context = new TestContext();
        context.Names["key"] = Value.String("jellyfin");
        context.Names["exit_code"] = Value.Number(137);

        Assert.Equal("jellyfin crashed (exit code 137)", Render("{{ key }} crashed (exit code {{ exit_code }})", context));
    }

    [Fact]
    public void Formats_values_for_people()
    {
        var context = new TestContext();
        context.Names["duration"] = Value.Duration(TimeSpan.FromMinutes(65));
        context.Names["when"] = Value.Time(context.Now.AddMinutes(-30));

        Assert.Equal("down for 1 h 5 min since 12:30, []", Render("down for {{ duration }} since {{ when }}, [{{ missing }}]", context));
    }

    [Fact]
    public void Placeholders_can_hold_expressions()
    {
        var context = new TestContext { Windows = (_, _, _) => Value.Number(4) };

        Assert.Equal("crashed 4 times, }}", Render("crashed {{ count(-10m, die) }} times, {{ \"}}\" }}", context));
    }

    [Fact]
    public void Backslash_keeps_braces()
    {
        Assert.Equal("{{ literal }}", Render("\\{{ literal }}"));
    }

    [Theory]
    [InlineData("a {{ b", "'{{' isn't closed")]
    [InlineData("a {{  }}", "is empty")]
    [InlineData("a {{ b + }}", "expected a value")]
    public void Explains_mistakes(string template, string message)
    {
        var error = Assert.Throws<LanguageException>(() => Template.Parse(template, TextPosition.Start));

        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void Error_positions_are_inside_the_file()
    {
        var error = Assert.Throws<LanguageException>(() => Template.Parse("ok {{ a + }}", new TextPosition(0, 4, 10)));

        Assert.Equal((4, 20), (error.Position.Line, error.Position.Column));
    }
}
