using Loom.Host;
using Loom.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The environment reaches loom's settings through <c>LOOM_</c> variables only, in the daemon and in <c>loom open</c>: a
/// variable without the prefix is not a setting, whatever its name, so <c>USERNAME</c> is not the user's name and
/// <c>PORT</c> not the port. The two folder variables are still read, by their full name.
/// </summary>
/// <remarks>
/// Each test sets variables of its own, named with a new id, so that no other test running at the same time reads them.
/// </remarks>
public sealed class EnvironmentSettingsScenarios : IDisposable
{
    private readonly TempFolder _root = new();
    private readonly string _id = "Probe" + Guid.NewGuid().ToString("N");
    private readonly List<string> _set = [];

    public void Dispose()
    {
        foreach (var name in _set)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        _root.Dispose();
    }

    [Fact]
    public void Loom_open_takes_a_loom_variable_as_a_setting_and_ignores_one_without_the_prefix()
    {
        Set(_id, "from-the-environment");
        Set($"LOOM_{_id}Loom", "from-a-loom-variable");

        var configuration = PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={_root.Path}"]);

        Assert.Null(configuration[_id]);
        Assert.Equal("from-a-loom-variable", configuration[$"{_id}Loom"]);
    }

    [Fact]
    public void The_daemon_takes_a_loom_variable_as_a_setting_and_ignores_one_without_the_prefix()
    {
        Set(_id, "from-the-environment");
        Set($"LOOM_{_id}Loom", "from-a-loom-variable");
        using var daemon = new DaemonFactory(_root.Path);
        _ = daemon.Token;

        var configuration = daemon.Services.GetRequiredService<IConfiguration>();

        Assert.Null(configuration[_id]);
        Assert.Equal("from-a-loom-variable", configuration[$"{_id}Loom"]);
    }

    [Fact]
    public void The_folders_come_from_the_command_line_first_then_from_their_environment_variables()
    {
        var environment = new Dictionary<string, string?>
        {
            ["LOOM_CONFIG_DIR"] = Path.Combine(_root.Path, "config-from-the-environment"),
            ["LOOM_DATA_DIR"] = Path.Combine(_root.Path, "data-from-the-environment"),
        };
        var commandLine = new ConfigurationBuilder().AddCommandLine([$"--LOOM_DATA_DIR={Path.Combine(_root.Path, "data-from-the-command-line")}"]).Build();

        var paths = LoomPaths.Resolve(commandLine, name => environment.GetValueOrDefault(name));

        Assert.Equal(Path.Combine(_root.Path, "config-from-the-environment"), paths.ConfigDir);
        Assert.Equal(Path.Combine(_root.Path, "data-from-the-command-line"), paths.DataDir);
    }

    [Fact]
    public void Without_either_the_folders_are_the_users_own()
    {
        var paths = LoomPaths.Resolve(new ConfigurationBuilder().Build(), _ => null);

        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "loom"),
            paths.ConfigDir);
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "loom"),
            paths.DataDir);
    }

    private void Set(string name, string value)
    {
        _set.Add(name);
        Environment.SetEnvironmentVariable(name, value);
    }
}
