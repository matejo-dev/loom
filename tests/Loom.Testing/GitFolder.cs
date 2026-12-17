using System.Text;

namespace Loom.Testing;

/// <summary>
/// A git repository on disk as the session feed reads it: only the files that say where the
/// <c>origin</c> remote is, written by hand, so that no test needs git installed. Either a plain repository, whose
/// <c>.git</c> folder holds the <c>config</c>, or a worktree of one, whose <c>.git</c> file points to the main
/// repository's <c>worktrees/&lt;name&gt;</c> folder, which names the common folder in <c>commondir</c>.
/// </summary>
public static class GitFolder
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Makes <paramref name="folder"/> a repository whose <c>origin</c> is <paramref name="originUrl"/>, or with no remote
    /// when it is null. Other remotes are written before it, so that the feed must pick <c>origin</c> by name.
    /// </summary>
    public static string Repository(string folder, string? originUrl, string? otherRemoteUrl = "https://github.com/example/fork.git")
    {
        var git = Path.Combine(folder, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n", Utf8);
        File.WriteAllText(Path.Combine(git, "config"), Config(originUrl, otherRemoteUrl), Utf8);
        return folder;
    }

    /// <summary>
    /// Makes <paramref name="worktree"/> a worktree of the repository at <paramref name="main"/>, laid out as
    /// <c>git worktree add</c> lays it out: a <c>.git</c> file with an absolute <c>gitdir</c>, and a relative
    /// <c>commondir</c> in the worktree's folder under the main repository.
    /// </summary>
    public static string Worktree(string main, string worktree, string name)
    {
        var admin = Path.Combine(main, ".git", "worktrees", name);
        Directory.CreateDirectory(admin);
        File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n", Utf8);
        File.WriteAllText(Path.Combine(admin, "HEAD"), "ref: refs/heads/" + name + "\n", Utf8);
        File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(worktree, ".git") + "\n", Utf8);
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: " + admin.Replace('\\', '/') + "\n", Utf8);
        return worktree;
    }

    private static string Config(string? originUrl, string? otherRemoteUrl)
    {
        var config = new StringBuilder()
            .Append("[core]\n\trepositoryformatversion = 0\n\tfilemode = false\n\tbare = false\n");
        if (otherRemoteUrl is not null)
        {
            config.Append("[remote \"upstream\"]\n\turl = ").Append(otherRemoteUrl).Append("\n\tfetch = +refs/heads/*:refs/remotes/upstream/*\n");
        }

        if (originUrl is not null)
        {
            config.Append("[remote \"origin\"]\n\turl = ").Append(originUrl).Append("\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n");
        }

        return config.Append("[branch \"main\"]\n\tremote = origin\n\tmerge = refs/heads/main\n").ToString();
    }
}
