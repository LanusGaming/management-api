using System.Text.RegularExpressions;
using Management.Api.Plugins.Language;
using YamlDotNet.RepresentationModel;

namespace Management.Api.Plugins.Loading;

// ntfy's priority levels
public enum NtfyPriority { Min = 1, Low, Default, High, Urgent }

public sealed record NtfySettings(
    bool Enabled, NtfyPriority Priority, string Topic, TimeSpan Delay, TimeSpan Cooldown, TimeSpan? Repeat, bool FallbackToEmail);

public sealed record EmailSettings(bool Enabled, bool Important, TimeSpan Delay, TimeSpan Cooldown, TimeSpan? Repeat);

public sealed record PhaseSettings(NtfySettings Ntfy, EmailSettings Email);

// Complete settings for one event (or one severity in the defaults)
public sealed record NotificationSettings(PhaseSettings OnTrigger, PhaseSettings OnEnd);

// Settings given in one entry ("on_trigger.ntfy.priority" → value); merged over defaults
public sealed class NotificationChanges
{
    public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
}

// Parsing and merging of notification settings (spec 6)
public static partial class Notifications
{
    public const string DefaultsFileName = "notifications.default.yaml";

    private static readonly string[] Phases = ["on_trigger", "on_end"];

    private static readonly IReadOnlyDictionary<string, string[]> ChannelSettings = new Dictionary<string, string[]>
    {
        ["ntfy"] = ["enabled", "priority", "topic", "delay", "cooldown", "repeat", "fallback"],
        ["email"] = ["enabled", "important", "delay", "cooldown", "repeat"],
    };

    // Every setting a complete entry has; `repeat` only exists for on_trigger
    public static IEnumerable<string> AllPaths =>
        from phase in Phases
        from channel in ChannelSettings
        from setting in channel.Value
        where !(phase == "on_end" && setting == "repeat")
        select $"{phase}.{channel.Key}.{setting}";

    // The shipped defaults (also used when notifications.default.yaml is missing or broken)
    public static readonly IReadOnlyDictionary<Severity, NotificationSettings> BuiltinDefaults = new Dictionary<Severity, NotificationSettings>
    {
        [Severity.Critical] = new(
            new(new(true, NtfyPriority.Urgent, "server", TimeSpan.Zero, TimeSpan.Zero, null, true),
                new(false, true, TimeSpan.Zero, TimeSpan.Zero, null)),
            new(new(true, NtfyPriority.Low, "server", TimeSpan.Zero, TimeSpan.Zero, null, false),
                new(false, false, TimeSpan.Zero, TimeSpan.Zero, null))),
        [Severity.Warning] = new(
            new(new(true, NtfyPriority.Default, "server", TimeSpan.Zero, TimeSpan.Zero, null, true),
                new(false, false, TimeSpan.Zero, TimeSpan.Zero, null)),
            new(new(true, NtfyPriority.Low, "server", TimeSpan.Zero, TimeSpan.Zero, null, false),
                new(false, false, TimeSpan.Zero, TimeSpan.Zero, null))),
        [Severity.Info] = new(
            new(new(true, NtfyPriority.Low, "server", TimeSpan.Zero, TimeSpan.Zero, null, false),
                new(false, false, TimeSpan.Zero, TimeSpan.Zero, null)),
            new(new(false, NtfyPriority.Low, "server", TimeSpan.Zero, TimeSpan.Zero, null, false),
                new(false, false, TimeSpan.Zero, TimeSpan.Zero, null))),
    };

    public static readonly IReadOnlyList<Severity> NotifyingSeverities = [Severity.Info, Severity.Warning, Severity.Critical];

    // notifications.default.yaml: info, warning and critical, each with every setting.
    // On any error the built-in defaults are returned together with the errors.
    public static (IReadOnlyDictionary<Severity, NotificationSettings> Defaults, IReadOnlyList<PluginError> Errors) ParseDefaults(
        string text, string file)
    {
        var source = new YamlSource(file, text);
        var root = source.LoadRoot();
        var result = new Dictionary<Severity, NotificationSettings>();

        if (root is not null)
        {
            var seen = new HashSet<Severity>();
            foreach (var (keyNode, valueNode) in root.Children)
            {
                var key = YamlSource.Key(keyNode);
                if (key is not ("info" or "warning" or "critical"))
                {
                    source.Error(keyNode, key == "debug"
                        ? "debug events never notify, so they have no notification settings"
                        : $"'{key}' isn't a severity; this file contains info, warning and critical");
                    continue;
                }

                var severity = Enum.Parse<Severity>(key, ignoreCase: true);
                seen.Add(severity);
                if (ParseEntry(source, valueNode, key, allowEnd: true) is not { } changes)
                    continue;

                var missing = AllPaths.Where(path => !changes.Values.ContainsKey(path)).ToList();
                if (missing.Count > 0)
                {
                    source.Error(keyNode, $"'{key}' must set every setting, because this file defines the defaults; missing: {string.Join(", ", missing)}");
                    continue;
                }
                result[severity] = Apply(BuiltinDefaults[severity], changes);
            }

            foreach (var severity in NotifyingSeverities.Where(s => !seen.Contains(s)))
                source.Error(TextPosition.Start, $"'{severity.ToString().ToLowerInvariant()}' is missing");
        }

        return source.Errors.Count == 0
            ? (result, source.Errors)
            : (BuiltinDefaults, source.Errors);
    }

    // One entry (a severity or an event): on_trigger / on_end → ntfy / email → settings. Null after errors.
    internal static NotificationChanges? ParseEntry(YamlSource source, YamlNode node, string name, bool allowEnd)
    {
        var errorsBefore = source.Errors.Count;
        var changes = new NotificationChanges();

        if (source.Mapping(node, $"the notification settings of '{name}'") is not { } entry)
            return null;

        foreach (var (phaseNode, phaseValue) in entry.Children)
        {
            var phase = YamlSource.Key(phaseNode);
            if (!Phases.Contains(phase))
            {
                source.Error(phaseNode, $"expected on_trigger or on_end, not '{phase}'");
                continue;
            }
            if (phase == "on_end" && !allowEnd)
            {
                source.Error(phaseNode, $"'{name}' is a moment (it has no 'end'), so it has no on_end notifications");
                continue;
            }
            if (source.Mapping(phaseValue, phase) is not { } channels)
                continue;

            foreach (var (channelNode, channelValue) in channels.Children)
            {
                var channel = YamlSource.Key(channelNode);
                if (!ChannelSettings.TryGetValue(channel, out var allowed))
                {
                    source.Error(channelNode, $"expected ntfy or email, not '{channel}'");
                    continue;
                }
                if (source.Mapping(channelValue, channel) is not { } settings)
                    continue;

                foreach (var (settingNode, settingValue) in settings.Children)
                {
                    var setting = YamlSource.Key(settingNode);
                    if (!allowed.Contains(setting))
                    {
                        source.Error(settingNode, $"{channel} has no setting '{setting}' (it has: {string.Join(", ", allowed)})");
                        continue;
                    }
                    if (setting == "repeat" && phase == "on_end")
                    {
                        source.Error(settingNode, "repeat only exists for on_trigger (it reminds you while a state stays open)");
                        continue;
                    }
                    if (source.Scalar(settingValue, setting) is not { } scalar)
                        continue;

                    if (ParseSetting(setting, scalar.Value ?? "", out var value) is { } error)
                        source.Error(settingValue, error);
                    else
                        changes.Values[$"{phase}.{channel}.{setting}"] = value;
                }
            }
        }

        return source.Errors.Count == errorsBefore ? changes : null;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex TopicPattern();

    // The value of one setting; returns an error message, or null and the value
    private static string? ParseSetting(string setting, string text, out object? value)
    {
        value = null;
        switch (setting)
        {
            case "enabled" or "important":
                if (text is not ("true" or "false"))
                    return $"{setting} must be true or false";
                value = text == "true";
                return null;
            case "priority":
                if (text is not ("min" or "low" or "default" or "high" or "urgent"))
                    return "priority must be min, low, default, high or urgent";
                value = Enum.Parse<NtfyPriority>(text, ignoreCase: true);
                return null;
            case "topic":
                if (!TopicPattern().IsMatch(text))
                    return "a topic consists of letters, digits, - and _ (at most 64)";
                value = text;
                return null;
            case "fallback":
                if (text is not ("email" or "off"))
                    return "fallback must be email or off";
                value = text == "email";
                return null;
            case "repeat":
                if (text == "off")
                    return null;
                if (ParseDuration(text) is not { } repeat || repeat <= TimeSpan.Zero)
                    return "repeat must be off or a duration like 6h";
                value = repeat;
                return null;
            default: // delay, cooldown
                if (ParseDuration(text) is not { } duration || duration < TimeSpan.Zero)
                    return $"{setting} must be a duration like 10m (0s for none)";
                value = duration;
                return null;
        }
    }

    // A single duration literal such as 10m or 0s
    public static TimeSpan? ParseDuration(string text)
    {
        try
        {
            var tokens = Lexer.Tokenize(text, TextPosition.Start);
            return tokens is [{ Kind: TokenKind.Duration } duration, { Kind: TokenKind.EndOfText }] ? (TimeSpan)duration.Value! : null;
        }
        catch (LanguageException)
        {
            return null;
        }
    }

    public static NotificationSettings Apply(NotificationSettings settings, NotificationChanges changes)
    {
        foreach (var (path, value) in changes.Values)
            settings = Set(settings, path, value);
        return settings;
    }

    private static NotificationSettings Set(NotificationSettings settings, string path, object? value)
    {
        var parts = path.Split('.');
        var phase = parts[0] == "on_trigger" ? settings.OnTrigger : settings.OnEnd;
        phase = parts[1] == "ntfy"
            ? phase with { Ntfy = SetNtfy(phase.Ntfy, parts[2], value) }
            : phase with { Email = SetEmail(phase.Email, parts[2], value) };
        return parts[0] == "on_trigger" ? settings with { OnTrigger = phase } : settings with { OnEnd = phase };
    }

    private static NtfySettings SetNtfy(NtfySettings ntfy, string setting, object? value) => setting switch
    {
        "enabled" => ntfy with { Enabled = (bool)value! },
        "priority" => ntfy with { Priority = (NtfyPriority)value! },
        "topic" => ntfy with { Topic = (string)value! },
        "delay" => ntfy with { Delay = (TimeSpan)value! },
        "cooldown" => ntfy with { Cooldown = (TimeSpan)value! },
        "repeat" => ntfy with { Repeat = (TimeSpan?)value },
        _ => ntfy with { FallbackToEmail = (bool)value! }
    };

    private static EmailSettings SetEmail(EmailSettings email, string setting, object? value) => setting switch
    {
        "enabled" => email with { Enabled = (bool)value! },
        "important" => email with { Important = (bool)value! },
        "delay" => email with { Delay = (TimeSpan)value! },
        "cooldown" => email with { Cooldown = (TimeSpan)value! },
        _ => email with { Repeat = (TimeSpan?)value }
    };
}
