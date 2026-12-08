using Cronos;

namespace Management.Api.Plugins.Sources;

// The cron source type's schedules (docs/plugins.md, 3.4): standard 5-field expressions, 6 fields with
// seconds first, or macros like @daily. Times are in the API's time zone, daylight saving included.
public sealed class CronSchedule
{
    private readonly CronExpression _expression;

    private CronSchedule(string text, CronExpression expression)
    {
        Text = text;
        _expression = expression;
    }

    public string Text { get; }

    // The schedule, or null with the reason it isn't valid
    public static CronSchedule? Parse(string text, out string? error)
    {
        error = null;
        var trimmed = text.Trim();
        var fields = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (!trimmed.StartsWith('@') && fields is not (5 or 6))
        {
            error = $"'{trimmed}' has {fields} field{(fields == 1 ? "" : "s")}; a cron schedule has 5 (minute hour day month weekday), "
                    + "6 (with seconds first) or is a macro like @daily";
            return null;
        }
        try
        {
            return new CronSchedule(trimmed, CronExpression.Parse(trimmed, fields == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard));
        }
        catch (CronFormatException e)
        {
            error = $"'{trimmed}' isn't a valid cron schedule: {e.Message}";
            return null;
        }
    }

    // The first run strictly after `after`, or null if there is none (e.g. 30 February). In UTC: Cronos
    // returns it with the zone's offset, which the database can't store.
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone) =>
        _expression.GetNextOccurrence(after, zone)?.ToUniversalTime();
}
