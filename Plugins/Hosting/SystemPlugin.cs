using Management.Api.Plugins.Loading;

namespace Management.Api.Plugins.Hosting;

// The API's own events, written as a plugin like any other (stored as plugin "plugins"):
// a plugin that can't be loaded (a state until it loads again) and errors while evaluating rules
// (spec 7.1, 7.2). The host feeds the `system` source.
public static class SystemPlugin
{
    public const string Yaml = """
        description: The API's own events about plugins

        sources:
          system:
            type: system
            emits:
              load_failed:
                key: plugin
                data:
                  plugin: event.plugin
                  reason: event.reason
              loaded:
                key: plugin
                data:
                  plugin: event.plugin
              runtime_error:
                key: plugin
                data:
                  plugin: event.plugin
                  failed_event: event.failed_event
                  reason: event.reason

        events:
          load_failed: |
            warning on system.load_failed -> *
            message "plugin {{ plugin }} can't be loaded (a version that loaded before keeps running): {{ reason }}"
            end on system.loaded message "plugin {{ plugin }} loads again"

          runtime_error: |
            warning on system.runtime_error -> *
            message "plugin {{ plugin }}, event {{ failed_event }}: {{ reason }}"

        notifications:
          runtime_error:
            on_trigger:
              ntfy: { cooldown: 1h }
        """;

    public static PluginDefinition Compile(IReadOnlyDictionary<Severity, NotificationSettings> defaults)
    {
        var result = PluginCompiler.Compile(PluginDirectory.SystemPluginId, "(built-in)", Yaml, null, null, defaults, builtIn: true);
        return result.Plugin ?? throw new InvalidOperationException(
            "the built-in plugin doesn't load: " + string.Join("; ", result.Errors));
    }
}
