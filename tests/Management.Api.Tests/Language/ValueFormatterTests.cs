using Management.Api.Plugins.Language;

namespace Management.Api.Tests.Language;

public class ValueFormatterTests
{
    [Theory]
    [InlineData(45, "45 s")]
    [InlineData(200, "3 min 20 s")]
    [InlineData(180, "3 min")]
    [InlineData(720, "12 min")]
    [InlineData(3900, "1 h 5 min")]
    [InlineData(7200, "2 h")]
    [InlineData(183600, "2 d 3 h")]
    [InlineData(-30, "-30 s")]
    public void Durations_read_naturally(double seconds, string expected)
    {
        Assert.Equal(expected, ValueFormatter.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(3, "3")]
    [InlineData(2.5, "2.5")]
    [InlineData(-1, "-1")]
    [InlineData(1.0 / 3, "0.3333333333")]
    public void Numbers_have_no_trailing_zeros(double number, string expected)
    {
        Assert.Equal(expected, ValueFormatter.FormatNumber(number));
    }

    [Fact]
    public void Times_show_the_date_only_when_not_today()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus-one", TimeSpan.FromHours(1), "plus-one", "plus-one");
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal("09:15", ValueFormatter.FormatTime(new DateTimeOffset(2026, 12, 8, 8, 15, 0, TimeSpan.Zero), zone, now));
        Assert.Equal("2026-12-07 23:30", ValueFormatter.FormatTime(new DateTimeOffset(2026, 12, 7, 22, 30, 0, TimeSpan.Zero), zone, now));
    }
}
