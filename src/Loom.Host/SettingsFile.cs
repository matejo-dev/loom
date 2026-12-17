using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Loom.Host;

/// <summary>
/// The user's <c>loom.json</c> as the daemon writes it: read as JSON, changed key by key,
/// written atomically (a temporary file in the same folder, then a replace that keeps the previous file as
/// <c>loom.json.bak</c>). Every key it does not change stays, in its order, with its name as written (configuration keys
/// ignore case). What System.Text.Json cannot keep is lost on the first write: comments and the original spacing; the
/// file is written indented by two spaces, with the line ending it had. While loom's store is the source of the settings
/// the file is their copy; on the fallback it is their source.
/// </summary>
internal sealed class SettingsFile(LoomPaths paths)
{
    private static readonly JsonNodeOptions IgnoringCase = new() { PropertyNameCaseInsensitive = true };

    // As the configuration's JSON reader takes the file.
    private static readonly JsonDocumentOptions AsConfiguration = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public string FilePath => paths.UserSettingsFile;

    public string BackupPath => paths.UserSettingsFile + ".bak";

    /// <summary>The file as a JSON object, an empty one when there is no file; and its text, null when there is none.</summary>
    /// <exception cref="SettingsFileException">The file cannot be read, or is not a JSON object.</exception>
    public (JsonObject Json, string? Text) Read()
    {
        string text;
        try
        {
            if (!File.Exists(FilePath))
            {
                return (new JsonObject(IgnoringCase), null);
            }

            text = File.ReadAllText(FilePath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SettingsFileException($"loom.json cannot be read ({ex.Message}); nothing was written.", ex);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return (new JsonObject(IgnoringCase), text);
        }

        try
        {
            return JsonNode.Parse(text, IgnoringCase, AsConfiguration) is JsonObject json
                ? (json, text)
                : throw new SettingsFileException("loom.json is not a JSON object; fix it by hand. Nothing was written.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new SettingsFileException($"loom.json is not valid JSON ({ex.Message}); fix it by hand. Nothing was written.", ex);
        }
    }

    /// <summary>A JSON object whose keys are found ignoring case, as <see cref="Read"/> gives the file.</summary>
    /// <exception cref="JsonException"><paramref name="text"/> is not a JSON object.</exception>
    public static JsonObject Parse(string text) =>
        JsonNode.Parse(text, IgnoringCase, AsConfiguration) as JsonObject ?? throw new JsonException("Not a JSON object.");

    /// <summary>The value of the configuration key <paramref name="key"/> in <paramref name="root"/>, or null when it holds none.</summary>
    public static JsonNode? Get(JsonObject root, string key)
    {
        ArgumentNullException.ThrowIfNull(root);
        JsonNode? node = root;
        foreach (var part in key.Split(ConfigurationPath.KeyDelimiter))
        {
            node = node is JsonObject parent ? parent[part] : null;
        }

        return node;
    }

    /// <summary>
    /// Sets the configuration key <paramref name="key"/> (<c>Sources:Ado:Organization</c> is <c>Sources</c> → <c>Ado</c> →
    /// <c>Organization</c>) to <paramref name="value"/>, in place when the key is there, else at the end of its object;
    /// null removes it, and the objects it leaves empty.
    /// </summary>
    public static void Set(JsonObject root, string key, JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(root);
        Set(root, key.Split(ConfigurationPath.KeyDelimiter), value);
    }

    /// <summary>
    /// Writes <paramref name="json"/> as <c>loom.json</c>, atomically, the previous file kept as <c>loom.json.bak</c>; or
    /// nothing, keeping the <c>.bak</c> there is, when the file would not change. True when it wrote.
    /// </summary>
    /// <param name="previousText">The file's text as read, for its line ending; null when there was no file.</param>
    public bool Write(JsonObject json, string? previousText)
    {
        ArgumentNullException.ThrowIfNull(json);
        var newLine = previousText?.Contains("\r\n", StringComparison.Ordinal) == true ? "\r\n" : "\n";
        var text = json.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            NewLine = newLine,
            // A local file the user reads: "Città" and "Ctrl+Alt+L" as written, not escaped.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + newLine;
        if (string.Equals(text, previousText, StringComparison.Ordinal))
        {
            return false;
        }

        var folder = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $"loom.json.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows() && File.Exists(FilePath))
            {
                // Never readable by more than the file it replaces: an owner-only loom.json stays owner-only.
                options.UnixCreateMode = File.GetUnixFileMode(FilePath);
            }

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(FilePath))
            {
                File.Replace(temporary, FilePath, BackupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporary, FilePath);
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        return true;
    }

    private static void Set(JsonObject node, ReadOnlySpan<string> path, JsonNode? value)
    {
        if (path.Length == 1)
        {
            if (value is null)
            {
                node.Remove(path[0]);
            }
            else
            {
                node[path[0]] = value;
            }

            return;
        }

        if (node[path[0]] is not JsonObject child)
        {
            if (value is null)
            {
                return;
            }

            child = new JsonObject(IgnoringCase);
            node[path[0]] = child;
        }

        Set(child, path[1..], value);
        if (value is null && child.Count == 0)
        {
            node.Remove(path[0]);
        }
    }
}

/// <summary><c>loom.json</c> cannot be read as the settings file; the message says what to do, and that nothing was written.</summary>
public sealed class SettingsFileException : Exception
{
    public SettingsFileException()
    {
    }

    public SettingsFileException(string message)
        : base(message)
    {
    }

    public SettingsFileException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
