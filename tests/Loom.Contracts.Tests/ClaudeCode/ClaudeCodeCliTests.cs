using Loom.Cli.ClaudeCode;
using Loom.Testing;

namespace Loom.Contracts.Tests.ClaudeCode;

/// <summary>
/// How loom finds Claude Code when <c>ClaudeCode:Cli</c> is empty: on Windows an npm install puts only the
/// <c>claude.cmd</c> shim on <c>PATH</c>, which a process cannot start without a shell, so loom does what the shim does:
/// it starts the <c>claude.exe</c> the package ships, as current versions do, or the older ones' <c>cli.js</c> with
/// <c>node</c>. The folders are real, the operating system is a parameter, so the same
/// tests run on Linux.
/// </summary>
public sealed class ClaudeCodeCliTests : IDisposable
{
    private readonly TempFolder _root = new();

    [Fact]
    public void On_windows_an_npm_shim_on_the_path_is_resolved_to_its_cli_js_started_with_node()
    {
        var npm = Npm("npm");

        var cli = ClaudeCodeCli.Resolve(null, [Folder("empty"), npm], windows: true);

        Assert.Equal("node", cli.FileName);
        Assert.Equal([CliJs(npm)], cli.LeadingArguments);
    }

    [Fact]
    public void On_windows_an_npm_shim_whose_package_ships_claude_exe_is_resolved_to_that_program()
    {
        var npm = Folder("npm");
        Touch(Path.Combine(npm, "claude.cmd"));
        var shipped = Path.Combine(npm, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
        Touch(shipped);

        var cli = ClaudeCodeCli.Resolve(null, [Folder("empty"), npm], windows: true);

        Assert.Equal(shipped, cli.FileName);
        Assert.Empty(cli.LeadingArguments);
    }

    [Fact]
    public void On_windows_a_package_claude_exe_without_the_shim_is_not_taken()
    {
        var stray = Folder("stray");
        Touch(Path.Combine(stray, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe"));

        var cli = ClaudeCodeCli.Resolve(null, [stray], windows: true);

        Assert.Equal("claude", cli.FileName);
    }

    [Fact]
    public void On_windows_the_node_next_to_the_shim_is_used_when_there_is_one_as_the_shim_does()
    {
        var npm = Npm("npm");
        Touch(Path.Combine(npm, "node.exe"));

        var cli = ClaudeCodeCli.Resolve("", [npm], windows: true);

        Assert.Equal(Path.Combine(npm, "node.exe"), cli.FileName);
        Assert.Equal([CliJs(npm)], cli.LeadingArguments);
    }

    [Fact]
    public void On_windows_a_native_claude_exe_found_first_on_the_path_is_started_as_is()
    {
        var native = Folder("native");
        Touch(Path.Combine(native, "claude.exe"));

        var cli = ClaudeCodeCli.Resolve(null, [native, Npm("npm")], windows: true);

        Assert.Equal(Path.Combine(native, "claude.exe"), cli.FileName);
        Assert.Empty(cli.LeadingArguments);
    }

    [Fact]
    public void On_windows_a_shim_without_its_cli_js_is_skipped()
    {
        var broken = Folder("broken");
        Touch(Path.Combine(broken, "claude.cmd"));
        var npm = Npm("npm");

        var cli = ClaudeCodeCli.Resolve(null, [broken, npm], windows: true);

        Assert.Equal([CliJs(npm)], cli.LeadingArguments);
    }

    [Fact]
    public void Without_claude_on_the_path_the_name_claude_is_kept_so_that_starting_it_names_the_setting()
    {
        var cli = ClaudeCodeCli.Resolve(null, [Folder("empty")], windows: true);

        Assert.Equal("claude", cli.FileName);
        Assert.Empty(cli.LeadingArguments);
    }

    [Fact]
    public void Outside_windows_claude_is_started_by_name_since_the_npm_link_runs_directly()
    {
        var cli = ClaudeCodeCli.Resolve(null, [Npm("npm")], windows: false);

        Assert.Equal("claude", cli.FileName);
        Assert.Empty(cli.LeadingArguments);
    }

    [Fact]
    public void A_setting_wins_over_the_path()
    {
        var cli = ClaudeCodeCli.Resolve("/opt/claude/bin/claude", [Npm("npm")], windows: true);

        Assert.Equal("/opt/claude/bin/claude", cli.FileName);
        Assert.Empty(cli.LeadingArguments);
    }

    public void Dispose() => _root.Dispose();

    // A global npm folder as npm lays it out: the shim, and the package next to it.
    private string Npm(string name)
    {
        var folder = Folder(name);
        Touch(Path.Combine(folder, "claude.cmd"));
        Touch(CliJs(folder));
        return folder;
    }

    private static string CliJs(string npmFolder) =>
        Path.Combine(npmFolder, "node_modules", "@anthropic-ai", "claude-code", "cli.js");

    private string Folder(string name)
    {
        var folder = Path.Combine(_root.Path, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void Touch(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, []);
    }
}
