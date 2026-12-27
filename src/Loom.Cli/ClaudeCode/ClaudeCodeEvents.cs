using System.Collections.ObjectModel;
using System.Text.Json;

namespace Loom.Cli.ClaudeCode;

/// <summary>
/// The outcome of one call in stream mode: the events Claude Code printed, or why there are none.
/// </summary>
/// <param name="Events">The events read; null when the call failed before printing any, or was stopped at its init event.</param>
/// <param name="Failure">Why there is no stream (not started, timeout, no event); null when there is one.</param>
/// <param name="RefusedInit">
/// The init event the caller refused: the call was stopped there, before the model's first turn. Null when the
/// caller accepted it or the call printed none.
/// </param>
public sealed record ClaudeCodeStreamCall(ClaudeCodeEvents? Events, string? Failure, ClaudeCodeInit? RefusedInit = null);

/// <summary>
/// What loom reads of an <c>--output-format stream-json</c> output (CLI 2.1.96): the init event, every
/// tool call with its raw result, and the final result event, whose fields are the envelope's.
/// </summary>
/// <param name="Init">The <c>system</c> event of subtype <c>init</c>; null when the output holds none.</param>
/// <param name="ToolCalls">The <c>tool_use</c> blocks of the assistant's messages, in order, each with its result if one came.</param>
/// <param name="Result">The final <c>result</c> event; null when the output ends before it (the call was stopped, or died).</param>
public sealed record ClaudeCodeEvents(ClaudeCodeInit? Init, IReadOnlyList<ClaudeCodeToolCall> ToolCalls, ClaudeCodeEnvelope? Result)
{
    /// <summary>
    /// The events of <paramref name="standardOutput"/>, one JSON object per line. A line that is not JSON, or an event of a
    /// type loom does not read, is skipped: the stream carries more bookkeeping than loom needs.
    /// </summary>
    public static ClaudeCodeEvents Parse(string standardOutput)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        ClaudeCodeInit? init = null;
        ClaudeCodeEnvelope? result = null;
        var calls = new List<ClaudeCodeToolCall>();
        foreach (var line in standardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var document = TryParse(line);
            if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var root = document.RootElement;
            switch (String(root, "type"))
            {
                case "system" when init is null && String(root, "subtype") == "init":
                    init = ReadInit(root);
                    break;
                case "assistant":
                    calls.AddRange(Blocks(root, "tool_use").Select(b => new ClaudeCodeToolCall(
                        String(b, "id") ?? "", String(b, "name") ?? "", b.TryGetProperty("input", out var input) ? input.GetRawText() : "{}", null)));
                    break;
                case "user":
                    foreach (var block in Blocks(root, "tool_result"))
                    {
                        var at = calls.FindIndex(c => c.Id == String(block, "tool_use_id") && c.Result is null);
                        if (at >= 0)
                        {
                            calls[at] = calls[at] with { Result = ToolResult(block) };
                        }
                    }

                    break;
                case "result":
                    result = ClaudeCodeEnvelope.From(root);
                    break;
                default:
                    break;
            }
        }

        return new ClaudeCodeEvents(init, calls, result);
    }

    /// <summary>The init event if <paramref name="line"/> is one, else null.</summary>
    public static ClaudeCodeInit? InitOf(string line)
    {
        using var document = TryParse(line);
        return document?.RootElement is { ValueKind: JsonValueKind.Object } root && String(root, "type") == "system" && String(root, "subtype") == "init"
            ? ReadInit(root)
            : null;
    }

    /// <summary>The tool results <paramref name="line"/> carries, each by the id of the call it answers; none when it is another event.</summary>
    public static IReadOnlyList<(string ToolUseId, ClaudeCodeToolResult Result)> ToolResultsOf(string line)
    {
        using var document = TryParse(line);
        return document?.RootElement is { ValueKind: JsonValueKind.Object } root && String(root, "type") == "user"
            ? [.. Blocks(root, "tool_result").Select(b => (String(b, "tool_use_id") ?? "", ToolResult(b)))]
            : [];
    }

    private static JsonDocument? TryParse(string line)
    {
        if (!line.StartsWith('{'))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ClaudeCodeInit ReadInit(JsonElement root) => new(
        String(root, "model"),
        root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
            ? [.. tools.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!)]
            : [],
        root.TryGetProperty("mcp_servers", out var servers) && servers.ValueKind == JsonValueKind.Array
            ? [.. servers.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object).Select(s => new ClaudeCodeMcpServer(String(s, "name") ?? "", String(s, "status") ?? ""))]
            : []);

    // The content blocks of one kind in a message event's message.
    private static List<JsonElement> Blocks(JsonElement root, string type) =>
        root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object && String(b, "type") == type).ToList()
            : [];

    private static ClaudeCodeToolResult ToolResult(JsonElement block)
    {
        var isError = block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
        if (!block.TryGetProperty("content", out var content))
        {
            return new ClaudeCodeToolResult(isError, []);
        }

        return content.ValueKind switch
        {
            JsonValueKind.String => new ClaudeCodeToolResult(isError, [content.GetString()!]),
            JsonValueKind.Array => new ClaudeCodeToolResult(
                isError,
                [.. content.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object && String(b, "type") == "text").Select(b => String(b, "text") ?? "")]),
            _ => new ClaudeCodeToolResult(isError, []),
        };
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>The init event: the session's model, the tools it may call and the MCP servers with their status.</summary>
/// <param name="Model">The <c>model</c> field.</param>
/// <param name="Tools">The <c>tools</c> array: every tool the model can see.</param>
/// <param name="McpServers">The <c>mcp_servers</c> array.</param>
public sealed record ClaudeCodeInit(string? Model, IReadOnlyList<string> Tools, IReadOnlyList<ClaudeCodeMcpServer> McpServers);

/// <summary>One MCP server of the init event.</summary>
/// <param name="Name">Its name, e.g. <c>claude.ai Microsoft 365</c>.</param>
/// <param name="Status">Its status, e.g. <c>connected</c>.</param>
public sealed record ClaudeCodeMcpServer(string Name, string Status)
{
    /// <summary>
    /// The rule that names the whole server in a tool list, and the start of each of its tools' names before <c>__</c>:
    /// <c>mcp__</c> and the name with every character outside <c>[A-Za-z0-9_-]</c> replaced by <c>_</c>.
    /// </summary>
    public string ToolPrefix => "mcp__" + string.Concat(Name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
}

/// <summary>One <c>tool_use</c> block and the <c>tool_result</c> that answered it.</summary>
/// <param name="Id">The block's <c>id</c>, which the result names as <c>tool_use_id</c>.</param>
/// <param name="Name">The tool's name.</param>
/// <param name="Input">The <c>input</c> object, as raw JSON.</param>
/// <param name="Result">The result; null when none came.</param>
public sealed record ClaudeCodeToolCall(string Id, string Name, string Input, ClaudeCodeToolResult? Result)
{
    /// <summary>A number field of <see cref="Input"/>, or null when it is missing or not a number.</summary>
    public int? InputNumber(string field)
    {
        using var input = JsonDocument.Parse(Input);
        return input.RootElement.ValueKind == JsonValueKind.Object
            && input.RootElement.TryGetProperty(field, out var value)
            && value.TryGetInt32(out var number)
                ? number
                : null;
    }
}

/// <summary>One <c>tool_result</c> block, verbatim: what the tool returned never passes through the model's answer.</summary>
/// <param name="IsError">The block's <c>is_error</c>.</param>
/// <param name="Texts">
/// Its content: the string when the content is one, otherwise the <c>text</c> of each text block, in order.
/// </param>
public sealed record ClaudeCodeToolResult(bool IsError, IReadOnlyList<string> Texts)
{
    /// <summary>
    /// What the files its texts name held while the call ran, by path (<see cref="OversizedResults"/>); empty when they name none.
    /// </summary>
    public IReadOnlyDictionary<string, string> Saved { get; init; } = ReadOnlyDictionary<string, string>.Empty;
}
