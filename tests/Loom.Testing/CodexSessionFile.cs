using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Loom.Testing;

/// <summary>
/// Writes a Codex session file the way Codex lays it out:
/// <c>&lt;sessions folder&gt;/YYYY/MM/DD/rollout-&lt;start time&gt;-&lt;session id&gt;.jsonl</c>, one JSON record per line, each
/// <c>{timestamp, ordinal, type, payload}</c>, in the record shapes of the synthetic fixtures under
/// <c>Loom.Contracts.Tests/Codex/Fixtures/sessions</c>. The first record, <c>session_meta</c>, is queued when the file is made,
/// unless asked not to. Records are queued and written by <see cref="Write()"/>, which sets the file's last write time to the
/// session's start, as Codex keeps it whatever it appends: the feed must tell a quiet session by its last record.
/// </summary>
public sealed class CodexSessionFile
{
    /// <summary>The version of the VS Code extension's sessions the fixtures follow.</summary>
    public const string VsCodeVersion = "0.171.0-alpha.13.2";

    /// <summary>The version of the <c>codex exec</c> sessions the fixtures follow.</summary>
    public const string ExecVersion = "0.177.0-alpha.2.1";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly StringBuilder _queued = new();
    private readonly List<string> _written = [];
    private int _ordinal;
    private string _partial = "";

    /// <param name="sessionsFolder">The folder Codex keeps its sessions in, whose date folders the file goes under.</param>
    /// <param name="sessionId">The session's id, a UUID, as the file name ends with it.</param>
    /// <param name="started">When the session started: the file's date folder, its name and its write time.</param>
    /// <param name="cwd">The folder the session ran in, as <c>session_meta</c> records it.</param>
    /// <param name="branch">The branch <c>session_meta</c> records; null for none.</param>
    /// <param name="source">The session's source as <c>session_meta</c> records it: a string or an object; <c>vscode</c> when null.</param>
    /// <param name="originator">The program that wrote the session.</param>
    /// <param name="version">The Codex version, <c>cli_version</c>.</param>
    /// <param name="repositoryUrl">The repository's URL <c>session_meta</c> records; null for none.</param>
    /// <param name="historyMode">The <c>history_mode</c>; null leaves it out.</param>
    /// <param name="meta">False queues no <c>session_meta</c>: the first line is then whatever the test queues.</param>
    public CodexSessionFile(
        string sessionsFolder,
        string sessionId,
        DateTimeOffset started,
        string cwd = "/work/billing-service",
        string? branch = "feature/migrate-ledger",
        JsonNode? source = null,
        string originator = "codex_vscode",
        string version = VsCodeVersion,
        string? repositoryUrl = "https://git.example.com/example/billing-service.git",
        string? historyMode = "paginated",
        bool meta = true)
    {
        SessionId = sessionId;
        Started = started;
        Cwd = cwd;
        var utc = started.UtcDateTime;
        DateFolder = Path.Combine(
            sessionsFolder,
            utc.ToString("yyyy", CultureInfo.InvariantCulture),
            utc.ToString("MM", CultureInfo.InvariantCulture),
            utc.ToString("dd", CultureInfo.InvariantCulture));
        FilePath = Path.Combine(DateFolder, $"rollout-{utc.ToString("yyyy-MM-dd'T'HH-mm-ss", CultureInfo.InvariantCulture)}-{sessionId}.jsonl");
        if (meta)
        {
            Record(started, "session_meta", Meta(sessionId, started, cwd, branch, source ?? JsonValue.Create("vscode")!, originator, version, repositoryUrl, historyMode));
        }
    }

    public string SessionId { get; }

    public DateTimeOffset Started { get; }

    public string Cwd { get; }

    /// <summary>The date folder Codex puts the file in, which names no project.</summary>
    public string DateFolder { get; }

    /// <summary>The session file.</summary>
    public string FilePath { get; }

    /// <summary>The source key loom gives the session.</summary>
    public string SourceKey => "codex-session:" + SessionId;

    /// <summary>Every line written to the file so far, without line ends, in order.</summary>
    public IReadOnlyList<string> Lines => _written;

    /// <summary>The <c>session_meta</c> payload of a session, in the shape Codex writes it, with invented values.</summary>
    public static JsonObject Meta(
        string sessionId,
        DateTimeOffset started,
        string cwd,
        string? branch,
        JsonNode source,
        string originator,
        string version,
        string? repositoryUrl,
        string? historyMode)
    {
        var payload = new JsonObject
        {
            ["id"] = sessionId,
            ["session_id"] = sessionId,
            ["timestamp"] = Timestamp(started),
            ["cwd"] = cwd,
            ["originator"] = originator,
            ["cli_version"] = version,
            ["source"] = source.DeepClone(),
            ["thread_source"] = "user",
            ["model_provider"] = "openai",
            ["context_window"] = 272000,
            ["account_scoped"] = false,
            ["creator_account_id"] = "00000000-0000-4000-8000-0000000000a1",
            ["creator_user_id"] = "00000000-0000-4000-8000-0000000000b2",
            ["runtime_workspace_roots"] = new JsonArray(cwd),
            ["base_instructions"] = new JsonObject { ["text"] = "You are a coding agent working in the user's workspace.", ["provenance"] = "default" },
            ["git"] = new JsonObject
            {
                ["commit_hash"] = "0123456789abcdef0123456789abcdef01234567",
                ["branch"] = branch,
                ["repository_url"] = repositoryUrl,
            },
        };
        if (historyMode is not null)
        {
            payload["history_mode"] = historyMode;
        }

        return payload;
    }

    /// <summary>
    /// A message the user typed: its <c>response_item</c>, then the <c>item_completed</c> event that repeats it, as Codex
    /// writes both.
    /// </summary>
    public CodexSessionFile User(DateTimeOffset at, string text)
    {
        Message(at, "user", null, text);
        return Record(at, "event_msg", new JsonObject
        {
            ["type"] = "item_completed",
            ["item"] = new JsonObject
            {
                ["UserMessage"] = new JsonObject
                {
                    ["id"] = Id("item"),
                    ["client_id"] = Id("client"),
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text, ["text_elements"] = new JsonArray() }),
                },
            },
        });
    }

    /// <summary>A <c>user</c> message of several <c>input_text</c> items, with no event repeating it: Codex's own blocks among them.</summary>
    public CodexSessionFile UserItems(DateTimeOffset at, params string[] texts) => Message(at, "user", null, texts);

    /// <summary>
    /// A reply of Codex's, <c>commentary</c> (said while working) or <c>final_answer</c>: its <c>response_item</c>, then the
    /// <c>item_completed</c> event that repeats it.
    /// </summary>
    public CodexSessionFile Codex(DateTimeOffset at, string text, string phase = "final_answer")
    {
        Message(at, "assistant", phase, text);
        return Record(at, "event_msg", new JsonObject
        {
            ["type"] = "item_completed",
            ["item"] = new JsonObject
            {
                ["AgentMessage"] = new JsonObject
                {
                    ["phase"] = phase,
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "Text", ["text"] = text }),
                },
            },
        });
    }

    /// <summary>A <c>developer</c> message: Codex's instructions, never part of an excerpt.</summary>
    public CodexSessionFile Developer(DateTimeOffset at, string text) => Message(at, "developer", null, text);

    /// <summary>The <c>turn_context</c> of the next turn, which carries its folder.</summary>
    public CodexSessionFile TurnContext(DateTimeOffset at, string cwd) =>
        Record(at, "turn_context", new JsonObject
        {
            ["turn_id"] = Id("turn"),
            ["cwd"] = cwd,
            ["approval_policy"] = "on-request",
            ["model"] = "gpt-5.5-codex",
        });

    /// <summary>A reasoning item, a shell call and its output, events and token records: none is part of an excerpt.</summary>
    public CodexSessionFile Bookkeeping(DateTimeOffset at)
    {
        var call = Id("call");
        Record(at, "response_item", new JsonObject { ["type"] = "reasoning", ["summary"] = new JsonArray(), ["encrypted_content"] = "DROPPED-REASONING" });
        Record(at, "response_item", new JsonObject
        {
            ["type"] = "function_call",
            ["name"] = "shell",
            ["arguments"] = "{\"command\":[\"dotnet\",\"test\"],\"description\":\"DROPPED-TOOL-CALL\"}",
            ["call_id"] = call,
        });
        Record(at, "response_item", new JsonObject { ["type"] = "function_call_output", ["call_id"] = call, ["output"] = "DROPPED-TOOL-OUTPUT Passed: 42" });
        Record(at, "event_msg", new JsonObject { ["type"] = "token_count", ["info"] = null });
        Record(at, "world_state", new JsonObject { ["full"] = true, ["state"] = new JsonObject { ["note"] = "DROPPED-WORLD-STATE" } });
        return Record(at, "token_usage_record", new JsonObject { ["input_tokens"] = 1200, ["output_tokens"] = 80 });
    }

    /// <summary>A record of any type, queued with the next ordinal.</summary>
    public CodexSessionFile Record(DateTimeOffset at, string type, JsonNode payload)
    {
        _queued.Append(Line(at, type, payload)).Append('\n');
        return this;
    }

    /// <summary>
    /// The JSON line of a message the user typed, without its line end, for a test that writes it in pieces; it is not queued,
    /// but takes the next ordinal.
    /// </summary>
    public string UserLine(DateTimeOffset at, string text) =>
        Line(at, "response_item", MessagePayload("user", null, [text]));

    /// <summary>The lines of a fixture file, as they are; the ordinals go on from the fixture's last.</summary>
    public CodexSessionFile Fixture(string path)
    {
        var text = File.ReadAllText(path, Utf8).ReplaceLineEndings("\n");
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (JsonNode.Parse(line)?["ordinal"]?.GetValue<int>() is { } ordinal)
                {
                    _ordinal = ordinal + 1;
                }
            }
            catch (JsonException)
            {
                // A line loom cannot read, on purpose: it takes no ordinal.
            }
        }

        _queued.Append(text.EndsWith('\n') ? text : text + "\n");
        return this;
    }

    /// <summary>Text written as it is, without a line end added: a line Codex is still writing, or lines a test built.</summary>
    public CodexSessionFile Raw(string text)
    {
        _queued.Append(text);
        return this;
    }

    /// <summary>Appends the queued records to the file and keeps its write time at the session's start, as Codex does.</summary>
    public CodexSessionFile Write() => Write(Started);

    /// <summary>Appends the queued records to the file and sets its last write time.</summary>
    public CodexSessionFile Write(DateTimeOffset lastWrite)
    {
        Directory.CreateDirectory(DateFolder);
        var text = _queued.ToString();
        File.AppendAllText(FilePath, text, Utf8);
        Remember(text);
        _queued.Clear();
        File.SetLastWriteTimeUtc(FilePath, lastWrite.UtcDateTime);
        return this;
    }

    /// <summary>
    /// Replaces the whole file with the queued records, as Codex does when it re-creates a session's file, keeping the write
    /// time at the session's start.
    /// </summary>
    public CodexSessionFile Rewrite()
    {
        Directory.CreateDirectory(DateFolder);
        var text = _queued.ToString();
        File.WriteAllText(FilePath, text, Utf8);
        _written.Clear();
        _partial = "";
        Remember(text);
        _queued.Clear();
        File.SetLastWriteTimeUtc(FilePath, Started.UtcDateTime);
        return this;
    }

    /// <summary>The rendered turn the feed is expected to send for a message, in the given zone.</summary>
    public static string Turn(DateTimeOffset at, TimeZoneInfo zone, string speaker, string text) =>
        "[" + TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) + "] " + speaker + ": " + text;

    /// <summary>A time as Codex writes it: UTC, to the millisecond.</summary>
    public static string Timestamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private CodexSessionFile Message(DateTimeOffset at, string role, string? phase, params string[] texts) =>
        Record(at, "response_item", MessagePayload(role, phase, texts));

    private static JsonObject MessagePayload(string role, string? phase, string[] texts)
    {
        var itemType = role == "assistant" ? "output_text" : "input_text";
        var content = new JsonArray();
        foreach (var text in texts)
        {
            content.Add(new JsonObject { ["type"] = itemType, ["text"] = text });
        }

        var payload = new JsonObject
        {
            ["type"] = "message",
            ["role"] = role,
            ["content"] = content,
            ["id"] = Id("msg"),
            ["internal_chat_message_metadata_passthrough"] = new JsonObject { ["turn_id"] = Id("turn"), ["create_time"] = 1762243200 },
        };
        if (phase is not null)
        {
            payload["phase"] = phase;
            payload["status"] = "completed";
        }

        return payload;
    }

    private string Line(DateTimeOffset at, string type, JsonNode payload) =>
        new JsonObject
        {
            ["timestamp"] = Timestamp(at),
            ["ordinal"] = _ordinal++,
            ["type"] = type,
            ["payload"] = payload,
        }.ToJsonString();

    // A last piece without its line end is completed by a later write; only whole lines are remembered.
    private void Remember(string text)
    {
        var lines = (_partial + text).Split('\n');
        _written.AddRange(lines[..^1]);
        _partial = lines[^1];
    }

    private static string Id(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..16];
}
