namespace Loom.Llm.Cursor;

/// <summary>How to start one pinned version of the Cursor CLI: the program and the arguments before loom's own.</summary>
public sealed record CursorCli(string FileName, IReadOnlyList<string> LeadingArguments);

/// <summary>
/// Where the Cursor CLI keeps a version: the installer puts each version in its own folder under
/// <c>versions</c> and its launchers start the newest, so loom starts the pinned folder directly. On Windows that is
/// <c>node.exe</c> with <c>index.js</c>; elsewhere the <c>cursor-agent</c> program.
/// </summary>
/// <param name="Folder">The install folder: <c>%LOCALAPPDATA%\cursor-agent</c> on Windows, <c>~/.local/share/cursor-agent</c> elsewhere.</param>
/// <param name="Version">The pinned version, e.g. <c>2026.11.05-86047df</c>.</param>
/// <param name="Windows">Whether the Windows layout applies.</param>
public sealed record CursorInstall(string Folder, string Version, bool Windows)
{
    /// <summary>The installer's folder on this machine.</summary>
    public static string DefaultFolder(bool windows) => windows
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cursor-agent")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "cursor-agent");

    /// <summary>The pinned version in the installer's folder on this machine.</summary>
    public static CursorInstall OnThisMachine(string version) =>
        new(DefaultFolder(OperatingSystem.IsWindows()), version, OperatingSystem.IsWindows());

    /// <summary>The folder of the pinned version.</summary>
    public string VersionFolder => Path.Combine(Folder, "versions", Version);

    /// <summary>How to start the pinned version; null when it is not installed.</summary>
    public CursorCli? Find()
    {
        if (Windows)
        {
            var node = Path.Combine(VersionFolder, "node.exe");
            var index = Path.Combine(VersionFolder, "index.js");
            return File.Exists(node) && File.Exists(index) ? new CursorCli(node, [index]) : null;
        }

        var program = Path.Combine(VersionFolder, "cursor-agent");
        return File.Exists(program) ? new CursorCli(program, []) : null;
    }
}
