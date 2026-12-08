using Management.Api.Plugins.Sources;

namespace Management.Api.Plugins.Loading;

public enum SettingKind { Text, List }

// What the loader needs to know about a source type (the runtime side lives in Plugins/Sources)
public sealed record SourceTypeInfo(
    string Name,
    // Variable holding the raw input in `data` mappings; null = the type has no data
    string? RawVariable,
    // Output names the type provides; null = the plugin names its outputs
    IReadOnlyList<string>? FixedOutputs,
    // Exactly one output
    bool SingleOutput,
    IReadOnlyDictionary<string, SettingKind> Settings,
    // Only for the API's built-in plugin
    bool Internal = false,
    // Settings that must be given (and not be empty)
    IReadOnlyList<string>? Required = null,
    // Text settings of each output (next to key and data); all of them must be given
    IReadOnlyList<string>? OutputSettings = null,
    // Checks an output setting's value: (setting, value) → error or null
    Func<string, string, string?>? CheckOutputSetting = null);

public static class SourceTypes
{
    public static readonly IReadOnlyDictionary<string, SourceTypeInfo> All = new Dictionary<string, SourceTypeInfo>
    {
        ["docker"] = new("docker", "event", null, true, new Dictionary<string, SettingKind>
        {
            ["include"] = SettingKind.List,
            ["exclude"] = SettingKind.List,
        }),
        ["plugin"] = new("plugin", null, ["loaded"], false, new Dictionary<string, SettingKind>()),
        // Each output is an endpoint: POST /api/hooks/<plugin>/<source>/<output>
        ["webhook"] = new("webhook", "request", null, false, new Dictionary<string, SettingKind>
        {
            ["token"] = SettingKind.Text,
        }, Required: ["token"]),
        // Each output fires on its own schedule (Plugins/Sources/CronSchedule.cs)
        ["cron"] = new("cron", null, null, false, new Dictionary<string, SettingKind>(),
            OutputSettings: ["cron"],
            CheckOutputSetting: (_, value) =>
            {
                CronSchedule.Parse(value, out var error);
                return error;
            }),
        // The API's own events (Plugins/Hosting/SystemPlugin.cs)
        ["system"] = new("system", "event", ["load_failed", "loaded", "runtime_error"], false,
            new Dictionary<string, SettingKind>(), Internal: true),
    };

    public static IEnumerable<string> Public => All.Values.Where(t => !t.Internal).Select(t => t.Name);
}
