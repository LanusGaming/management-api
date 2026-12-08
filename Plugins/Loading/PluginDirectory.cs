using System.Text.RegularExpressions;

namespace Management.Api.Plugins.Loading;

// Where one plugin's files are
public sealed record PluginFiles(string Id, string YamlPath, string? EnvPath);

// The plugin folder (spec 1.1): <id>.yaml files and <id>/ folders with plugin.yaml (+ .env), plus
// notifications.default.yaml. Names starting with . or _ are ignored.
public static partial class PluginDirectory
{
    [GeneratedRegex("^[a-z][a-z0-9-]*$")]
    private static partial Regex IdPattern();

    public static (List<PluginFiles> Plugins, List<PluginError> Errors) Scan(string root)
    {
        var plugins = new List<PluginFiles>();
        var errors = new List<PluginError>();

        if (!Directory.Exists(root))
        {
            errors.Add(new PluginError(root, 1, 1, "the plugin folder doesn't exist"));
            return (plugins, errors);
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(root).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            if (name.StartsWith('.') || name.StartsWith('_'))
                continue;

            if (Directory.Exists(entry))
            {
                if (!IdPattern().IsMatch(name) || name == SystemPluginId)
                {
                    errors.Add(new PluginError(name, 1, 1, InvalidId(name)));
                    continue;
                }
                var yaml = Path.Combine(entry, "plugin.yaml");
                if (!File.Exists(yaml))
                {
                    errors.Add(new PluginError(name, 1, 1, "a plugin folder needs a plugin.yaml"));
                    continue;
                }
                var env = Path.Combine(entry, ".env");
                plugins.Add(new PluginFiles(name, yaml, File.Exists(env) ? env : null));
                continue;
            }

            if (name == Notifications.DefaultsFileName)
                continue;
            if (name.EndsWith(".yml", StringComparison.Ordinal))
            {
                errors.Add(new PluginError(name, 1, 1, "plugin files end in .yaml, not .yml"));
                continue;
            }
            if (!name.EndsWith(".yaml", StringComparison.Ordinal))
                continue;

            var id = name[..^".yaml".Length];
            if (!IdPattern().IsMatch(id) || id == SystemPluginId)
            {
                errors.Add(new PluginError(name, 1, 1, InvalidId(id)));
                continue;
            }
            plugins.Add(new PluginFiles(id, entry, null));
        }

        foreach (var duplicate in plugins.GroupBy(p => p.Id).Where(g => g.Count() > 1).ToList())
        {
            errors.Add(new PluginError(duplicate.Key, 1, 1,
                $"there is both a file {duplicate.Key}.yaml and a folder {duplicate.Key}/; keep one"));
            plugins.RemoveAll(p => p.Id == duplicate.Key);
        }

        return (plugins, errors);
    }

    // The API's own events are stored as plugin "plugins"
    public const string SystemPluginId = "plugins";

    private static string InvalidId(string id) => id == SystemPluginId
        ? $"'{id}' is reserved for the API's own events; choose another name"
        :
        $"'{id}' isn't a valid plugin name (lowercase letters, digits and -, starting with a letter)";

    public static PluginLoadResult Load(string root, PluginFiles files,
        IReadOnlyDictionary<Severity, NotificationSettings> defaults)
    {
        var yamlName = Path.GetRelativePath(root, files.YamlPath);
        try
        {
            var yaml = File.ReadAllText(files.YamlPath);
            var env = files.EnvPath is null ? null : File.ReadAllText(files.EnvPath);
            var envName = files.EnvPath is null ? null : Path.GetRelativePath(root, files.EnvPath);
            return PluginCompiler.Compile(files.Id, yamlName, yaml, envName, env, defaults);
        }
        catch (IOException e)
        {
            return new PluginLoadResult(files.Id, null, [new PluginError(yamlName, 1, 1, $"can't read the file: {e.Message}")]);
        }
    }

    // Without the file the built-in defaults apply; a broken file also falls back to them (with errors)
    public static (IReadOnlyDictionary<Severity, NotificationSettings> Defaults, IReadOnlyList<PluginError> Errors) LoadDefaults(string root)
    {
        var path = Path.Combine(root, Notifications.DefaultsFileName);
        if (!File.Exists(path))
            return (Notifications.BuiltinDefaults, []);
        try
        {
            return Notifications.ParseDefaults(File.ReadAllText(path), Notifications.DefaultsFileName);
        }
        catch (IOException e)
        {
            return (Notifications.BuiltinDefaults, [new PluginError(Notifications.DefaultsFileName, 1, 1, $"can't read the file: {e.Message}")]);
        }
    }
}
