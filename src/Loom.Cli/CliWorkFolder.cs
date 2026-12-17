using System.Text.RegularExpressions;

namespace Loom.Cli;

/// <summary>
/// The work folder <see cref="CliProcess"/> makes for every run, <c>loom-cli-&lt;32 hex&gt;</c> in the temporary folder, and
/// the project folder Claude Code names after it: its path with every character outside letters and digits written
/// <c>-</c>, so the name ends with the work folder's own on Windows and on Linux alike. A transcript or a calendar page
/// saved there is read and deleted by the call's own adapter, and the Claude Code sessions
/// feed never reads that folder.
/// </summary>
public static partial class CliWorkFolder
{
    /// <summary>A new work folder's name.</summary>
    public static string NewName() => "loom-cli-" + Guid.NewGuid().ToString("N");

    /// <summary>True when a project folder of Claude Code's is the one of a loom call, by its name alone.</summary>
    public static bool IsClaudeCodeProjectOfOne(string projectFolderName) => ProjectOfOne().IsMatch(projectFolderName);

    [GeneratedRegex("loom-cli-[0-9a-f]{32}$")]
    private static partial Regex ProjectOfOne();
}
