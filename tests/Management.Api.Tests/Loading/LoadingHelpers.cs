using Management.Api.Plugins.Loading;

namespace Management.Api.Tests.Loading;

internal static class LoadingHelpers
{
    // A docker source most tests build on (10 lines, so events written after it start on line 11)
    public const string Sources = """
        sources:
          docker:
            type: docker
            emits:
              event:
                key: container
                data:
                  container: event.Actor.Attributes.name
                  action: event.Action
                  exit_code: int(event.Actor.Attributes.exitCode)
        """;

    public static PluginLoadResult Compile(string yaml, string? env = null) =>
        PluginCompiler.Compile("test", "test.yaml", yaml, env is null ? null : ".env", env, Notifications.BuiltinDefaults);

    // The docker source above plus the given events
    public static PluginLoadResult WithEvents(string events, string? env = null) => Compile(Sources + "\n" + events, env);

    public static PluginDefinition Ok(PluginLoadResult result)
    {
        Assert.True(result.Ok, string.Join("\n", result.Errors));
        return result.Plugin!;
    }

    public static PluginError SingleError(PluginLoadResult result, string message)
    {
        Assert.False(result.Ok);
        var error = Assert.Single(result.Errors);
        Assert.Contains(message, error.Message);
        return error;
    }

    // The repository folder, for tests of the shipped files
    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Management.Api.csproj")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
