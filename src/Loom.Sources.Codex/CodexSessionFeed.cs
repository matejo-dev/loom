using System.Globalization;
using System.Text;
using System.Text.Json;
using Loom.Cli;
using Loom.Core;
using Loom.Core.Intake;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using SessionTurn = Loom.Core.Intake.SessionExcerpts.SessionTurn;

namespace Loom.Sources.Codex;

/// <summary>
/// The Codex sessions of one folder: the session files that the Codex CLI and its VS Code
/// extension write under <c>sessions/YYYY/MM/DD</c>, one source per session, read from where the last read stopped once the
/// session's last record is two minutes old. Only the user's typed text and Codex's replies reach the excerpt; a session
/// started by <c>codex exec</c> or by Codex itself as a sub-agent is placed and never analysed; a session of a kind loom does
/// not know, or written in a form it does not understand, fails on its own.
/// </summary>
public sealed class CodexSessionFeed : ISourceFeed
{
    /// <summary>The prefix of a session's source key, <c>codex-session:&lt;session id&gt;</c>.</summary>
    public const string SourcePrefix = "codex-session:";

    /// <summary>The prefix of a feed's name, <c>codex-sessions:&lt;folder&gt;</c>.</summary>
    public const string NamePrefix = "codex-sessions:";

    private const string ProjectFolderWords = ", project folder ";
    private const string BranchWords = ", branch ";

    private static readonly JsonSerializerOptions WatermarkJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly CodexSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<Stream, Stream> _wrap;

    /// <param name="options">Where to read.</param>
    /// <param name="time">The clock against which a session's last record is compared.</param>
    public CodexSessionFeed(CodexSessionOptions options, TimeProvider time)
        : this(options, time, stream => stream)
    {
    }

    /// <param name="options">Where to read.</param>
    /// <param name="time">The clock against which a session's last record is compared.</param>
    /// <param name="wrap">Wraps every session file the feed opens: tests count the files opened and the bytes read through it.</param>
    internal CodexSessionFeed(CodexSessionOptions options, TimeProvider time, Func<Stream, Stream> wrap)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(wrap);
        _options = options;
        _time = time;
        _wrap = wrap;
        Name = NameOf(options.SessionsFolder);
        DisplayName = $"Codex sessions in {options.SessionsFolder}";
    }

    /// <summary>The name of the feed that reads <paramref name="sessionsFolder"/>: <c>codex-sessions:&lt;folder&gt;</c>.</summary>
    public static SourceKey NameOf(string sessionsFolder) => new(NamePrefix + sessionsFolder);

    /// <summary>The source key of a session: <c>codex-session:&lt;session id&gt;</c>.</summary>
    public static SourceKey SourceOf(string sessionId) => new(SourcePrefix + sessionId);

    /// <summary>The feed's name, <see cref="NameOf"/> its folder.</summary>
    public SourceKey Name { get; }

    /// <summary>The feed in plain words: "Codex sessions in" its folder.</summary>
    public string DisplayName { get; }

    /// <summary>A session has no web page.</summary>
    public string? WebUrl(SourceKey source) => null;

    /// <summary>The last name of the folder the context names.</summary>
    public string? Folder(SourceKey source, string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var start = context.IndexOf(ProjectFolderWords, StringComparison.Ordinal);
        if (!source.Value.StartsWith(SourcePrefix, StringComparison.Ordinal) || start < 0)
        {
            return null;
        }

        start += ProjectFolderWords.Length;
        var end = context.LastIndexOf(BranchWords, StringComparison.Ordinal);
        var cwd = (end > start ? context[start..end] : context[start..]).TrimEnd('/', '\\', ' ');
        var name = cwd[(cwd.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.Length > 0 ? name : null;
    }

    /// <inheritdoc />
    public Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(since);
        return ReadFolderAsync(since, cancellationToken);
    }

    /// <summary>
    /// Places every session of the folder at its end, reading nothing of it: at the feed's first read, and when reading is
    /// switched on again.
    /// </summary>
    /// <remarks>
    /// Every session must be placed, one loom cannot read included: a source with no watermark is read from its start by a
    /// later poll, which would send what it held before to the model once loom, or its file, can be read. Such a session is
    /// placed without its kind, so that the next poll opens it again and <c>get_status</c> names it.
    /// </remarks>
    public Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken) =>
        ReadFolderAsync(null, cancellationToken);

    private async Task<FeedPoll> ReadFolderAsync(IReadOnlyDictionary<SourceKey, Watermark>? since, CancellationToken cancellationToken)
    {
        var folder = _options.SessionsFolder;
        var now = _time.GetUtcNow();
        var answers = new List<SourcePoll>();
        try
        {
            var files = Directory.EnumerateFiles(folder, "rollout-*.jsonl", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                })
                .Select(file => (Path: file, Id: SessionId(file)))
                .Where(file => file.Id is not null)
                .OrderBy(file => file.Path, StringComparer.Ordinal)
                .GroupBy(file => file.Id!, StringComparer.Ordinal);
            foreach (var copies in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = SourceOf(copies.Key);
                var position = since?.TryGetValue(source, out var saved) == true ? Position.Parse(saved) : null;
                if (position is not null && IsIgnored(position.Source))
                {
                    continue;
                }

                // Codex keeps the old write time even on the live file.
                var file = copies.First().Path;
                try
                {
                    if (copies.Count() > 1)
                    {
                        file = copies.Select(copy => new FileInfo(copy.Path))
                            .OrderByDescending(info => info.Exists ? info.Length : -1)
                            .First().FullName;
                    }

                    if (position is { Source: not null } && new FileInfo(file).Length == position.Offset)
                    {
                        continue;
                    }

                    await using var stream = _wrap(SessionFileLines.Open(file));
                    var answer = await ReadSessionAsync(source, copies.Key, stream, position, since is null, now, cancellationToken)
                        .ConfigureAwait(false);
                    if (answer is not null)
                    {
                        answers.Add(answer);
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Codex may archive the session between listing and opening it.
                }
                catch (InvalidOperationException ex) when (ex.InnerException is DecoderFallbackException && since is not null)
                {
                    // A string holding bytes that are not UTF-8 parses, and fails only when read: it fails this session
                    // alone, instead of every source's poll.
                    answers.Add(SourcePoll.Failed(source, SourceFailureKind.FormatNotUnderstood,
                        $"Session {copies.Key}: the file {file} holds text that is not UTF-8, which loom cannot read."));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException { InnerException: DecoderFallbackException })
                {
                    if (since is null)
                    {
                        // As for Claude Code, the length can place a session whose file cannot be read.
                        try
                        {
                            answers.Add(SourcePoll.Ok(source, new Position(null, null, new FileInfo(file).Length, null).ToWatermark()));
                        }
                        catch (Exception metadata) when (metadata is FileNotFoundException or DirectoryNotFoundException)
                        {
                            // The session disappeared while being placed.
                        }
                        catch (Exception metadata) when (metadata is IOException or UnauthorizedAccessException)
                        {
                            return FeedPoll.Failed(SourceFailureKind.Unreachable,
                                $"The session file {file} cannot be read, nor its length, so reading cannot start from now yet: {ex.Message}");
                        }
                    }
                    else
                    {
                        answers.Add(SourcePoll.Failed(source, SourceFailureKind.Unreachable, $"The session file {file} cannot be read: {ex.Message}"));
                    }
                }
            }
        }
        catch (DirectoryNotFoundException) when (_options.IsDefaultFolder && !Directory.Exists(folder))
        {
            return FeedPoll.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FeedPoll.Failed(SourceFailureKind.NotFound, $"Codex's sessions folder {folder} cannot be read: {ex.Message}");
        }

        return FeedPoll.Ok([.. answers]);
    }

    private static string? SessionId(string file)
    {
        const int UuidLength = 36;
        const string Prefix = "rollout-";
        var stem = Path.GetFileNameWithoutExtension(file);
        return stem.Length >= Prefix.Length + UuidLength
            && stem.StartsWith(Prefix, StringComparison.Ordinal)
            && string.Equals(Path.GetExtension(file), ".jsonl", StringComparison.Ordinal)
            && Guid.TryParseExact(stem.AsSpan(^UuidLength), "D", out _)
            ? stem[^UuidLength..]
            : null;
    }

    private async Task<SourcePoll?> ReadSessionAsync(
        SourceKey source, string sessionId, Stream stream, Position? since, bool baseline, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var end = await SessionFileLines.LastLineEndAsync(stream, cancellationToken).ConfigureAwait(false);
        if (end == 0)
        {
            return baseline ? SourcePoll.Ok(source, new Position(null, null, 0, null).ToWatermark()) : null;
        }

        var (lastAt, lastOrdinal) = await RecordBeforeAsync(stream, end, cancellationToken).ConfigureAwait(false);
        var recent = lastAt is { } at && now - at < SessionExcerpts.QuietPeriod;
        if (!baseline && since?.Source is not null && recent)
        {
            return null;
        }

        // Classify new sessions even while they are being written so that an exec or sub-agent can be placed once.
        var (meta, problem) = await MetadataAsync(stream, cancellationToken).ConfigureAwait(false);
        var displayName = Words(meta.Cwd);
        var ignored = IsIgnored(meta.Source);
        var known = ignored || StringValue(meta.Source) is "cli" or "vscode";
        var reached = new Position(problem is null && known ? meta.Source : null, meta.Version, end, lastOrdinal);
        if (baseline)
        {
            return SourcePoll.Ok(source, reached.ToWatermark()) with { DisplayName = displayName };
        }

        if (problem is not null)
        {
            return BadLine(source, sessionId, 0, problem, meta.Version, displayName);
        }

        // NOTE: a session of a kind loom does not know that started after the baseline gets no read position: placed, it would
        // be skipped once its kind is known; nothing of it was read, so reading it from its start then loses nothing.
        if (!known)
        {
            return SourcePoll.Failed(source, SourceFailureKind.FormatNotUnderstood,
                $"Session {sessionId} started by {KindName(meta.Source)} (originator {meta.Originator ?? "unknown"}, "
                + $"Codex {meta.Version ?? "unknown"}), a kind loom does not read.") with { DisplayName = displayName };
        }

        if (ignored)
        {
            return SourcePoll.Ok(source, reached.ToWatermark()) with { DisplayName = displayName };
        }

        if (recent || (since is { Source: not null } && end == since.Offset && lastOrdinal == since.Ordinal))
        {
            return null;
        }

        return await ReadTurnsAsync(source, sessionId, stream, since, reached, meta, cancellationToken).ConfigureAwait(false);
    }

    // Only the stored ordinal can confirm that a longer file is still the same copy.
    private static async Task<long> FromAsync(Stream stream, Position? since, long end, CancellationToken cancellationToken)
    {
        if (since is null || since.Offset == 0 || since.Offset > stream.Length)
        {
            return 0;
        }

        if (await SessionFileLines.ByteAtAsync(stream, since.Offset - 1, cancellationToken).ConfigureAwait(false) == '\n')
        {
            if (since.Ordinal is null || (await RecordBeforeAsync(stream, since.Offset, cancellationToken).ConfigureAwait(false)).Ordinal == since.Ordinal)
            {
                return since.Offset;
            }
        }
        else if (since.Ordinal is null)
        {
            // A baseline that could not open the file may have landed inside a line already being written.
            await foreach (var line in SessionFileLines.LinesForward(stream, since.Offset, cancellationToken).ConfigureAwait(false))
            {
                return Math.Min(end, line.Start + line.Bytes.Length + 1);
            }

            return end;
        }

        return 0;
    }

    private async Task<SourcePoll> ReadTurnsAsync(
        SourceKey source, string sessionId, Stream stream, Position? since, Position reached, Metadata meta, CancellationToken cancellationToken)
    {
        var from = await FromAsync(stream, since, reached.Offset, cancellationToken).ConfigureAwait(false);
        var (turns, cwd) = await LeadInAsync(stream, from, meta, cancellationToken).ConfigureAwait(false);
        var firstNew = turns.Count;
        var readThrough = from == 0 ? since?.Ordinal : null;
        SourcePoll? unclearFailure = null;
        // An append after the quiet check belongs to a later poll.
        await foreach (var raw in SessionFileLines.LinesForward(stream, from, cancellationToken).ConfigureAwait(false))
        {
            var lineEnd = raw.Start + raw.Bytes.Length + 1;
            if (lineEnd > reached.Offset)
            {
                break;
            }

            using var document = Parse(raw.Bytes);
            var record = document?.RootElement ?? default;
            var ordinal = Ordinal(record);
            var readBefore = ordinal <= readThrough
                || (from == 0 && since is { Ordinal: null } && raw.Start < since.Offset);
            var (turn, problem) = ParseTurn(record, cwd, meta);
            cwd = TurnFolder(record) ?? cwd;
            if (problem is not null && !readBefore)
            {
                var failure = BadLine(source, sessionId, raw.Start, problem, meta.Version ?? since?.Version, Words(cwd));
                if (readThrough is null || ordinal is not null)
                {
                    return unclearFailure ?? failure;
                }

                // A line without an ordinal may precede the old watermark in a rewritten file.
                unclearFailure ??= failure;
            }

            if (turn is not null)
            {
                turns.Add(turn);
            }

            if (readBefore)
            {
                turns.RemoveRange(0, Math.Max(0, turns.Count - SessionExcerpts.ContextTurns));
                firstNew = turns.Count;
                unclearFailure = null;
            }

            if (ordinal >= readThrough)
            {
                readThrough = null;
            }

            if (lineEnd == reached.Offset)
            {
                break;
            }
        }

        if (unclearFailure is not null)
        {
            return unclearFailure;
        }

        // If a rewritten copy ends earlier, keep the last ordinal already read as the file grows again.
        if (reached.Ordinal < since?.Ordinal)
        {
            reached = reached with { Ordinal = since!.Ordinal };
        }

        var excerpts = SessionExcerpts.Cut(turns, firstNew, SourceKind.CodexSession, _options.UserZone,
            last => Context(sessionId, last), folder => OriginOf(folder, meta));
        return SourcePoll.Ok(source, reached.ToWatermark(), [.. excerpts])
            with { DisplayName = Words(turns.LastOrDefault()?.Cwd ?? cwd) };
    }

    // The turns before an unchanged read position, and the folder in effect there. Read backwards: each turn uses the
    // first turn_context before it, or the session's initial folder. Unreadable old lines serve no context.
    private async Task<(List<SessionTurn> Turns, string? Cwd)> LeadInAsync(
        Stream stream, long from, Metadata meta, CancellationToken cancellationToken)
    {
        var turns = new List<SessionTurn>();
        string? cwd = null;
        var placed = 0;
        await foreach (var raw in SessionFileLines.LinesBackward(stream, from, cancellationToken).ConfigureAwait(false))
        {
            using var document = Parse(raw.Bytes);
            var record = document?.RootElement ?? default;
            if (TurnFolder(record) is { } folder)
            {
                cwd ??= folder;
                var branch = IsStartingFolder(folder, meta.Cwd) ? meta.Branch : null;
                for (; placed < turns.Count; placed++)
                {
                    turns[placed] = turns[placed] with { Cwd = folder, GitBranch = branch };
                }
            }
            else if (turns.Count < SessionExcerpts.ContextTurns && ParseTurn(record, meta.Cwd, meta).Turn is { } turn)
            {
                turns.Add(turn);
            }

            if (cwd is not null && placed == SessionExcerpts.ContextTurns)
            {
                break;
            }
        }

        turns.Reverse();
        return (turns, cwd ?? meta.Cwd);
    }

    private (SessionTurn? Turn, string? Problem) ParseTurn(JsonElement record, string? cwd, Metadata meta)
    {
        if (record.ValueKind is JsonValueKind.Undefined)
        {
            return (null, "is not JSON");
        }

        if (record.ValueKind is not JsonValueKind.Object)
        {
            return (null, "is not a JSON object");
        }

        var payload = Property(record, "payload");
        if (String(record, "type") != "response_item" || String(payload, "type") != "message")
        {
            return default;
        }

        var role = String(payload, "role");
        if (role is not ("user" or "assistant"))
        {
            return default;
        }

        var human = role == "user";
        var textType = human ? "input_text" : "output_text";
        const string BadContent = "is a message with content of a shape loom does not know";
        var content = Property(payload, "content");
        if (content.ValueKind != JsonValueKind.Array)
        {
            return (null, BadContent);
        }

        var texts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            var type = String(item, "type");
            if (type is null)
            {
                return (null, BadContent);
            }

            if (type is not ("input_text" or "output_text"))
            {
                continue;
            }

            if (String(item, "text") is not { } text)
            {
                return (null, BadContent);
            }

            if (string.Equals(type, textType, StringComparison.Ordinal))
            {
                var kept = human ? UserText(text) : text;
                if (kept is not null)
                {
                    texts.Add(kept);
                }
            }
        }

        var joined = string.Join('\n', texts).Trim();
        if (joined.Length == 0)
        {
            return default;
        }

        if (Timestamp(record) is not { } at)
        {
            return (null, "is a message without a readable timestamp");
        }

        var branch = IsStartingFolder(cwd, meta.Cwd) ? meta.Branch : null;
        return (new SessionTurn(at, SessionTranscriptFormat.Turn(TimeZoneInfo.ConvertTime(at, _options.UserZone),
            human ? SessionSpeaker.User : SessionSpeaker.Codex, joined), cwd, branch, human), null);
    }

    private static string? UserText(string text)
    {
        const string Request = "## My request for Codex:";
        var trimmed = text.AsSpan().Trim();
        if (trimmed.StartsWith("# AGENTS.md instructions", StringComparison.Ordinal) || IsCodexBlock(trimmed))
        {
            return null;
        }

        var marker = text.LastIndexOf(Request, StringComparison.Ordinal);
        return marker < 0 ? text : text[(marker + Request.Length)..].TrimStart();
    }

    private static bool IsCodexBlock(ReadOnlySpan<char> text)
    {
        if (text.Length < 2 || text[0] != '<' || !(char.IsLetter(text[1]) || text[1] == '_'))
        {
            return false;
        }

        var end = 2;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '-' or ':' or '.'))
        {
            end++;
        }

        return end < text.Length && (text[end] == '>' || char.IsWhiteSpace(text[end]))
            && text.EndsWith(string.Concat("</", text[1..end], ">"), StringComparison.Ordinal);
    }

    private static async Task<(Metadata Meta, string? Problem)> MetadataAsync(Stream stream, CancellationToken cancellationToken)
    {
        await foreach (var raw in SessionFileLines.LinesForward(stream, 0, cancellationToken).ConfigureAwait(false))
        {
            using var document = Parse(raw.Bytes);
            var record = document?.RootElement ?? default;
            var payload = Property(record, "payload");
            var source = Property(payload, "source");
            var git = Property(payload, "git");
            var meta = new Metadata(source.ValueKind == JsonValueKind.Undefined ? null : source.Clone(),
                String(payload, "cli_version"), String(payload, "originator"), String(payload, "cwd"),
                String(git, "branch"), String(git, "repository_url"));
            if (String(record, "type") != "session_meta" || source.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return (meta, "is not a session_meta record with a source");
            }

            var mode = Property(payload, "history_mode");
            return mode.ValueKind == JsonValueKind.Undefined || StringValue(mode) is "paginated" or "legacy"
                ? (meta, null)
                : (meta, $"has a history_mode loom does not know ({KindName(mode)})");
        }

        return (new Metadata(null, null, null, null, null, null), "is missing its session_meta record");
    }

    private static bool IsIgnored(JsonElement? source) =>
        StringValue(source) == "exec" || Property(source ?? default, "subagent").ValueKind != JsonValueKind.Undefined;

    private static string KindName(JsonElement? source) => StringValue(source) ?? source?.GetRawText() ?? "unknown";

    private static string? TurnFolder(JsonElement record) =>
        String(record, "type") == "turn_context" ? String(Property(record, "payload"), "cwd") : null;

    // Codex records the branch only when the session starts.
    // NOTE: a session continued on another branch in its starting folder still carries the branch recorded at the start.
    private static string Context(string sessionId, SessionTurn last)
    {
        var context = "Codex session " + sessionId;
        if (!string.IsNullOrWhiteSpace(last.Cwd))
        {
            context += ProjectFolderWords + last.Cwd;
        }

        if (!string.IsNullOrWhiteSpace(last.GitBranch))
        {
            context += BranchWords + last.GitBranch;
        }

        return context;
    }

    private static string? OriginOf(string folder, Metadata meta)
    {
        if (Path.IsPathFullyQualified(folder) && Directory.Exists(folder))
        {
            return GitRemote.OriginOf(folder);
        }

        return IsStartingFolder(folder, meta.Cwd) ? meta.Repository : null;
    }

    // Compare the recorded paths ordinally at a folder boundary, accepting either separator as Folder does.
    private static bool IsStartingFolder(string? cwd, string? startingFolder)
    {
        if (string.IsNullOrWhiteSpace(cwd) || string.IsNullOrWhiteSpace(startingFolder))
        {
            return false;
        }

        var folder = cwd.Replace('\\', '/').TrimEnd('/');
        var start = startingFolder.Replace('\\', '/').TrimEnd('/');
        return folder.StartsWith(start, StringComparison.Ordinal)
            && (folder.Length == start.Length || folder[start.Length] == '/');
    }

    private static string? Words(string? folder) =>
        string.IsNullOrWhiteSpace(folder) ? null : "A Codex session in " + folder;

    private static SourcePoll BadLine(SourceKey source, string sessionId, long offset, string problem, string? version, string? displayName) =>
        SourcePoll.Failed(source, SourceFailureKind.FormatNotUnderstood,
            $"Session {sessionId}: the line at byte {offset.ToString(CultureInfo.InvariantCulture)} {problem} (Codex {version ?? "unknown"}).")
            with { DisplayName = displayName };

    private static async Task<(DateTimeOffset? Timestamp, long? Ordinal)> RecordBeforeAsync(
        Stream stream, long boundary, CancellationToken cancellationToken)
    {
        await foreach (var raw in SessionFileLines.LinesBackward(stream, boundary, cancellationToken).ConfigureAwait(false))
        {
            using var document = Parse(raw.Bytes);
            var record = document?.RootElement ?? default;
            return (Timestamp(record), Ordinal(record));
        }

        return default;
    }

    private static JsonDocument? Parse(byte[] bytes)
    {
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DateTimeOffset? Timestamp(JsonElement record) =>
        DateTimeOffset.TryParse(String(record, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at : null;

    private static long? Ordinal(JsonElement record)
    {
        var ordinal = Property(record, "ordinal");
        return ordinal.ValueKind == JsonValueKind.Number && ordinal.TryGetInt64(out var number) ? number : null;
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? String(JsonElement element, string name) => StringValue(Property(element, name));

    private static string? StringValue(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private sealed record Metadata(JsonElement? Source, string? Version, string? Originator, string? Cwd, string? Branch, string? Repository);

    /// <summary>The watermark's content.</summary>
    private sealed record Position(JsonElement? Source, string? Version, long Offset, long? Ordinal)
    {
        public static Position? Parse(Watermark watermark)
        {
            try
            {
                return JsonSerializer.Deserialize<Position>(watermark.Value, WatermarkJson) is { Offset: >= 0 } position ? position : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public Watermark ToWatermark() => new(JsonSerializer.Serialize(this, WatermarkJson));
    }
}

/// <summary>Where the Codex session feed reads.</summary>
/// <param name="SessionsFolder">One folder of <c>Sources:Codex:SessionsFolders</c>, a full path.</param>
/// <param name="UserZone">The user's time zone, in which each turn's timestamp is written.</param>
/// <param name="IsDefaultFolder">
/// The folder is Codex's own, the list being unset: missing, because Codex was never used on the PC, it answers nothing and
/// is no failure. A folder the user listed that is missing fails the feed.
/// </param>
public sealed record CodexSessionOptions(string SessionsFolder, TimeZoneInfo UserZone, bool IsDefaultFolder = false)
{
    /// <summary>
    /// Codex's session folder when the configuration does not list one: <c>sessions</c> under <c>CODEX_HOME</c> when that
    /// variable is set, else under <c>.codex</c> in the user's home folder.
    /// </summary>
    /// <param name="codexHome">The value of <c>CODEX_HOME</c>, or null when it is not set.</param>
    /// <param name="home">The user's home folder.</param>
    public static string DefaultSessionsFolder(string? codexHome, string home) =>
        string.IsNullOrWhiteSpace(codexHome)
            ? Path.Combine(home, ".codex", "sessions")
            : Path.Combine(codexHome, "sessions");
}
