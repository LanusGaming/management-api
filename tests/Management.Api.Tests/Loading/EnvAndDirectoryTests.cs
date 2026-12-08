using Management.Api.Plugins.Loading;

namespace Management.Api.Tests.Loading;

public class EnvFileTests
{
    [Fact]
    public void Reads_variables_and_reports_bad_lines()
    {
        var errors = new List<PluginError>();
        var variables = EnvFile.Parse("A=1\n# comment\n\nB=\"x \\\"y\\\"\"\n  C = z \nbad\n1X=2\nD=\"open", ".env", errors);

        Assert.Equal("1", variables["A"]);
        Assert.Equal("x \"y\"", variables["B"]);
        Assert.Equal("z", variables["C"]);
        Assert.Equal(3, variables.Count);
        Assert.Equal([6, 7, 8], errors.Select(e => e.Line));
        Assert.Contains("expected NAME=value", errors[0].Message);
        Assert.Contains("isn't a valid variable name", errors[1].Message);
        Assert.Contains("quotes aren't closed", errors[2].Message);
    }

    [Fact]
    public void Substitutes_known_variables()
    {
        var unknown = new List<string>();
        var text = EnvFile.Substitute("${A}-${B}", new Dictionary<string, string> { ["A"] = "x" }, unknown.Add);

        Assert.Equal("x-${B}", text);
        Assert.Single(unknown);
    }
}

public sealed class PluginDirectoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("plugins-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void Finds_file_and_folder_plugins()
    {
        Write("docker.yaml", "x");
        Write("kemono/plugin.yaml", "x");
        Write("kemono/.env", "A=1");
        Write("_disabled.yaml", "x");
        Write(".hidden/plugin.yaml", "x");
        Write("notifications.default.yaml", "x");
        Write("README.md", "x");

        var (plugins, errors) = PluginDirectory.Scan(_root);

        Assert.Empty(errors);
        Assert.Equal(["docker", "kemono"], plugins.Select(p => p.Id));
        Assert.Null(plugins[0].EnvPath);
        Assert.EndsWith(Path.Combine("kemono", ".env"), plugins[1].EnvPath);
    }

    [Fact]
    public void Reports_layout_mistakes()
    {
        Write("old.yml", "x");
        Write("Bad.yaml", "x");
        Write("empty/notes.txt", "x");
        Write("both.yaml", "x");
        Write("both/plugin.yaml", "x");

        var (plugins, errors) = PluginDirectory.Scan(_root);

        Assert.Empty(plugins);
        Assert.Equal(4, errors.Count);
        Assert.Contains(errors, e => e.Message.Contains(".yaml, not .yml"));
        Assert.Contains(errors, e => e.Message.Contains("isn't a valid plugin name"));
        Assert.Contains(errors, e => e.Message.Contains("needs a plugin.yaml"));
        Assert.Contains(errors, e => e.Message.Contains("both a file both.yaml and a folder both/"));
    }

    [Fact]
    public void Loads_a_plugin_with_its_env_and_relative_error_paths()
    {
        Write("app/plugin.yaml", """
            sources:
              docker:
                type: docker
                include: ["${APP}"]
                emits:
                  event: {}
            events:
              a: on nope
            """);
        Write("app/.env", "APP=jellyfin");

        var (plugins, _) = PluginDirectory.Scan(_root);
        var result = PluginDirectory.Load(_root, plugins[0], Notifications.BuiltinDefaults);

        var error = Assert.Single(result.Errors);
        Assert.Equal(Path.Combine("app", "plugin.yaml"), error.File);
        Assert.Equal(8, error.Line);
    }

    [Fact]
    public void Missing_defaults_file_means_built_in_defaults()
    {
        var (defaults, errors) = PluginDirectory.LoadDefaults(_root);

        Assert.Empty(errors);
        Assert.Same(Notifications.BuiltinDefaults, defaults);
    }

    [Fact]
    public void Incomplete_defaults_fall_back_with_an_error()
    {
        Write("notifications.default.yaml", "critical:\n  on_trigger:\n    ntfy: { priority: high }");

        var (defaults, errors) = PluginDirectory.LoadDefaults(_root);

        Assert.Same(Notifications.BuiltinDefaults, defaults);
        Assert.Contains(errors, e => e.Message.Contains("must set every setting"));
        Assert.Contains(errors, e => e.Message.Contains("'warning' is missing"));
    }
}
