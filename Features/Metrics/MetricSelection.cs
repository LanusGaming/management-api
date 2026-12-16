using Management.Api.Features.Shared;

namespace Management.Api.Features.Metrics;

// Full metric names (docs/api.md, section 5): host.<metric> or container.<name>.<metric>
public static class MetricNames
{
    public const string HostPrefix = "host.";
    public const string ContainerPrefix = "container.";

    public static string Host(string metric) => HostPrefix + metric;
    public static string Container(string name, string metric) => $"{ContainerPrefix}{name}.{metric}";

    // The metrics every container has, and their columns in ContainerMetrics (rollups: <column>Avg/Min/Max)
    public static readonly IReadOnlyDictionary<string, string> ContainerColumns = new Dictionary<string, string>
    {
        ["cpu.percent"] = "CpuPercent",
        ["memory.used"] = "MemoryBytes",
        ["net.rx"] = "NetworkRxBytesPerSecond",
        ["net.tx"] = "NetworkTxBytesPerSecond",
        ["file.read"] = "FileReadBytesPerSecond",
        ["file.write"] = "FileWriteBytesPerSecond",
    };

    // The unit of a metric, from its family; `metric` is the part after the target ("net.br0.rx").
    // The API is the only place that knows units; the dashboard formats by them.
    public static string Unit(string metric) => metric switch
    {
        _ when metric.EndsWith(".percent") || metric.EndsWith(".busy") || metric == "cpu.iowait" => "percent",
        _ when metric.StartsWith("memory.") => "bytes",
        _ when metric.EndsWith(".rx") || metric.EndsWith(".tx") || metric.EndsWith(".read") || metric.EndsWith(".write") => "bytesPerSecond",
        _ when metric.StartsWith("temp.") => "celsius",
        _ when metric.StartsWith("fan.") => "rpm",
        _ when metric.StartsWith("power.") => "watts",
        _ => "number",
    };
}

// The `metric` parameter: full names or * patterns; a series is wanted if any of them matches its full
// name. None given: everything.
public sealed record MetricSelection(Pattern[] Patterns)
{
    public static MetricSelection From(string[] metric) => new(Pattern.ParseAll(metric));

    public bool Matches(string fullName) => Pattern.AnyMatches(Patterns, fullName);

    // To skip the host query when no pattern can match a host series
    public bool CanMatchHost => Patterns.Length == 0 || Patterns.Any(p => p.CanStartWith(MetricNames.HostPrefix));

    // The container metrics some pattern could match (none: the container query is skipped)
    public List<string> ContainerMetrics => MetricNames.ContainerColumns.Keys
        .Where(m => Patterns.Length == 0 || Patterns.Any(p => p.CanStartWith(MetricNames.ContainerPrefix) && p.CanEndWith("." + m)))
        .ToList();
}
