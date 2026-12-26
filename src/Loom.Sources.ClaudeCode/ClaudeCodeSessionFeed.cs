using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loom.Cli;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using SessionTurn = Loom.Core.Intake.SessionExcerpts.SessionTurn;

namespace Loom.Sources.ClaudeCode;

/// <summary>
/// Claude Code sessions as a source: one <c>.jsonl</c> file per session directly under a project
/// folder of Claude Code's <c>projects</c> folder, one JSON record per line. Each session is one source,
/// <c>cc-session:&lt;session id&gt;</c>, whose watermark is the byte offset after its last complete line plus the
/// <c>uuid</c> of the last record read.
/// </summary>
/// <remarks>
/// Only the human turns and the assistant's text reach the excerpt, as timestamped <c>USER:</c> and <c>CLAUDE:</c>
/// turns in the user's zone; everything else in the file is dropped. A session is read only once it has been quiet
/// for <see cref="QuietPeriod"/>, because an active session is written every few seconds and a mid-turn excerpt
/// yields half a plan.
/// </remarks>
public sealed partial class ClaudeCodeSessionFeed : ISourceFeed
{
    /// <summary>The prefix of every source key of this feed.</summary>
    public const string SourcePrefix = "cc-session:";

    /// <summary>How long a session file must go unwritten before it is read.</summary>
    public static readonly TimeSpan QuietPeriod = SessionExcerpts.QuietPeriod;

    /// <summary>The size an excerpt is cut at, in estimated tokens, at turn boundaries.</summary>
    public const int ExcerptTokenBudget = SessionExcerpts.ExcerptTokenBudget;

    /// <summary>
    /// The token estimate: characters of the rendered excerpt divided by this. Four characters per token is the usual
    /// rough figure for English; the budget is a size limit, not a billing figure, so a rough estimate is enough.
    /// </summary>
    public const int CharactersPerToken = SessionExcerpts.CharactersPerToken;

    /// <summary>How many turns before the first new one an excerpt repeats as context.</summary>
    public const int ContextTurns = SessionExcerpts.ContextTurns;

    private static readonly JsonSerializerOptions WatermarkJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ClaudeCodeSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<Stream, Stream> _wrap;

    // The project folder of each session, by id, as the folder name Claude Code files it under, or null for a session not
    // in this feed's folder: learnt at each read, else looked up once.
    private readonly ConcurrentDictionary<string, string?> _projects = new(StringComparer.Ordinal);

    // Until when the folder is taken as unreadable after a lookup failed, so that a folder out of reach (a WSL distribution
    // not running) is not scanned again for every card of every panel read.
    private long _unreadableUntilTicks;

    /// <summary>How long a projects folder that could not be read is not looked in again to place a session.</summary>
    public static readonly TimeSpan UnreadableFor = TimeSpan.FromMinutes(1);

    /// <param name="options">Where to read and what to leave out.</param>
    /// <param name="time">The clock against which a session's last write is compared (<see cref="QuietPeriod"/>).</param>
    public ClaudeCodeSessionFeed(ClaudeCodeSessionOptions options, TimeProvider time)
        : this(options, time, stream => stream)
    {
    }

    /// <param name="options">Where to read and what to leave out.</param>
    /// <param name="time">The clock against which a session's last write is compared (<see cref="QuietPeriod"/>).</param>
    /// <param name="wrap">Wraps every session file the feed opens: tests count the bytes a poll reads through it.</param>
    internal ClaudeCodeSessionFeed(ClaudeCodeSessionOptions options, TimeProvider time, Func<Stream, Stream> wrap)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(wrap);
        _options = options;
        _time = time;
        _wrap = wrap;
        Name = NameOf(options.ProjectsFolder);
        DisplayName = $"Claude Code sessions in {options.ProjectsFolder}";
    }

    /// <summary>
    /// The name of the one session feed of loom before each folder had its own feed, whatever folder it read; its read positions move to the
    /// feed of that folder once (<see cref="NameOf"/>).
    /// </summary>
    public const string FormerName = "cc-sessions";

    /// <summary>
    /// The name of the feed that reads <paramref name="projectsFolder"/>: <c>cc-sessions:&lt;folder&gt;</c>, so that each folder
    /// keeps its own read positions wherever the list places it, and fails alone.
    /// </summary>
    // NOTE: the folder is taken as written, with no change of case, since capitals tell folders apart on WSL and Linux.
    // A folder listed again with different capitals becomes a new feed, read from its baseline, and its old
    // read positions are orphaned: kept in the store, used by no feed.
    public static SourceKey NameOf(string projectsFolder) => new(FormerName + ":" + projectsFolder);

    /// <summary>The feed's name, <see cref="NameOf"/> its folder.</summary>
    public SourceKey Name { get; }

    /// <summary>The feed in plain words: "Claude Code sessions in" its folder.</summary>
    public string DisplayName { get; }

    /// <summary>A session has no web page: no source of this feed is a link.</summary>
    public string? WebUrl(SourceKey source) => null;

    /// <summary>
    /// The folder of a session in this feed's folder: its Claude Code project, the folder
    /// Claude Code files the session under, whatever subfolder its turns ran in. Claude Code names that folder after the
    /// path the session started in with every character but letters and digits written <c>-</c>, which loses the path, so
    /// the project is the folder that encloses the project folder named in <paramref name="context"/> and is written so:
    /// <c>/home/dario/dev/foo</c> for <c>-home-dario-dev-foo</c> and a context in
    /// <c>…/foo/sub/bar</c>. When none encloses it, the folder the context names. Null for a key
    /// this feed did not write, a session not in its folder, or a text with no project folder.
    /// </summary>
    /// <remarks>
    /// The session's file is known from the last read; before the first read since loom started, it is looked up once in
    /// the folder's project folders. A folder that cannot be read places nothing, and is not looked in again for
    /// <see cref="UnreadableFor"/>.
    /// </remarks>
    public string? Folder(SourceKey source, string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!source.Value.StartsWith(SourcePrefix, StringComparison.Ordinal)
            || ProjectOf(source.Value[SourcePrefix.Length..]) is not { } project)
        {
            return null;
        }

        return FolderOf(project, context);
    }

    /// <summary>
    /// The name of the project a text ran in (<see cref="Folder"/>): the last name of the folder that encloses the
    /// project folder named in <paramref name="context"/> and is written <paramref name="project"/> by Claude Code, in
    /// any case; else that folder's own last name; null when the context names no project folder.
    /// </summary>
    /// <remarks>
    /// The case is ignored because on Windows the projects folder is <c>c--Users-…</c> while sessions record their folder
    /// as both <c>c:\Users\…</c> and <c>C:\Users\…</c>. A known limit: a folder written the Git Bash way,
    /// <c>/c/Users/…</c>, never matches <c>c--Users-…</c>, so a session working in a subfolder of it is placed by that
    /// subfolder's name; at the project's own folder the fallback gives the right name.
    /// </remarks>
    public static string? FolderOf(string project, string context)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(context);
        var start = context.IndexOf(ProjectFolderWords, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += ProjectFolderWords.Length;
        var end = context.LastIndexOf(BranchWords, StringComparison.Ordinal);
        var cwd = (end > start ? context[start..end] : context[start..]).TrimEnd('/', '\\', ' ');
        for (var folder = cwd; folder.Length > 0; folder = Parent(folder))
        {
            if (string.Equals(NotAlphanumeric().Replace(folder, "-"), project, StringComparison.OrdinalIgnoreCase))
            {
                return LastName(folder);
            }
        }

        return LastName(cwd);
    }

    // The folder above, "" above the root.
    private static string Parent(string folder)
    {
        var cut = folder.LastIndexOfAny(['/', '\\']);
        return cut > 0 ? folder[..cut] : string.Empty;
    }

    private static string? LastName(string folder)
    {
        var name = folder[(folder.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.Length > 0 ? name : null;
    }

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex NotAlphanumeric();

    // The project folder name of a session read now.
    private void Remember(string file) =>
        _projects[Path.GetFileNameWithoutExtension(file)] = Path.GetFileName(Path.GetDirectoryName(file));

    // The project folder name of a session, from the last read, else looked up once among the folder's project folders;
    // null for a session not there, or when the folder cannot be read (not remembered for the session, so a call after
    // UnreadableFor looks again).
    private string? ProjectOf(string sessionId)
    {
        if (_projects.TryGetValue(sessionId, out var known))
        {
            return known;
        }

        var now = _time.GetUtcNow().UtcTicks;
        if (now < Interlocked.Read(ref _unreadableUntilTicks))
        {
            return null;
        }

        try
        {
            var copies = ProjectFolders(_options.ProjectsFolder)
                .Select(project => Path.Combine(project, sessionId + ".jsonl"))
                .Where(File.Exists)
                .ToList();
            var project = copies.Count == 0 ? null : Path.GetFileName(Path.GetDirectoryName(copies.Count == 1 ? copies[0] : LiveCopy(copies)));
            _projects[sessionId] = project;
            return project;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Interlocked.Exchange(ref _unreadableUntilTicks, (now + UnreadableFor.Ticks));
            return null;
        }
    }

    /// <summary>The source key of a session.</summary>
    public static SourceKey SourceOf(string sessionId) => new(SourcePrefix + sessionId);

    /// <remarks>The references of open plans are the work item feed's concern: this feed ignores them.</remarks>
    public async Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(since);
        var folder = _options.ProjectsFolder;
        if (!Directory.Exists(folder))
        {
            return MissingFolder(folder);
        }

        var now = _time.GetUtcNow();
        var answers = new List<SourcePoll>();
        foreach (var file in SessionFiles(folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Remember(file);
            var sessionId = Path.GetFileNameWithoutExtension(file);
            var source = SourceOf(sessionId);
            try
            {
                if (now - new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero) < QuietPeriod)
                {
                    continue;
                }

                var position = since.TryGetValue(source, out var watermark) ? Position.Parse(watermark) : null;

                // Sessions can reach hundreds of megabytes and every poll lists them all: one whose length is still
                // its watermark's has nothing new, so it is not opened. A shorter or longer file is read as before.
                if (position is not null && new FileInfo(file).Length == position.Offset)
                {
                    continue;
                }

                await using var stream = Open(file);
                var answer = await ReadAsync(sessionId, source, stream, position, cancellationToken).ConfigureAwait(false);
                if (answer is not null)
                {
                    answers.Add(answer);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Claude Code deleted the session between the listing and the read (it deletes old sessions): nothing to read.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                answers.Add(SourcePoll.Failed(source, SourceFailureKind.Unreachable, $"The session file {file} cannot be read: {ex.Message}"));
            }
        }

        return FeedPoll.Ok([.. answers]);
    }

    /// <summary>
    /// Every existing session, quiet or not, read up to its last complete line, with no excerpt: reading starts from the
    /// first poll. A missing projects folder fails as <see cref="PollAsync"/> does, and the core asks again.
    /// Only the end of each file is read.
    /// </summary>
    /// <remarks>
    /// Every session must be placed: a source with no watermark is read from its start by the next poll, which would send
    /// everything it held before the first poll to the model. A session that cannot be opened (locked, or not readable)
    /// is therefore placed at its length, which the folder gives without opening the file; a later poll that cannot open
    /// it fails that session alone. Only a session whose length cannot be had either fails the whole baseline.
    /// </remarks>
    public async Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        var folder = _options.ProjectsFolder;
        if (!Directory.Exists(folder))
        {
            return MissingFolder(folder);
        }

        var answers = new List<SourcePoll>();
        foreach (var file in SessionFiles(folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Remember(file);
            var source = SourceOf(Path.GetFileNameWithoutExtension(file));
            try
            {
                await using var stream = Open(file);
                answers.Add(SourcePoll.Ok(source, (await EndAsync(stream, cancellationToken).ConfigureAwait(false)).ToWatermark()));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Deleted between the listing and the read: there is nothing to place.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // NOTE: the length may fall inside a line Claude Code is writing; that line then counts as read before and
                // reaches the model only as context (ReadAsync). Without opening the file there is no telling.
                long length;
                try
                {
                    length = new FileInfo(file).Length;
                }
                catch (Exception metadata) when (metadata is FileNotFoundException or DirectoryNotFoundException)
                {
                    continue;
                }
                catch (Exception metadata) when (metadata is IOException or UnauthorizedAccessException)
                {
                    return FeedPoll.Failed(
                        SourceFailureKind.Unreachable,
                        $"The session file {file} cannot be read, nor its length, so reading cannot start from now yet: {ex.Message}");
                }

                answers.Add(SourcePoll.Ok(source, new Position(length, null).ToWatermark()));
            }
        }

        return FeedPoll.Ok([.. answers]);
    }

    private static FeedPoll MissingFolder(string folder) => FeedPoll.Failed(
        SourceFailureKind.NotFound,
        $"Claude Code's projects folder {folder} does not exist or cannot be reached (a WSL distribution that is not running, say). "
        + "Set Sources:ClaudeCode:ProjectsFolders to the folders where Claude Code keeps its sessions; the other folders are read as usual.");

    // Only projects/<project>/<session>.jsonl: a session's subagents and oversized tool results live in a folder named
    // after the session, one level further down, and are never read. One file per session: when a project
    // folder moves, Claude Code copies its sessions into the new project folder and leaves the old copies, so one session
    // id can have several files; the one written last is the session, the others are frozen copies and never read.
    private static IEnumerable<string> SessionFiles(string projectsFolder) =>
        ProjectFolders(projectsFolder)
            .Order(StringComparer.Ordinal)
            .SelectMany(project => Directory.EnumerateFiles(project, "*.jsonl", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
            .Where(file => string.Equals(Path.GetExtension(file), ".jsonl", StringComparison.Ordinal))
            .GroupBy(Path.GetFileName, StringComparer.Ordinal)
            .Select(copies => copies.Count() == 1 ? copies.First() : LiveCopy(copies));

    // The project folders of the user's sessions: never the folder of one of loom's own calls, where Claude Code may have
    // saved a calendar page or a transcript that loom reads and deletes.
    private static IEnumerable<string> ProjectFolders(string projectsFolder) =>
        Directory.EnumerateDirectories(projectsFolder).Where(project => !CliWorkFolder.IsClaudeCodeProjectOfOne(Path.GetFileName(project)));

    // The copy written last, then the longest, then the first by path, so that identical copies always give the same one.
    private static string LiveCopy(IEnumerable<string> copies) =>
        copies.Select(file => new FileInfo(file))
            .OrderByDescending(file => file.Exists ? file.LastWriteTimeUtc : DateTime.MinValue)
            .ThenByDescending(file => file.Exists ? file.Length : -1)
            .ThenBy(file => file.FullName, StringComparer.Ordinal)
            .First().FullName;

    private Stream Open(string file) => _wrap(SessionFileLines.Open(file));

    // What one session added since its watermark, or null when it added no complete line. Sessions can reach hundreds of
    // megabytes, mostly tool results, so a file is never loaded whole: it is read line by line from the watermark on,
    // keeping only the turns, and back from the watermark only as far as the turns an excerpt repeats as context.
    // NOTE: one line is still held whole while it is parsed, and a tool result can make a single line megabytes long.
    private async Task<SourcePoll?> ReadAsync(
        string sessionId, SourceKey source, Stream stream, Position? since, CancellationToken cancellationToken)
    {
        if (since is not null && stream.Length == since.Offset)
        {
            return null;
        }

        // A file shorter than its watermark was rewritten: it is read again from its start, and only what follows the
        // last record read before is new. A rewritten file that no longer holds that record is new as a whole.
        // A session with no watermark is read whole: it was created after the first poll, whose baseline gave every
        // session that existed then a watermark at its end (BaselineAsync).
        var rewritten = since is not null && stream.Length < since.Offset;

        // A longer file whose watermark does not fall just after the record it names is another copy of the session (a
        // project moved, its sessions copied to the new project folder): the offset means nothing in it. It is read from
        // its start, and only what follows the last record read before is new; a copy that no longer holds that record is
        // placed at its end, sending nothing, since the session was read before, in its other file.
        var moved = !rewritten && since is { Uuid: { } named, Offset: > 0 }
            && !await HoldsAtAsync(stream, since.Offset, named, cancellationToken).ConfigureAwait(false);
        var from = since is null || rewritten || moved ? 0 : since.Offset;
        var readBefore = rewritten || moved ? since!.Uuid : null;
        var foundReadBefore = false;

        // A watermark inside a line comes from a baseline that could not open the file: that line was there before the
        // first poll, so it is read before, and the new lines start after it.
        var insideLine = from > 0 && await SessionFileLines.ByteAtAsync(stream, from - 1, cancellationToken).ConfigureAwait(false) != '\n';
        var newFrom = from;

        var turns = new List<SessionTurn>();
        var firstNewTurn = 0;
        SessionLine? failed = null;
        string? lastUuid = null;
        var end = from;
        await foreach (var raw in SessionFileLines.LinesForward(stream, from, cancellationToken).ConfigureAwait(false))
        {
            end = raw.Start + raw.Bytes.Length + 1;
            if (insideLine && raw.Start == from)
            {
                newFrom = end;
                continue;
            }

            if (IsBlank(raw.Bytes))
            {
                continue;
            }

            var line = ParseLine(raw.Start, raw.Bytes);
            lastUuid = line.Uuid ?? lastUuid;
            if (line.Problem is not null)
            {
                // A line read before was understood then; only new lines can fail the session. In a rewritten file a
                // line is known to be new only once no later line is the last record read before.
                if (readBefore is null)
                {
                    return FormatNotUnderstood(sessionId, source, line);
                }

                failed ??= line;
                continue;
            }

            if (line.Turn is { } turn)
            {
                turns.Add(turn);
            }

            if (readBefore is not null && string.Equals(line.Uuid, readBefore, StringComparison.Ordinal))
            {
                // Everything so far was read before: only the turns an excerpt may repeat as context are kept.
                turns.RemoveRange(0, Math.Max(0, turns.Count - ContextTurns));
                firstNewTurn = turns.Count;
                failed = null;
                foundReadBefore = true;
            }
        }

        if (end <= from)
        {
            return null;
        }

        if (moved && !foundReadBefore)
        {
            return SourcePoll.Ok(source, new Position(end, lastUuid ?? since!.Uuid).ToWatermark()) with { DisplayName = Words(turns) };
        }

        if (failed is not null)
        {
            return FormatNotUnderstood(sessionId, source, failed);
        }

        var reached = new Position(end, lastUuid ?? since?.Uuid).ToWatermark();
        if (firstNewTurn == turns.Count)
        {
            return SourcePoll.Ok(source, reached) with { DisplayName = Words(turns) };
        }

        if (since is not null && !rewritten && !moved)
        {
            var context = await TurnsBeforeAsync(stream, newFrom, ContextTurns, cancellationToken).ConfigureAwait(false);
            turns.InsertRange(0, context);
            firstNewTurn = context.Count;
        }

        return SourcePoll.Ok(source, reached, [.. SessionExcerpts.Cut(turns, firstNewTurn, SourceKind.ClaudeSession, _options.UserZone, last => Context(sessionId, last), GitRemote.OriginOf)]) with { DisplayName = Words(turns) };
    }

    // The session in plain words, by the folder of its last turn read that names one, as its context does; null when no turn read names one, and so on a read that fails, since the key holds no folder.
    private static string? Words(List<SessionTurn> turns) =>
        turns.LastOrDefault(t => !string.IsNullOrWhiteSpace(t.Cwd)) is { Cwd: { } folder } ? "A Claude Code session in " + folder : null;

    private static SourcePoll FormatNotUnderstood(string sessionId, SourceKey source, SessionLine line) => SourcePoll.Failed(
        source,
        SourceFailureKind.FormatNotUnderstood,
        $"Session {sessionId}: the line at byte {line.Start.ToString(CultureInfo.InvariantCulture)} {line.Problem}. Claude Code may have changed its session format.");

    // Up to the given number of turns of the lines that end before a line boundary, read backwards, in file order. Lines
    // loom cannot read are skipped: they were read before, and understood then.
    private async Task<List<SessionTurn>> TurnsBeforeAsync(Stream stream, long boundary, int count, CancellationToken cancellationToken)
    {
        var turns = new List<SessionTurn>();
        await foreach (var raw in SessionFileLines.LinesBackward(stream, boundary, cancellationToken).ConfigureAwait(false))
        {
            if (turns.Count == count)
            {
                break;
            }

            if (!IsBlank(raw.Bytes) && ParseLine(raw.Start, raw.Bytes).Turn is { } turn)
            {
                turns.Add(turn);
            }
        }

        turns.Reverse();
        return turns;
    }

    // The end of a session as a baseline places it: after its last complete line, whatever its lines say, with the uuid
    // of the last record before it. A line that is not complete yet is read by a later poll, once it is.
    private async Task<Position> EndAsync(Stream stream, CancellationToken cancellationToken)
    {
        var end = await SessionFileLines.LastLineEndAsync(stream, cancellationToken).ConfigureAwait(false);
        return new Position(end, await LastUuidBeforeAsync(stream, end, cancellationToken).ConfigureAwait(false));
    }

    // The uuid of the last record before a line boundary, or null when no record before it has one.
    private async Task<string?> LastUuidBeforeAsync(Stream stream, long boundary, CancellationToken cancellationToken)
    {
        await foreach (var raw in SessionFileLines.LinesBackward(stream, boundary, cancellationToken).ConfigureAwait(false))
        {
            if (!IsBlank(raw.Bytes) && ParseLine(raw.Start, raw.Bytes).Uuid is { } uuid)
            {
                return uuid;
            }
        }

        return null;
    }

    // Whether a watermark with a uuid still means what it meant in this file: it falls just after a line end, as every such
    // watermark was placed, and the last record before it is the one it names.
    private async Task<bool> HoldsAtAsync(Stream stream, long offset, string uuid, CancellationToken cancellationToken) =>
        offset <= stream.Length
        && await SessionFileLines.ByteAtAsync(stream, offset - 1, cancellationToken).ConfigureAwait(false) == '\n'
        && string.Equals(await LastUuidBeforeAsync(stream, offset, cancellationToken).ConfigureAwait(false), uuid, StringComparison.Ordinal);

    private static bool IsBlank(byte[] line) => line.AsSpan().Trim(" \t\r"u8).IsEmpty;

    private SessionLine ParseLine(long start, ReadOnlyMemory<byte> line)
    {
        string? uuid = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var record = document.RootElement;
            if (record.ValueKind != JsonValueKind.Object)
            {
                return new SessionLine(start, null, null, "is not a JSON object");
            }

            uuid = String(record, "uuid");
            var type = String(record, "type");
            var speaker = type switch
            {
                "user" => SessionSpeaker.User,
                "assistant" => SessionSpeaker.Claude,
                // Every other type is bookkeeping, known or not: Claude Code adds record types as its format drifts.
                _ => (SessionSpeaker?)null,
            };
            if (speaker is null || True(record, "isSidechain") || True(record, "isMeta") || True(record, "isCompactSummary")
                || NotTypedByTheUser(record))
            {
                return new SessionLine(start, uuid, null, null);
            }

            var cwd = String(record, "cwd");
            if (cwd is not null && _options.LoomOwnedFolders.Any(folder => IsUnder(cwd, folder)))
            {
                return new SessionLine(start, uuid, null, null);
            }

            if (!Texts(record, out var texts))
            {
                return new SessionLine(start, uuid, null, $"is a {type} record of a shape loom does not know");
            }

            var text = string.Join('\n', texts).Trim();
            if (text.Length == 0)
            {
                return new SessionLine(start, uuid, null, null);
            }

            if (!DateTimeOffset.TryParse(String(record, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                return new SessionLine(start, uuid, null, $"is a {type} record without a readable timestamp");
            }

            var turn = new SessionTurn(
                at,
                SessionTranscript.Turn(TimeZoneInfo.ConvertTime(at, _options.UserZone), speaker.Value, text),
                cwd,
                String(record, "gitBranch"),
                speaker == SessionSpeaker.User);
            return new SessionLine(start, uuid, turn, null);
        }
        catch (JsonException)
        {
            return new SessionLine(start, null, null, "is not JSON");
        }
        catch (InvalidOperationException ex) when (ex.InnerException is DecoderFallbackException)
        {
            // As in the Codex feed, a JSON string can parse and fail only when decoded.
            return new SessionLine(start, uuid, null, "holds text that is not UTF-8, which loom cannot read");
        }
    }

    // Newer Claude Code versions say who wrote a user record in origin.kind: "human" when the user typed it, another kind
    // when Claude Code wrote it, such as the notification of a finished background task. Older versions have no origin: their user records are the user's.
    private static bool NotTypedByTheUser(JsonElement record) =>
        record.TryGetProperty("origin", out var origin)
        && origin.ValueKind == JsonValueKind.Object
        && String(origin, "kind") is { } kind
        && kind != "human";

    // The text a user or assistant record carries: the message's content as a string, or its text blocks. Blocks of
    // another type (thinking, tool calls and results, images) carry no turn. False when the record has another shape.
    private static bool Texts(JsonElement record, out List<string> texts)
    {
        texts = [];
        if (!record.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content))
        {
            return false;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            texts.Add(content.GetString()!);
            return true;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var block in content.EnumerateArray())
        {
            var blockType = block.ValueKind == JsonValueKind.Object ? String(block, "type") : null;
            if (blockType is null)
            {
                return false;
            }

            if (blockType == "text")
            {
                if (String(block, "text") is not { } text)
                {
                    return false;
                }

                texts.Add(text);
            }
        }

        return true;
    }

    // Source metadata only, never a judgement about the text; the folder and branch of the last turn,
    // since a session can change folder.
    // NOTE: FolderOf parses these words in contexts already stored with excerpts: rewording them breaks the
    // folder of every card stored before the change, which then falls back to "Other".
    private const string ProjectFolderWords = ", project folder ";

    private const string BranchWords = ", branch ";

    private static string Context(string sessionId, SessionTurn last)
    {
        var context = "Claude Code session " + sessionId;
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

    // Path.GetRelativePath compares as the file system does: ignoring case on Windows, not on Linux.
    private static bool IsUnder(string path, string folder)
    {
        var relative = Path.GetRelativePath(folder, path);
        return relative == "."
            || !(Path.IsPathRooted(relative)
                || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool True(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>One complete line: where it starts, its record's uuid, the turn it carries, or why it cannot be read.</summary>
    private sealed record SessionLine(long Start, string? Uuid, SessionTurn? Turn, string? Problem);

    /// <summary>The watermark's content: the byte offset after the last complete line, and the last uuid read.</summary>
    private sealed record Position(long Offset, string? Uuid)
    {
        // A watermark loom cannot read (one written by an older loom, say) reads the session from its start; the
        // content hash keeps the excerpts already stored from being stored again.
        public static Position? Parse(Watermark watermark)
        {
            try
            {
                return JsonSerializer.Deserialize<Position>(watermark.Value, WatermarkJson);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public Watermark ToWatermark() => new(JsonSerializer.Serialize(this, WatermarkJson));
    }
}

/// <summary>Where the session feed reads and what it leaves out.</summary>
/// <param name="ProjectsFolder">One of Claude Code's <c>projects</c> folders; configuration key <c>Sources:ClaudeCode:ProjectsFolders</c>.</param>
/// <param name="LoomOwnedFolders">
/// Folders that belong to loom (its data folder): a record whose working folder lies under one of them is never read,
/// so that loom does not read its own work back as the user's.
/// </param>
/// <param name="UserZone">The user's time zone, in which each turn's timestamp is written.</param>
public sealed record ClaudeCodeSessionOptions(string ProjectsFolder, IReadOnlyList<string> LoomOwnedFolders, TimeZoneInfo UserZone)
{
    /// <summary>The value of <c>CLAUDE_CONFIG_DIR</c>, Claude Code's own variable, read from the environment as it reads it; null when it is not set.</summary>
    public static string? ConfigDir => Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");

    /// <summary>The <c>projects</c> folder Claude Code uses on this machine, for this user.</summary>
    public static string OwnProjectsFolder() =>
        DefaultProjectsFolder(ConfigDir, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Claude Code's <c>projects</c> folder when the configuration does not name one: under <c>CLAUDE_CONFIG_DIR</c>
    /// when that variable is set, else under <c>.claude</c> in the user's home folder.
    /// </summary>
    /// <param name="claudeConfigDir">The value of <c>CLAUDE_CONFIG_DIR</c>, or null when it is not set.</param>
    /// <param name="home">The user's home folder.</param>
    public static string DefaultProjectsFolder(string? claudeConfigDir, string home) =>
        string.IsNullOrWhiteSpace(claudeConfigDir)
            ? Path.Combine(home, ".claude", "projects")
            : Path.Combine(claudeConfigDir, "projects");
}
