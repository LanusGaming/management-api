using Management.Api.Features.Shared;

namespace Management.Api.Features.Metrics;

// One match[n] group as it arrives in the query string: ?match[0].target=host&match[0].metric=cpu.percent
public sealed class MetricGroupQuery
{
    public string[]? Target { get; set; }
    public string[]? Metric { get; set; }
}

// Which target/metric combinations a request wants (docs/api.md, sections 2 and 5). Each group: every
// listed target × every listed metric (none listed = all). A combination is wanted if any group wants it.
public sealed record MetricGroup(Pattern[] Targets, Pattern[] Metrics)
{
    public const string HostTarget = "host";
    public const string ContainerPrefix = "container.";

    public bool Matches(string target, string metric) =>
        Pattern.AnyMatches(Targets, target) && Pattern.AnyMatches(Metrics, metric);

    public bool WantsHost => Pattern.AnyMatches(Targets, HostTarget);

    // Patterns for container names; null = all containers, empty = none
    public Pattern[]? ContainerNames
    {
        get
        {
            if (Targets.Length == 0 || Targets.Any(t => t.Text is "*" or "container.*"))
                return null;
            return Targets.Where(t => t.Text.StartsWith(ContainerPrefix))
                .Select(t => Pattern.Parse(t.Text[ContainerPrefix.Length..]))
                .ToArray();
        }
    }

    public static string ContainerTarget(string name) => ContainerPrefix + name;

    // Plain target/metric parameters are one group; match[n] are more. No selection at all = everything.
    public static List<MetricGroup> From(string[] target, string[] metric, List<MetricGroupQuery>? match,
        Dictionary<string, string[]> errors)
    {
        var groups = new List<MetricGroup>();
        if (target.Length > 0 || metric.Length > 0 || match is not { Count: > 0 })
            groups.Add(new MetricGroup(Pattern.ParseAll(target), Pattern.ParseAll(metric)));
        foreach (var group in match ?? [])
            groups.Add(new MetricGroup(Pattern.ParseAll(group.Target), Pattern.ParseAll(group.Metric)));

        var invalid = groups.SelectMany(g => g.Targets)
            .Where(t => t.Text is not (HostTarget or "*") && !t.Text.StartsWith(ContainerPrefix))
            .Select(t => t.Text).Distinct().ToList();
        if (invalid.Count > 0)
            errors["target"] = [.. invalid.Select(t => $"'{t}' isn't a target: use host or container.<name>")];
        return groups;
    }
}
