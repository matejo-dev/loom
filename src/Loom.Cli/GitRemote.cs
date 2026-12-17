namespace Loom.Cli;

/// <summary>
/// The URL of the <c>origin</c> remote of the repository a folder lies in, read from the files on disk as git lays them
/// out: the nearest <c>.git</c> above the folder is either the repository's folder, or a file
/// naming a worktree's folder whose <c>commondir</c> leads to the folder that holds the <c>config</c>. No git process,
/// no network call; the URL is reported as the configuration writes it.
/// </summary>
public static class GitRemote
{
    /// <summary>
    /// The <c>origin</c> URL of the repository <paramref name="folder"/> lies in; null when the folder no longer exists,
    /// lies in no repository, or its repository has no <c>origin</c>, or when the files cannot be read.
    /// </summary>
    public static string? OriginOf(string folder)
    {
        try
        {
            var directory = new DirectoryInfo(folder);
            if (!directory.Exists)
            {
                return null;
            }

            for (var current = directory; current is not null; current = current.Parent)
            {
                var dotGit = Path.Combine(current.FullName, ".git");
                if (Directory.Exists(dotGit))
                {
                    return OriginIn(CommonFolder(dotGit));
                }

                if (File.Exists(dotGit))
                {
                    return GitDirOf(dotGit, current.FullName) is { } gitDir ? OriginIn(CommonFolder(gitDir)) : null;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    // A .git file holds "gitdir: <path>", absolute or relative to the folder the file is in.
    private static string? GitDirOf(string dotGitFile, string worktree)
    {
        foreach (var line in File.ReadLines(dotGitFile, System.Text.Encoding.UTF8))
        {
            const string Prefix = "gitdir:";
            if (line.StartsWith(Prefix, StringComparison.Ordinal))
            {
                var path = line[Prefix.Length..].Trim();
                return path.Length == 0 ? null : Path.GetFullPath(path, worktree);
            }
        }

        return null;
    }

    // A worktree's folder names the repository's common folder in commondir, relative to itself; a plain repository's
    // folder is its own common folder.
    private static string CommonFolder(string gitDir)
    {
        var commondir = Path.Combine(gitDir, "commondir");
        if (!File.Exists(commondir))
        {
            return gitDir;
        }

        var path = File.ReadAllText(commondir, System.Text.Encoding.UTF8).Trim();
        return path.Length == 0 ? gitDir : Path.GetFullPath(path, gitDir);
    }

    // The url of [remote "origin"] in the config: section names ignore case, the subsection "origin" does not, keys
    // ignore case. Includes and url rewrites (insteadOf) are not followed: the URL is reported as written.
    private static string? OriginIn(string commonFolder)
    {
        var config = Path.Combine(commonFolder, "config");
        if (!File.Exists(config))
        {
            return null;
        }

        var inOrigin = false;
        foreach (var raw in File.ReadLines(config, System.Text.Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inOrigin = IsOriginSection(line);
                continue;
            }

            if (!inOrigin)
            {
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0 && string.Equals(line[..equals].Trim(), "url", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(equals + 1)..].Trim();
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                {
                    value = value[1..^1];
                }

                return value.Length == 0 ? null : value;
            }
        }

        return null;
    }

    private static bool IsOriginSection(string header)
    {
        var close = header.IndexOf(']', StringComparison.Ordinal);
        if (close < 0)
        {
            return false;
        }

        var inside = header[1..close].Trim();
        var space = inside.IndexOf(' ', StringComparison.Ordinal);
        return space > 0
            && string.Equals(inside[..space], "remote", StringComparison.OrdinalIgnoreCase)
            && string.Equals(inside[(space + 1)..].Trim(), "\"origin\"", StringComparison.Ordinal);
    }
}
