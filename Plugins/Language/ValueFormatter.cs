using System.Globalization;

namespace Management.Api.Plugins.Language;

// How values look inside messages ({{ … }}): durations as words, times in local time, numbers
// without trailing zeros, null as nothing (spec 5.8)
public static class ValueFormatter
{
    public static string Format(Value value, TimeZoneInfo zone, DateTimeOffset now) => value.Kind switch
    {
        ValueKind.Null => "",
        ValueKind.Bool => value.AsBool ? "true" : "false",
        ValueKind.Number => FormatNumber(value.AsNumber),
        ValueKind.String => value.AsString,
        ValueKind.Duration => FormatDuration(value.AsDuration),
        ValueKind.Time => FormatTime(value.AsTime, zone, now),
        ValueKind.List => string.Join(", ", value.AsList.Select(item => Format(item, zone, now))),
        _ => ""
    };

    public static string FormatNumber(double number) =>
        Math.Abs(number) < 1e15 && number == Math.Truncate(number)
            ? ((long)number).ToString(CultureInfo.InvariantCulture)
            : number.ToString("0.##########", CultureInfo.InvariantCulture);

    // 45 s, 3 min 20 s, 12 min, 1 h 5 min, 2 d 3 h
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            return "-" + FormatDuration(duration.Negate());

        if (duration < TimeSpan.FromMinutes(1))
            return $"{(int)duration.TotalSeconds} s";
        if (duration < TimeSpan.FromMinutes(10))
            return duration.Seconds == 0 ? $"{duration.Minutes} min" : $"{duration.Minutes} min {duration.Seconds} s";
        if (duration < TimeSpan.FromHours(1))
            return $"{duration.Minutes} min";
        if (duration < TimeSpan.FromDays(1))
            return duration.Minutes == 0 ? $"{duration.Hours} h" : $"{duration.Hours} h {duration.Minutes} min";
        return duration.Hours == 0 ? $"{(int)duration.TotalDays} d" : $"{(int)duration.TotalDays} d {duration.Hours} h";
    }

    // 14:03 today, otherwise 2026-12-07 14:03, in the given time zone
    public static string FormatTime(DateTimeOffset time, TimeZoneInfo zone, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(time, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        return local.Date == today
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}
