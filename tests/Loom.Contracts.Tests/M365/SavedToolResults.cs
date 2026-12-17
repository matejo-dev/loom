using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Loom.Contracts.Tests.M365;

/// <summary>
/// A recorded stream whose tool results Claude Code saved to files, made from a stream that carries them inline: each
/// result's content blocks are written to <c>&lt;projects&gt;/&lt;call folder&gt;/&lt;session&gt;/tool-results/&lt;tool use id&gt;.txt</c>,
/// as Claude Code saves an MCP result, and the stream carries the <c>persisted-output</c> text naming the file instead (every
/// result of one run saved, so that reading one must not delete the others).
/// </summary>
internal static class SavedToolResults
{
    /// <summary>
    /// The stream with every tool result saved to a file, and the files to write: written by <see cref="Saved.Write"/>, after
    /// the probe, whose sweep removes the folders of loom's earlier calls.
    /// </summary>
    /// <param name="stream">The stream, one JSON event per line, its results inline.</param>
    /// <param name="projects">Claude Code's projects folder.</param>
    /// <param name="callFolder">The project folder of loom's call, as Claude Code encodes it.</param>
    /// <param name="session">The session's id.</param>
    /// <param name="folderOf">The project folder of one result, by its tool use id, when it is not <paramref name="callFolder"/>.</param>
    public static Saved SaveAll(string stream, string projects, string callFolder, string session, Func<string, string?>? folderOf = null)
    {
        var files = new List<(string Path, string Content)>();
        var lines = new List<string>();
        foreach (var line in stream.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length == 0)
            {
                lines.Add(line);
                continue;
            }

            var node = JsonNode.Parse(line)!.AsObject();
            if (node["type"]?.GetValue<string>() == "user" && node["message"]?["content"] is JsonArray blocks)
            {
                foreach (var block in blocks.OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "tool_result"))
                {
                    var id = block["tool_use_id"]!.GetValue<string>();
                    var path = Path.Combine(projects, folderOf?.Invoke(id) ?? callFolder, session, "tool-results", id + ".txt");
                    files.Add((path, block["content"]!.ToJsonString()));
                    block["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = $"<persisted-output>\nOutput too large (41.2KB). Full output saved to: {path}\n\nPreview (first 2KB):\n...\n</persisted-output>",
                    });
                }

                lines.Add(node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                continue;
            }

            lines.Add(line);
        }

        return new Saved(string.Join('\n', lines), files);
    }

    /// <summary>A stream whose results are saved to files, and those files.</summary>
    internal sealed class Saved(string stream, IReadOnlyList<(string Path, string Content)> files)
    {
        public string Stream { get; } = stream;

        public IReadOnlyList<string> Files { get; } = [.. files.Select(f => f.Path)];

        /// <summary>Writes the files, as Claude Code does during the run.</summary>
        public void Write()
        {
            foreach (var (path, content) in files)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content, new UTF8Encoding(false));
            }
        }
    }
}
