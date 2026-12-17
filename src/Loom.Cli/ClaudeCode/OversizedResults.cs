using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Loom.Cli.ClaudeCode;

/// <summary>
/// Tool results too large for the stream: Claude Code saves them under
/// <c>&lt;projects&gt;/&lt;encoded work folder&gt;/&lt;session&gt;/tool-results/</c> and the stream carries the path. loom reads such
/// a file only when it lies in the project folder of one of its own calls (the runner's work folder,
/// <c>loom-cli-&lt;32 hex&gt;</c>, as Claude Code encodes it), and deletes that folder in the same read. Leftovers of a call
/// that died are swept once, at the first call. Shared by every connector loom reads through Claude Code: the Microsoft 365 reads and the Fireflies transcripts.
/// </summary>
/// <param name="projectsFolder">Claude Code's projects folder.</param>
public sealed partial class OversizedResults(string projectsFolder)
{
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectsFolder));
    private bool _swept;

    // Windows compares paths ignoring case; Linux does not.
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Deletes the project folders loom's calls left behind, the first time it is asked.</summary>
    public void SweepOnce()
    {
        if (_swept)
        {
            return;
        }

        _swept = true;
        if (!Directory.Exists(_root))
        {
            return;
        }

        foreach (var folder in Directory.EnumerateDirectories(_root).Where(f => CliWorkFolder.IsClaudeCodeProjectOfOne(Path.GetFileName(f))))
        {
            DeleteQuietly(folder);
        }
    }

    /// <summary>
    /// <paramref name="parse"/> over the texts from a run that made one tool call, each text that only points to a saved file replaced by
    /// what the file holds. The files are deleted, with their call's project folder, whatever the parse found. A file outside
    /// loom's own call folders is neither read nor deleted, and the result is not understood: <paramref name="notRead"/>
    /// with the reason.
    /// </summary>
    public T Read<T>(IReadOnlyList<string> texts, Func<IReadOnlyList<string>, T> parse, Func<string, T> notRead) =>
        ReadBatch([texts], results => parse(results[0]), notRead);

    /// <summary>
    /// Reads each result from one call before cleaning up its files.
    /// A missing file or one outside loom's call folders fails the read, as in <see cref="Read{T}"/>.
    /// </summary>
    public T ReadBatch<T>(
        IReadOnlyList<IReadOnlyList<string>> results,
        Func<IReadOnlyList<IReadOnlyList<string>>, T> parse,
        Func<string, T> notRead)
    {
        var read = new List<IReadOnlyList<string>>();
        var folders = new List<string>();
        try
        {
            foreach (var result in results)
            {
                var texts = new List<string>();
                foreach (var text in result)
                {
                    if (SavedTo().Match(text) is not { Success: true } saved)
                    {
                        texts.Add(text);
                        continue;
                    }

                    var path = saved.Groups["path"].Value.Trim();
                    if (CallFolderOf(path) is not { } folder)
                    {
                        return notRead("a tool result was saved outside loom's own call folder; it was not read");
                    }

                    folders.Add(folder);
                    if (!File.Exists(path))
                    {
                        return notRead("a tool result saved to a file was gone before loom read it");
                    }

                    texts.AddRange(Texts(File.ReadAllText(path, Encoding.UTF8)));
                }

                read.Add(texts);
            }

            return parse(read);
        }
        finally
        {
            foreach (var folder in folders.Distinct(StringComparer.Ordinal))
            {
                DeleteQuietly(folder);
            }
        }
    }

    // The project folder of loom's call that holds the file, when the file is in its tool-results folder; null otherwise.
    private string? CallFolderOf(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, PathComparison))
        {
            return null;
        }

        var segments = full[(_root.Length + 1)..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Length >= 3 && CliWorkFolder.IsClaudeCodeProjectOfOne(segments[0]) && string.Equals(segments[^2], "tool-results", PathComparison)
            ? Path.Combine(_root, segments[0])
            : null;
    }

    // A saved MCP result may hold the content blocks themselves; their texts are the result's.
    private static IEnumerable<string> Texts(string saved)
    {
        try
        {
            using var document = JsonDocument.Parse(saved);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0
                && root.EnumerateArray().All(b => b.ValueKind == JsonValueKind.Object && b.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String && type.GetString() == "text" && b.TryGetProperty("text", out _)))
            {
                return [.. root.EnumerateArray().Select(b => b.GetProperty("text").GetString() ?? "")];
            }
        }
        catch (JsonException)
        {
            // Not JSON: the parse says so.
        }

        return [saved];
    }

    private static void DeleteQuietly(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (IOException)
        {
            // Held open for a moment; the sweep at the next start removes it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // Claude Code names the file in one of two texts: "Full output saved to: <path>" inside <persisted-output>, for a result
    // too large for the stream, and "Output has been saved to <path>.", for one over the tool token limit,
    // whose full stop is not the path's. The first path named is the file's.
    [GeneratedRegex(@"(?:Full output saved to:|Output has been saved to)[ \t]*(?<path>[^\r\n]+?)\.?[ \t]*(?:\r?\n|$)")]
    private static partial Regex SavedTo();
}
