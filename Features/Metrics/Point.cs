namespace Management.Api.Features.Metrics;

// One bucket of a metric: when it starts (ms since 1970, UTC) and the average, smallest and largest value
// in it. History and stream both answer { "<full metric name>": [points, oldest first] }; a live sample is
// a point whose three values are equal.
public sealed record Point(long Time, double Avg, double Min, double Max)
{
    public static long Milliseconds(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
