using Loom.Llm.Cursor;
using Loom.Testing;

namespace Loom.Contracts.Tests.Cursor;

/// <summary>
/// Where the pinned Cursor CLI version is found. Real folders, the operating system as a parameter, so the
/// same tests run on Linux.
/// </summary>
public sealed class CursorInstallTests : IDisposable
{
    private const string Version = "2026.11.05-86047df";
    private readonly TempFolder _root = new();

    [Fact]
    public void On_windows_the_pinned_version_is_its_node_with_its_index_js()
    {
        var install = new CursorInstall(_root.Path, Version, Windows: true);
        Touch(install.VersionFolder, "node.exe");
        Touch(install.VersionFolder, "index.js");

        var cli = install.Find();

        Assert.NotNull(cli);
        Assert.Equal(Path.Combine(install.VersionFolder, "node.exe"), cli.FileName);
        Assert.Equal([Path.Combine(install.VersionFolder, "index.js")], cli.LeadingArguments);
    }

    [Fact]
    public void Elsewhere_the_pinned_version_is_its_cursor_agent_program()
    {
        var install = new CursorInstall(_root.Path, Version, Windows: false);
        Touch(install.VersionFolder, "cursor-agent");

        var cli = install.Find();

        Assert.NotNull(cli);
        Assert.Equal(Path.Combine(install.VersionFolder, "cursor-agent"), cli.FileName);
        Assert.Empty(cli.LeadingArguments);
    }

    [Fact]
    public void A_newer_version_installed_beside_it_is_not_used()
    {
        var pinned = new CursorInstall(_root.Path, Version, Windows: false);
        Touch(pinned.VersionFolder, "cursor-agent");
        Touch((pinned with { Version = "2026.12.01-1111111" }).VersionFolder, "cursor-agent");

        Assert.Equal(Path.Combine(pinned.VersionFolder, "cursor-agent"), pinned.Find()!.FileName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pinned_version_that_is_not_installed_is_not_found(bool windows)
    {
        Assert.Null(new CursorInstall(_root.Path, Version, windows).Find());
    }

    [Fact]
    public void The_installers_folder_is_under_local_application_data_on_windows_and_under_the_home_elsewhere()
    {
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cursor-agent"),
            CursorInstall.DefaultFolder(windows: true));
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "cursor-agent"),
            CursorInstall.DefaultFolder(windows: false));
    }

    public void Dispose() => _root.Dispose();

    private static void Touch(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, name), []);
    }
}
