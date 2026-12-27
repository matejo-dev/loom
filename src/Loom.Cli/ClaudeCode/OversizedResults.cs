using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Loom.Cli.ClaudeCode;

/// <summary>
/// Tool results too large for the stream: Claude Code saves them under
/// <c>&lt;projects&gt;/&lt;encoded work folder&gt;/&lt;session&gt;/tool-results/</c> and the stream carries the path. loom reads such
/// a file only when it lies in the project folder of one of its own calls (the runner's work folder,
/// <c>loom-cli-&lt;32 hex&gt;</c>, as Claude Code encodes it), and deletes that folder once the result is parsed. Leftovers of a call
/// that died are swept once, at the first call. Shared by every connector loom reads through Claude Code.
///
/// The file is read while the call still runs (<see cref="ReadSaved"/>): with <c>--no-session-persistence</c>, which loom's
/// calls pass, Claude Code deletes it when it exits (seen on 2.1.347).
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
    /// The result with what the files it names hold, read now: the runner hands each result over as it is printed. A file
    /// outside loom's own call folders is not read; one that cannot be read is left to <see cref="ReadBatch"/>, which says so.
    /// </summary>
    public ClaudeCodeToolResult ReadSaved(ClaudeCodeToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsError)
        {
            return result;
        }

        var saved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var text in result.Texts)
        {
            if (SavedPathOf(text) is { } path && CallFolderOf(path) is not null && ReadQuietly(path) is { } content)
            {
                saved[path] = content;
            }
        }

        return saved.Count == 0 ? result : result with { Saved = saved };
    }

    /// <summary>
    /// <paramref name="parse"/> over the texts from a run that made one tool call, each text that only points to a saved file replaced by
    /// what the file holds. The files are deleted, with their call's project folder, whatever the parse found. A file outside
    /// loom's own call folders is neither read nor deleted, and the result is not understood: <paramref name="notRead"/>
    /// with the reason.
    /// </summary>
    public T Read<T>(ClaudeCodeToolResult result, Func<IReadOnlyList<string>, T> parse, Func<string, T> notRead) =>
        ReadBatch([result], results => parse(results[0]), notRead);

    /// <summary>
    /// Reads each result from one call before cleaning up its files; a result that is an error is read as no text.
    /// A missing file or one outside loom's call folders fails the read, as in <see cref="Read{T}"/>.
    /// </summary>
    public T ReadBatch<T>(
        IReadOnlyList<ClaudeCodeToolResult> results,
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
                foreach (var text in result.IsError ? [] : result.Texts)
                {
                    if (SavedPathOf(text) is not { } path)
                    {
                        texts.Add(text);
                        continue;
                    }

                    if (CallFolderOf(path) is not { } folder)
                    {
                        return notRead("a tool result was saved outside loom's own call folder; it was not read");
                    }

                    folders.Add(folder);
                    if (!result.Saved.TryGetValue(path, out var content))
                    {
                        if (!File.Exists(path))
                        {
                            return notRead("a tool result saved to a file was gone before loom read it");
                        }

                        content = File.ReadAllText(path, Encoding.UTF8);
                    }

                    texts.AddRange(Texts(content));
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

    // The file a text points to, null when the text is the result itself.
    private static string? SavedPathOf(string text) =>
        SavedTo().Match(text) is { Success: true } saved ? saved.Groups["path"].Value.Trim() : null;

    // Claude Code can delete the file while it is open here.
    private static string? ReadQuietly(string path)
    {
        try
        {
            using var file = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);
            return file.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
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
