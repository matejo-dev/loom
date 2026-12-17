using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Loom.Testing;

/// <summary>
/// Writes a Claude Code session file the way Claude Code lays it out: <c>projects/&lt;encoded working
/// folder&gt;/&lt;session id&gt;.jsonl</c>, one JSON record per line, with the record shapes of the sanitized fixtures
/// under <c>Loom.Contracts.Tests/ClaudeCode/Fixtures/sessions</c>. Records are queued and written by
/// <see cref="Write"/>, which also sets the file's last write time, since the feed reads a session only once it has
/// been quiet for a while and tests run on a fake clock.
/// </summary>
public sealed partial class ClaudeSessionFile
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly StringBuilder _queued = new();
    private string? _lastUuid;
    private int _records;
    private string _cwd;
    private string _gitBranch;

    public ClaudeSessionFile(
        string projectsFolder,
        string sessionId,
        string cwd = "/work/billing-service",
        string gitBranch = "feature/migrate-ledger")
    {
        SessionId = sessionId;
        Cwd = cwd;
        GitBranch = gitBranch;
        _cwd = cwd;
        _gitBranch = gitBranch;
        ProjectFolder = Path.Combine(projectsFolder, NotAlphanumeric().Replace(cwd, "-"));
        FilePath = Path.Combine(ProjectFolder, sessionId + ".jsonl");
    }

    public string SessionId { get; }

    public string Cwd { get; }

    public string GitBranch { get; }

    /// <summary>The project folder, named after the working folder as Claude Code names it (a lossy encoding).</summary>
    public string ProjectFolder { get; }

    /// <summary>The session file.</summary>
    public string FilePath { get; }

    /// <summary>The folder Claude Code keeps beside the file for the session's subagents and oversized tool results.</summary>
    public string SessionFolder => Path.Combine(ProjectFolder, SessionId);

    /// <summary>The source key loom gives the session.</summary>
    public string SourceKey => "cc-session:" + SessionId;

    /// <summary>
    /// The working folder and branch of the records queued from now on: Claude Code writes them on every record, and a
    /// session can change folder. The project folder stays the one the session started in.
    /// </summary>
    public ClaudeSessionFile MovesTo(string cwd, string gitBranch)
    {
        _cwd = cwd;
        _gitBranch = gitBranch;
        return this;
    }

    /// <summary>A message the user typed.</summary>
    public ClaudeSessionFile User(DateTimeOffset at, string text) =>
        Queue(Conversation("user", at, new Dictionary<string, object?> { ["role"] = "user", ["content"] = text }));

    /// <summary>
    /// The JSON line of a message the user typed, without its line end, for a test that writes it in pieces; it is not
    /// queued.
    /// </summary>
    public string UserLine(DateTimeOffset at, string text) =>
        JsonSerializer.Serialize(Conversation("user", at, new Dictionary<string, object?> { ["role"] = "user", ["content"] = text }));

    /// <summary>A text block of Claude's reply.</summary>
    public ClaudeSessionFile Claude(DateTimeOffset at, string text) =>
        Queue(Conversation("assistant", at, AssistantMessage(new Dictionary<string, object?> { ["type"] = "text", ["text"] = text })));

    /// <summary>A tool call of Claude's and its result: never part of an excerpt.</summary>
    public ClaudeSessionFile ToolCall(DateTimeOffset at, string command, string output)
    {
        var id = "toolu_" + (_records + 1).ToString("D4", CultureInfo.InvariantCulture);
        Queue(Conversation("assistant", at, AssistantMessage(new Dictionary<string, object?>
        {
            ["type"] = "tool_use",
            ["id"] = id,
            ["name"] = "Bash",
            ["input"] = new Dictionary<string, object?> { ["command"] = command },
        })));
        return Queue(Conversation("user", at, new Dictionary<string, object?>
        {
            ["role"] = "user",
            ["content"] = new object[]
            {
                new Dictionary<string, object?> { ["tool_use_id"] = id, ["type"] = "tool_result", ["content"] = output, ["is_error"] = false },
            },
        }));
    }

    /// <summary>A bookkeeping record of the given type, which carries no turn.</summary>
    public ClaudeSessionFile Bookkeeping(DateTimeOffset at, string type) =>
        Queue(new Dictionary<string, object?> { ["type"] = type, ["sessionId"] = SessionId, ["timestamp"] = Timestamp(at) });

    /// <summary>The lines of a fixture file, as they are.</summary>
    public ClaudeSessionFile Fixture(string path)
    {
        var text = File.ReadAllText(path, Utf8).ReplaceLineEndings("\n");
        _queued.Append(text.EndsWith('\n') ? text : text + "\n");
        return this;
    }

    /// <summary>Text written as it is, without a line end: a line Claude Code is still writing.</summary>
    public ClaudeSessionFile Raw(string text)
    {
        _queued.Append(text);
        return this;
    }

    /// <summary>Appends the queued records to the file and sets its last write time.</summary>
    public ClaudeSessionFile Write(DateTimeOffset lastWrite)
    {
        Directory.CreateDirectory(ProjectFolder);
        File.AppendAllText(FilePath, _queued.ToString(), Utf8);
        _queued.Clear();
        File.SetLastWriteTimeUtc(FilePath, lastWrite.UtcDateTime);
        return this;
    }

    /// <summary>Replaces the whole file with the queued records, as Claude Code does when it rewrites a session.</summary>
    public ClaudeSessionFile Rewrite(DateTimeOffset lastWrite)
    {
        Directory.CreateDirectory(ProjectFolder);
        File.WriteAllText(FilePath, _queued.ToString(), Utf8);
        _queued.Clear();
        File.SetLastWriteTimeUtc(FilePath, lastWrite.UtcDateTime);
        return this;
    }

    /// <summary>The rendered turn the feed is expected to send for a message, in the given zone.</summary>
    public static string Turn(DateTimeOffset at, TimeZoneInfo zone, string speaker, string text) =>
        "[" + TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) + "] " + speaker + ": " + text;

    private static string Timestamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> AssistantMessage(Dictionary<string, object?> block) => new()
    {
        ["id"] = "msg_" + Guid.NewGuid().ToString("N")[..20],
        ["type"] = "message",
        ["role"] = "assistant",
        ["model"] = "claude-sonnet-5-5",
        ["content"] = new object[] { block },
        ["stop_reason"] = null,
        ["usage"] = new Dictionary<string, object?> { ["input_tokens"] = 12, ["output_tokens"] = 34 },
    };

    private Dictionary<string, object?> Conversation(string type, DateTimeOffset at, Dictionary<string, object?> message)
    {
        var uuid = Guid.NewGuid().ToString("D");
        var record = new Dictionary<string, object?>
        {
            ["parentUuid"] = _lastUuid,
            ["isSidechain"] = false,
            ["cwd"] = _cwd,
            ["sessionId"] = SessionId,
            ["version"] = "2.1.96",
            ["gitBranch"] = _gitBranch,
            ["type"] = type,
            ["message"] = message,
            ["uuid"] = uuid,
            ["timestamp"] = Timestamp(at),
        };
        _lastUuid = uuid;
        return record;
    }

    private ClaudeSessionFile Queue(Dictionary<string, object?> record)
    {
        _records++;
        _queued.Append(JsonSerializer.Serialize(record)).Append('\n');
        return this;
    }

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex NotAlphanumeric();
}
