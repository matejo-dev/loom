using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Loom.Core.Answering;
using Loom.Core.Calendar;
using Loom.Core.Capturing;
using Loom.Core.Chats;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Images;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Core.Mentions;
using Loom.Core.Noise;
using Loom.Core.People;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Core.Storage;
using Loom.Core.Suggesting;
using Loom.Core.Watching;

namespace Loom.Core.Application;

/// <summary>
/// The application layer for one owner: the command set and the read model. Every surface
/// (MCP now, the panel and the tray later) is an adapter over it and holds no rule of its own.
/// Commands, queries and polls run one at a time: each public method waits for the one before to end,
/// so the core needs no other locking whatever surface calls it. The one exception is the LLM call of an
/// analysis, which runs outside that section while its excerpt is claimed.
/// </summary>
/// <remarks>
/// Naming is part of the contract: each public method <c>FooBarAsync</c> is exposed through MCP as the tool
/// <c>foo_bar</c>, unless it is listed as host-only in the MCP surface test.
/// </remarks>
public sealed class LoomApp : IDisposable
{
    private const string PastedTextContext = "Text pasted by the user";

    // The source and context of the text of a private item: one source per item, never polled.
    private const string PrivateItemSource = "private:";
    private const string PrivateItemContext = "Private item added by the user";

    // The provider's failure record and notices: a source record of its own, so that it fails and recovers as a
    // source does.
    private static readonly SourceKey ProviderSource = new("provider");

    private readonly IOwnerStore _store;
    private readonly IExtractOperation _extract;
    private readonly IReadOnlyList<ISourceFeed> _feeds;
    private readonly IReadOnlyList<IWorkTracker> _workTrackers;
    private readonly IMatchMentionsOperation? _matchMentions;

    // The feeds the daemon runs with switched off, whose records the polls mark so.
    private readonly IReadOnlyList<SourceKey> _switchedOff;

    // The user's calendar, or null for none.
    private readonly ICalendarSource? _calendar;

    // The Teams transcripts of the calendar's meetings, or null for none.
    private readonly ITranscriptSource? _transcripts;

    // The Fireflies transcripts of the calendar's meetings, the watch's second source, or null for none.
    private readonly ITranscriptSource? _fireflies;

    // The Answer recall operation over meeting memory, or null for none.
    private readonly IAnswerRecallOperation? _answerRecall;

    // The Rewrite question operation, which gives recall search terms, or null for none.
    private readonly IRewriteQuestionOperation? _rewriteQuestion;
    // The reader of transcript files, or null for none.
    private readonly ITranscriptFiles? _transcriptFiles;

    // The user's Teams chats, or null for none.
    private readonly IChatSource? _chats;
    private readonly TimeProvider _time;
    private readonly LoomSettings _settings;

    // The words of every feed and tracker registered, by the key of its own record, which a notice about the whole feed or
    // the tracker names: whoever mints a key supplies its words, so the core never spells one.
    private readonly IReadOnlyDictionary<SourceKey, string> _registeredWords;

    // The web pages the registered trackers and feeds write for what a card names.
    private readonly WebPages _pages;

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    // The excerpts whose LLM call is in progress. Added inside the one-at-a-time section, removed when the
    // analysis ends however it ends; in memory only, because one daemon serves the store.
    private readonly HashSet<ExcerptId> _claimed = [];
    private readonly Lock _claimedLock = new();

    // When the last poll since the application was opened ended.
    private DateTimeOffset? _lastPollAt;

    // The next start of day after each successful team key refresh in this daemon run.
    private readonly Dictionary<string, DateTimeOffset> _nextTeamKeysRead = new(StringComparer.Ordinal);

    // When the last read or probe of the calendar since the application was opened began, and whether it failed: with the
    // last read the store holds, they say when the next read is due. In memory, so that a daemon
    // started again reads at once.
    private DateTimeOffset? _lastCalendarAttempt;
    private bool _lastCalendarFailed;

    // The missing watches whose other source's check failed for another reason than the connector gone, made again at the
    // next polls until the meeting's end plus twice the grace period. Changed only
    // inside the one-at-a-time section; in memory, so that a daemon started again offers no other source for them.
    // NOTE: the checks of the other source, the first one included, live only in this poll and in this set, not in the
    // store. A restart or a cancellation between the poll that makes a watch missing and its check,
    // or the other connector found gone earlier in the same poll, leaves the answer `unknown` for good: no option and no
    // "has none" on that row. The structural fix derives "to check" from the store (missing, first
    // source, answer unknown, within the end plus twice the grace period); it changes the rule that a check answered
    // "not available" is not made again, so it is not made yet.
    private readonly HashSet<string> _checksAgain = new(StringComparer.Ordinal);

    // The user as the chats' connector knows them, asked once per daemon run and never stored.
    private ChatUser? _chatUser;

    private LoomApp(
        IOwnerStore store,
        IExtractOperation extract,
        IReadOnlyList<ISourceFeed> feeds,
        IReadOnlyList<IWorkTracker> workTrackers,
        IMatchMentionsOperation? matchMentions,
        IReadOnlyList<SourceKey> switchedOff,
        ICalendarSource? calendar,
        ITranscriptSource? transcripts,
        ITranscriptSource? fireflies,
        IAnswerRecallOperation? answerRecall,
        IRewriteQuestionOperation? rewriteQuestion,
        ITranscriptFiles? transcriptFiles,
        IChatSource? chats,
        TimeProvider time,
        LoomSettings settings)
    {
        _transcriptFiles = transcriptFiles;
        _chats = chats;
        _store = store;
        _extract = extract;
        _feeds = feeds;
        _workTrackers = workTrackers;
        _matchMentions = matchMentions;
        _switchedOff = switchedOff;
        _calendar = calendar;
        _transcripts = transcripts;
        _fireflies = fireflies;
        _answerRecall = answerRecall;
        _rewriteQuestion = rewriteQuestion;
        _time = time;
        _settings = settings;
        _registeredWords = feeds.Select(f => (Key: f.Name, Words: f.DisplayName))
            .Concat(workTrackers.Select(t => (Key: new SourceKey(t.Id), Words: t.DisplayName)))
            .Concat(calendar is null ? [] : [(Key: calendar.Name, Words: calendar.DisplayName)])
            .Concat(transcripts is null ? [] : [(Key: transcripts.Name, Words: transcripts.DisplayName)])
            .Concat(fireflies is null ? [] : [(Key: fireflies.Name, Words: fireflies.DisplayName)])
            .Concat(chats is null ? [] : [(Key: chats.Name, Words: chats.DisplayName)])
            .ToDictionary(r => r.Key, r => r.Words);
        _pages = new WebPages(feeds, workTrackers);

        if (workTrackers.OfType<ITeamKeys>().ToArray() is { Length: > 0 } teamTrackers)
        {
            using var tx = _store.Begin();
            foreach (var tracker in teamTrackers)
            {
                if (tx.TeamKeys.Get(tracker.Id) is { } held)
                {
                    tracker.UseTeamKeys(held.Keys);
                }
            }
        }
    }

    /// <summary>Opens the application for one owner. The owner cannot change afterwards.</summary>
    public static LoomApp Open(OwnerId owner, LoomPorts ports, LoomSettings settings)
    {
        return new LoomApp(
            ports.Store.ForOwner(owner), ports.Extract, ports.Feeds ?? [], ports.WorkTrackers ?? [], ports.MatchMentions, ports.SwitchedOff ?? [],
            ports.Calendar, ports.Transcripts, ports.Fireflies, ports.AnswerRecall, ports.RewriteQuestion, ports.TranscriptFiles, ports.Chats, ports.Time,
            settings);
    }

    // ---- Commands ----

    /// <summary>
    /// Hands loom a text pasted by the user and analyses it at once. The same text pasted again is
    /// not analysed again: the result says it was already seen.
    /// </summary>
    public async Task<IntakeResult> AddSourceTextAsync(string text, CancellationToken cancellationToken)
    {
        var (seenBefore, toAnalyse) = await OneAtATime(() =>
        {
            // Line endings become LF and outer whitespace is trimmed, so that the same text pasted twice is one excerpt.
            var normalised = text.ReplaceLineEndings("\n").Trim();
            if (normalised.Length == 0)
            {
                throw new LoomCommandException("The text is empty; there is nothing to analyse.");
            }

            var hash = ContentHash(normalised);
            var source = new SourceKey("pasted:" + hash);
            var now = _time.GetUtcNow();

            Excerpt excerpt;
            using (var tx = _store.Begin())
            {
                // Seen before, or being analysed right now: either way it is not analysed again.
                if (tx.Excerpts.Find(source, hash) is { } seen)
                {
                    return (Result(seen, suggestions: 0, alreadySeen: true), (Excerpt?)null);
                }

                // The timestamp is the user's wall clock, so that "by Friday" is read in the user's week.
                excerpt = new Excerpt(
                    ExcerptId.New(), source, SourceKind.PastedText, _settings.InUserZone(now), PastedTextContext,
                    normalised, hash, ExcerptStatus.Pending, null, now, null);
                tx.Excerpts.Insert(excerpt);
                tx.Commit();
            }

            // A new id: nothing else can have claimed it.
            _ = TryClaim(excerpt.Id);
            return ((IntakeResult?)null, excerpt);
        }, cancellationToken);

        return toAnalyse is null ? seenBefore! : await AnalyseClaimedAsync(toAnalyse, poll: null, cancellationToken);
    }

    /// <summary>
    /// Hands loom the transcript of a meeting: WebVTT with voice tags or
    /// plain lines <c>Name: text</c>, with the meeting's subject and start, never guessed, and its end and attendees when
    /// known. The meeting goes to meeting memory as passages, and its text to the extraction at once: the user's steps become
    /// one candidate, other people's commitments are kept as context, and the decisions whose quote is found are kept with
    /// it. A meeting loom already holds is refused with its id.
    /// </summary>
    public Task<TranscriptIntake> AddTranscriptAsync(
        string text,
        string subject,
        DateTimeOffset start,
        DateTimeOffset? end,
        IReadOnlyList<string>? attendees,
        CancellationToken cancellationToken) =>
        AddTranscriptAsync(text, subject, start, end, attendees, eventId: null, cancellationToken);

    /// <summary>
    /// Hands loom the transcript of a meeting as <see cref="AddTranscriptAsync(string, string, DateTimeOffset, DateTimeOffset?, IReadOnlyList{string}?, CancellationToken)"/>
    /// does, linked to the calendar event <paramref name="eventId"/> of a transcript watch:
    /// the meeting keeps the event's id and the watch stops as pasted. An event loom does not watch is refused,
    /// and so is the event of a meeting loom already holds, with that meeting's id, whatever the subject and start.
    /// </summary>
    public Task<TranscriptIntake> AddTranscriptAsync(
        string text,
        string subject,
        DateTimeOffset start,
        DateTimeOffset? end,
        IReadOnlyList<string>? attendees,
        string? eventId,
        CancellationToken cancellationToken) =>
        AddTranscriptAsync(text, subject, start, end, attendees, eventId, fileName: null, cancellationToken);

    // A transcript's text given by hand (fileName null, origin pasted) or read from a file (origin file): the same path, the
    // same refusals, only the words of "no speaker turn" naming the file.
    private async Task<TranscriptIntake> AddTranscriptAsync(
        string text,
        string subject,
        DateTimeOffset start,
        DateTimeOffset? end,
        IReadOnlyList<string>? attendees,
        string? eventId,
        string? fileName,
        CancellationToken cancellationToken)
    {
        var (meeting, passages, excerpt) = await OneAtATime(() =>
        {
            var named = (subject ?? string.Empty).Trim();
            if (named.Length == 0)
            {
                throw new LoomCommandException("A transcript needs its meeting's subject, which loom never guesses.");
            }

            var passages = TranscriptPassages.Read(text ?? string.Empty);
            if (passages.Count == 0)
            {
                throw new LoomCommandException(fileName is null
                    ? "The transcript holds no one speaking: loom reads WebVTT cues with voice tags or lines \"Name: text\"."
                    : NoSpeakerTurns(fileName));
            }

            using var tx = _store.Begin();
            var watch = eventId is null ? null : WatchToPaste(tx, eventId);
            var now = _time.GetUtcNow();
            var meeting = new Meeting(
                MeetingId.New(), named, start, end, [.. (attendees ?? []).Select(a => a.Trim()).Where(a => a.Length > 0)],
                fileName is null ? MeetingOrigin.Pasted : MeetingOrigin.File, eventId, now);
            var excerpt = AddMeeting(tx, meeting, passages, now)
                ?? throw new LoomCommandException(AlreadyHeld(HeldMeeting(tx, meeting)!));
            if (watch is not null)
            {
                tx.TranscriptWatches.Update(TranscriptWatches.Closed(watch, TranscriptWatchState.Pasted, now, meeting.Id));
            }

            tx.Commit();

            // A new id: nothing else can have claimed it.
            _ = TryClaim(excerpt.Id);
            return (meeting, passages.Count, excerpt);
        }, cancellationToken);

        var analysed = await AnalyseClaimedAsync(excerpt, poll: null, cancellationToken);

        // The counts as the store holds them once the answer is recorded: the analysis kept the decisions found.
        return await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var (decisions, dropped) = DecisionCounts(tx, meeting.Id);
            return new TranscriptIntake(meeting.Id, passages, analysed.Excerpt, analysed.Status, analysed.Candidate, decisions, dropped);
        }, CancellationToken.None);
    }

    /// <summary>
    /// Hands loom a transcript file the user has on this PC: a <c>.vtt</c>,
    /// <c>.docx</c> or <c>.pdf</c> of at most 10 MB, read into its text and then given exactly as
    /// <see cref="AddTranscriptAsync(string, string, DateTimeOffset, DateTimeOffset?, IReadOnlyList{string}?, string?, CancellationToken)"/>
    /// gives a pasted one, with origin <see cref="MeetingOrigin.File"/>. The subject and the start are the caller's, never read
    /// from the file. A file loom cannot read, or whose text holds no speaker turn, is refused with the reason and
    /// nothing is kept; the file itself is never copied.
    /// </summary>
    public async Task<TranscriptIntake> AddTranscriptFileAsync(
        string path,
        string subject,
        DateTimeOffset start,
        DateTimeOffset? end,
        IReadOnlyList<string>? attendees,
        string? eventId,
        CancellationToken cancellationToken)
    {
        var file = Readable(await Files().OpenAsync(path ?? string.Empty, cancellationToken).ConfigureAwait(false));
        return await AddTranscriptAsync(file.Text, subject, start, end, attendees, eventId, file.Name, cancellationToken);
    }

    /// <summary>
    /// Hands loom a transcript file the panel uploaded, its name and content, as
    /// <see cref="AddTranscriptFileAsync(string, string, DateTimeOffset, DateTimeOffset?, IReadOnlyList{string}?, string?, CancellationToken)"/>
    /// does with a path: with "Give a file", the event of the missing transcript it answers.
    /// </summary>
    public async Task<TranscriptIntake> AddTranscriptFileAsync(
        string fileName,
        Stream content,
        string subject,
        DateTimeOffset start,
        DateTimeOffset? end,
        IReadOnlyList<string>? attendees,
        string? eventId,
        CancellationToken cancellationToken)
    {
        var file = Readable(await Files().ReadAsync(fileName ?? string.Empty, content, cancellationToken).ConfigureAwait(false));
        return await AddTranscriptAsync(file.Text, subject, start, end, attendees, eventId, file.Name, cancellationToken);
    }

    /// <summary>
    /// Reads a transcript file the panel uploaded and proposes its subject, start and attendees, with how many passages it reads:
    /// nothing is kept and nothing is sent to the extraction. Refused as
    /// <see cref="AddTranscriptFileAsync(string, Stream, string, DateTimeOffset, DateTimeOffset?, IReadOnlyList{string}?, string?, CancellationToken)"/>
    /// refuses the same file.
    /// </summary>
    public async Task<TranscriptFileProposal> PreviewTranscriptFileAsync(string fileName, Stream content, CancellationToken cancellationToken)
    {
        var file = Readable(await Files().ReadAsync(fileName ?? string.Empty, content, cancellationToken).ConfigureAwait(false));
        var passages = TranscriptPassages.Read(file.Text);
        return passages.Count == 0
            ? throw new LoomCommandException(NoSpeakerTurns(file.Name))
            : TranscriptFileProposals.Of(file, passages, _settings.TimeZone);
    }

    // The reader of transcript files, or a refusal when none is configured.
    private ITranscriptFiles Files() =>
        _transcriptFiles ?? throw new LoomCommandException("loom has no reader of transcript files configured.");

    // The file read, or the reader's refusal as the command's.
    private static TranscriptFileText Readable(TranscriptFileRead read) =>
        read.File ?? throw new LoomCommandException(read.Refusal ?? "The file cannot be opened.");

    // A text in no transcript shape.
    private static string NoSpeakerTurns(string fileName) =>
        $"The file {fileName} holds no transcript: no speaker turns found. loom reads WebVTT cues with voice tags, lines \"Name: text\" "
        + "or a Teams transcript's \"Name   0:03\" lines; meeting notes or minutes go through add_source_text.";

    /// <summary>
    /// The meetings of meeting memory, latest start first, and the transcript watches still
    /// waiting or missing, latest start first, their times in the user's zone.
    /// </summary>
    public Task<MeetingList> ListMeetingsAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return new MeetingList(
                [.. tx.Meetings.List().Select(m => Summary(tx, m))],
                [
                    .. tx.TranscriptWatches.List()
                        .Where(w => w.State is TranscriptWatchState.Waiting or TranscriptWatchState.Missing)
                        .Select(WatchSummary),
                ]);
        }, cancellationToken);

    /// <summary>
    /// Answers "Skip" for a missing transcript: the watch of the calendar
    /// event <paramref name="eventId"/> stops and is never read again. Refused for an event whose watch is not missing.
    /// </summary>
    public Task<TranscriptWatchSummary> SkipTranscriptAsync(string eventId, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var watch = tx.TranscriptWatches.Get(eventId ?? string.Empty) ?? throw new LoomCommandException(NotWatched(eventId));
            if (watch.State != TranscriptWatchState.Missing)
            {
                throw new LoomCommandException(
                    $"The transcript of \"{watch.Subject}\" is not missing ({WatchWords(watch)}), so there is nothing to skip.");
            }

            var skipped = TranscriptWatches.Closed(watch, TranscriptWatchState.Skipped, _time.GetUtcNow());
            tx.TranscriptWatches.Update(skipped);
            tx.Commit();
            return WatchSummary(skipped);
        }, cancellationToken);

    /// <summary>
    /// Answers "Skip" at once for the missing transcripts of <paramref name="eventIds"/>, the events of the rows the panel's
    /// "Dismiss all" shows: each of their watches still missing stops, as <see cref="SkipTranscriptAsync"/> stops one, in one
    /// transaction. An event whose watch is no longer missing, or that loom does not watch, is passed over with no refusal:
    /// it was answered elsewhere meanwhile, and a transcript gone missing since the page read its rows is not among them.
    /// Returns the watches skipped.
    /// </summary>
    public Task<IReadOnlyList<TranscriptWatchSummary>> SkipMissingTranscriptsAsync(IReadOnlyList<string> eventIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        return OneAtATime<IReadOnlyList<TranscriptWatchSummary>>(() =>
        {
            using var tx = _store.Begin();
            var missing = eventIds
                .Distinct(StringComparer.Ordinal)
                .Select(tx.TranscriptWatches.Get)
                .OfType<TranscriptWatch>()
                .Where(w => w.State == TranscriptWatchState.Missing);
            var skipped = SkipWatches(tx, missing, _time.GetUtcNow());
            tx.Commit();
            return skipped;
        }, cancellationToken);
    }

    // The watches given, skipped at now as "Skip" skips one, in the caller's transaction: by the user's "Dismiss all" or by
    // the poll once Transcripts:MissingDaysKept days have passed.
    private List<TranscriptWatchSummary> SkipWatches(IStoreTransaction tx, IEnumerable<TranscriptWatch> watches, DateTimeOffset now)
    {
        List<TranscriptWatchSummary> skipped = [];
        foreach (var watch in watches.ToList())
        {
            var closed = TranscriptWatches.Closed(watch, TranscriptWatchState.Skipped, now);
            tx.TranscriptWatches.Update(closed);
            skipped.Add(WatchSummary(closed));
        }

        return skipped;
    }

    /// <summary>
    /// Answers "Take it from Fireflies" (or "from Teams") for a missing transcript: the watch of the calendar event <paramref name="eventId"/> moves to the source it has not tried, which gets one
    /// look at the next poll. Refused, with nothing changed, for an event loom does not watch, a watch
    /// that is not missing or already moved, an other source that did not answer that it holds the meeting, and an other
    /// source not registered or whose connector is gone.
    /// </summary>
    public Task<TranscriptWatchSummary> FetchTranscriptAsync(string eventId, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var watch = tx.TranscriptWatches.Get(eventId ?? string.Empty) ?? throw new LoomCommandException(NotWatched(eventId));
            if (watch.State != TranscriptWatchState.Missing)
            {
                throw new LoomCommandException(
                    $"The transcript of \"{watch.Subject}\" is not missing ({WatchWords(watch)}), so there is nothing to fetch.");
            }

            if (TranscriptWatches.Untried(watch) is not { } other)
            {
                throw new LoomCommandException(
                    $"The transcript of \"{watch.Subject}\" was already looked for in both Teams and Fireflies; paste it, give its file or skip it.");
            }

            var words = SourceWords(other);
            var refusal = TranscriptSource(other) is not { } source ? $"loom reads no {words} transcripts here"
                : (OnCalendarsConnector(other) ? _calendar is not { } calendar || ConnectorGone(tx, calendar.Name) : ConnectorGone(tx, source.Name))
                    ? $"the {words} connector is not available now"
                : watch.OtherAnswer == OtherSourceAnswer.None ? $"{words} does not hold this meeting"
                : watch.OtherAnswer == OtherSourceAnswer.Unknown ? $"{words} has not said that it holds this meeting"
                : null;
            if (refusal is not null)
            {
                throw new LoomCommandException(
                    $"The transcript of \"{watch.Subject}\" cannot be taken from {words}: {refusal}. Paste it, give its file or skip it.");
            }

            var moved = TranscriptWatches.Moved(watch, _time.GetUtcNow());
            tx.TranscriptWatches.Update(moved);
            tx.Commit();
            return WatchSummary(moved);
        }, cancellationToken);

    private static string SourceWords(TranscriptService service) => service == TranscriptService.Fireflies ? "Fireflies" : "Teams";

    /// <summary>
    /// One meeting with its decisions and their quotes, the commitments of others and the candidate or plan made from it;
    /// null when loom holds no such meeting.
    /// </summary>
    public Task<MeetingDetail?> GetMeetingAsync(MeetingId meeting, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            if (tx.Meetings.Get(meeting) is not { } found)
            {
                return null;
            }

            // Other people's commitments are read from the answers, so they are there also when no candidate was made.
            var excerpts = tx.Excerpts.From(MeetingSource.Of(meeting));
            var answers = excerpts.SelectMany(e => tx.Analyses.Of(e.Id)).Select(a => a.Result).ToList();
            var (_, dropped) = DecisionCounts(tx, meeting);
            return new MeetingDetail(
                found,
                tx.Meetings.PassageCount(meeting),
                tx.Meetings.Decisions(meeting),
                dropped,
                [.. answers.SelectMany(a => a.CommitmentsByOthers)],
                excerpts.Select(e => e.Candidate).LastOrDefault(c => c is not null));
        }, cancellationToken);

    /// <summary>
    /// Searches meeting memory for <paramref name="query"/> by code, with no LLM call: the terms of the query (<see cref="MeetingSearch.Terms"/>), the <see cref="MeetingSearch.Best"/> passages
    /// that hold them, best first by <c>bm25</c>, each with the passage before and after it as context, grouped by meeting,
    /// the meetings latest start first and a meeting's passages by number, with the decisions of the meetings found. A query
    /// with no term finds nothing. The owner's words one edit from a term of at least 4 characters are searched too, their
    /// passages taking only the places the terms' passages leave free, and listed under <see cref="MeetingSearchResult.Variants"/>.
    /// </summary>
    public async Task<MeetingSearchResult> SearchMeetingsAsync(string query, CancellationToken cancellationToken) =>
        (await SearchAsync(query, cancellationToken)).Result;

    /// <summary>
    /// Answers a question about past meetings: the Rewrite question operation first gives search terms for the question; the search of
    /// <see cref="SearchMeetingsAsync"/> then runs on the question's own terms and the rewrite's that the question's do not
    /// already hold, each once, OR'ed (<see cref="MeetingRecall.Union"/>); then the Answer recall operation reads the question
    /// as asked over what the search found. When the search finds nothing, not covered, with no recall call; when the recall
    /// operation fails, the failure and the passages found. The answer says what the rewrite gave, its terms or its failure: a
    /// rewrite that fails leaves the search on the question's own terms and is never a reason to refuse the recall. A blank
    /// question asks neither operation. Every call is recorded, as <see cref="LlmOperation.RewriteQuestion"/> or
    /// <see cref="LlmOperation.AnswerRecall"/>, serving no excerpt.
    /// </summary>
    /// <remarks>
    /// The operations' calls run outside the one-at-a-time section, as the match's do, and their calls are recorded inside it
    /// even if the caller cancels while waiting for the section: the answer is paid for. A recall or a rewrite that ends
    /// unavailable is not counted as a failure of the provider, as the user's own retry of the mentions is not: the
    /// user asked and sees the failure.
    /// </remarks>
    public async Task<RecallAnswer> RecallAsync(string question, CancellationToken cancellationToken)
    {
        question ??= string.Empty;
        if (string.IsNullOrWhiteSpace(question))
        {
            // Nothing to rewrite nor to find: not covered, with no call of either operation.
            return new RecallAnswer(ExtractionStatus.Ok, false, [], new MeetingSearchResult([], []), null);
        }

        // Only the question's own terms are varied; the rewrite's are already a model's spellings.
        var own = MeetingSearch.Terms(question);
        var (terms, rewrite) = MeetingRecall.Union(own, await RewriteAsync(question, cancellationToken));
        var search = await SearchAsync(terms, own, cancellationToken);
        if (search.Meetings.Count == 0)
        {
            // "No meeting covers this" is decided by code when nothing is found: no recall call.
            return new RecallAnswer(ExtractionStatus.Ok, false, [], search.Result, null, rewrite);
        }

        if (_answerRecall is null)
        {
            return new RecallAnswer(ExtractionStatus.Unavailable, null, [], search.Result, "No recall operation is configured.", rewrite);
        }

        var (request, sent) = MeetingRecall.Request(question, search.Meetings);
        var outcome = await _answerRecall.AnswerAsync(request, cancellationToken);
        await OneAtATime(() => RecordCalls(LlmOperation.AnswerRecall, outcome.Calls), CancellationToken.None);
        if (outcome.Status != ExtractionStatus.Ok)
        {
            return new RecallAnswer(outcome.Status, null, [], search.Result, outcome.Detail, rewrite);
        }

        return MeetingRecall.Findings(outcome.Findings ?? [], sent) is { } findings
            ? new RecallAnswer(ExtractionStatus.Ok, outcome.Covered ?? findings.Count > 0, findings, search.Result, null, rewrite)
            : new RecallAnswer(ExtractionStatus.Malformed, null, [], search.Result, "a finding names a passage that was not sent", rewrite);
    }

    private Task<MeetingSearchRead> SearchAsync(string question, CancellationToken cancellationToken)
    {
        var terms = MeetingSearch.Terms(question ?? string.Empty);
        return SearchAsync(terms, terms, cancellationToken);
    }

    // The search of the terms, the words one edit from a term of varied searched too.
    private Task<MeetingSearchRead> SearchAsync(
        IReadOnlyList<string> terms, IReadOnlyList<string> varied, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return MeetingSearch.Find(tx.Meetings, terms, varied);
        }, cancellationToken);

    // The rewrite of a question, its calls recorded; null when no operation is configured.
    private async Task<RewriteOutcome?> RewriteAsync(string question, CancellationToken cancellationToken)
    {
        if (_rewriteQuestion is null)
        {
            return null;
        }

        var outcome = await _rewriteQuestion.RewriteAsync(new RewriteRequest(question, MeetingSearch.Languages), cancellationToken);
        await OneAtATime(() => RecordCalls(LlmOperation.RewriteQuestion, outcome.Calls), CancellationToken.None);
        return outcome;
    }

    // Every call of an operation that serves no excerpt.
    private bool RecordCalls(LlmOperation operation, IReadOnlyList<ProviderCall> calls)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        foreach (var call in calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, operation, call));
        }

        tx.Commit();
        return true;
    }

    // Captures, bindings, and poll reads serve no excerpt.
    private Task RecordTrackerCallsAsync(IReadOnlyList<ProviderCall> calls) => calls.Count == 0
        ? Task.CompletedTask
        : OneAtATime(() => RecordCalls(LlmOperation.ReadLinear, calls), CancellationToken.None);

    /// <summary>
    /// Deletes a meeting with its passages and decisions; a plan already made from it
    /// stays. Refused when loom holds no such meeting.
    /// </summary>
    /// <remarks>
    /// The excerpt the extraction read stays, so that the counts and the noise log stay whole, but its text goes with the
    /// meeting. An excerpt not analysed yet is marked not analysed, with the reason, so
    /// that no poll sends its emptied text; one being analysed refuses the delete until its answer is recorded.
    /// </remarks>
    public Task<MeetingSummary> DeleteMeetingAsync(MeetingId meeting, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var found = tx.Meetings.Get(meeting) ?? throw new LoomCommandException($"There is no meeting {meeting}.");
            var excerpts = tx.Excerpts.From(MeetingSource.Of(meeting));
            if (excerpts.Any(e => IsClaimed(e.Id)))
            {
                throw new LoomCommandException($"Meeting {meeting} is being analysed; delete it once its analysis ends.");
            }

            var summary = Summary(tx, found);
            tx.Meetings.Delete(meeting);
            foreach (var excerpt in excerpts)
            {
                tx.Excerpts.Update(excerpt.Status == ExcerptStatus.Analysed
                    ? excerpt with { Text = string.Empty }
                    : excerpt with { Text = string.Empty, Status = ExcerptStatus.NotAnalysed, Detail = MeetingDeleted });
            }

            tx.Commit();
            return summary;
        }, cancellationToken);

    /// <summary>Analyses again an excerpt whose analysis failed.</summary>
    public async Task<IntakeResult> RetryExcerptAsync(ExcerptId excerpt, CancellationToken cancellationToken)
    {
        var toAnalyse = await OneAtATime(() =>
        {
            Excerpt found;
            using (var tx = _store.Begin())
            {
                found = tx.Excerpts.Get(excerpt)
                    ?? throw new LoomCommandException($"There is no excerpt {excerpt}.");
            }

            if (found.Status == ExcerptStatus.Analysed)
            {
                throw new LoomCommandException($"Excerpt {excerpt} is already analysed; there is nothing to retry.");
            }

            // Only a deleted meeting empties an excerpt's text.
            if (found.Text.Length == 0)
            {
                throw new LoomCommandException($"Excerpt {excerpt} has no text left to analyse: {found.Detail ?? MeetingDeleted}.");
            }

            if (!TryClaim(found.Id))
            {
                throw new LoomCommandException($"Excerpt {excerpt} is being analysed; its result comes when that analysis ends.");
            }

            return found;
        }, cancellationToken);

        return await AnalyseClaimedAsync(toAnalyse, poll: null, cancellationToken);
    }

    /// <summary>
    /// Confirms a candidate, after applying <paramref name="edit"/> when one is given. Without edits this is
    /// the one click.
    /// </summary>
    public Task<Plan> ConfirmCandidateAsync(PlanId plan, CandidateEdit? edit, CancellationToken cancellationToken) =>
        ConfirmCandidateAsync(plan, edit, alreadyDone: false, note: null, cancellationToken);

    /// <summary>
    /// Confirms a candidate, after applying <paramref name="edit"/> when one is given. With
    /// <paramref name="alreadyDone"/>, the user fulfilled the commitment after its source was written and before
    /// answering: the plan is confirmed with every step done, and its confirmation carries the reason
    /// already done. That is a correct extraction reached late, counted apart from a rejection as already done, which
    /// is for a source that itself reports the work as finished. A <paramref name="note"/> is kept with any
    /// confirmation. A plan confirmed in shadow mode is confirmed again the same way, which clears its mark.
    /// Once confirmed, the plan's steps go live: those due now are asked about in one decision
    /// already deferred, and each "I will tell you" condition in an "it happened?" decision.
    /// </summary>
    public async Task<Plan> ConfirmCandidateAsync(
        PlanId plan, CandidateEdit? edit, bool alreadyDone, string? note, CancellationToken cancellationToken)
    {
        // A binding to a PR or work item the plan has not resolved is looked up first, outside the one-at-a-time section;
        // one that cannot be fails the command here, before anything is changed.
        var targets = await BindingTargetsAsync(tx => tx.Plans.Get(plan), edit?.Bindings ?? [], cancellationToken);
        return await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var confirmed = Confirm(tx, plan, edit, targets, alreadyDone, note);
            tx.Commit();
            return confirmed;
        }, cancellationToken);
    }

    // A confirmation in the transaction given (see ConfirmCandidateAsync), so that a card's answer records it.
    private Plan Confirm(IStoreTransaction tx, PlanId plan, CandidateEdit? edit, BindingTargets targets, bool alreadyDone, string? note)
    {
        var found = tx.Plans.Get(plan);
        var again = found is { Status: PlanStatus.Confirmed, ConfirmedInShadowMode: true };
        var candidate = again ? found! : Candidate(tx, plan);
        var now = _time.GetUtcNow();

        // Confirming with edits is one transition: the plan is confirmed and marked as edited. Confirming as already
        // done is the same transition: the steps left after the edits, but those dropped, are done, and the event says
        // why. A plan confirmed again keeps the edited mark of its first confirmation, which the noise counts read.
        var edited = CandidateEditing.IsEmpty(edit) ? candidate : CandidateEditing.Apply(candidate, edit!, targets);
        var confirmed = edited with
        {
            Status = PlanStatus.Confirmed,
            ConfirmedInShadowMode = false,
            Edited = again ? candidate.Edited : edited.Edited,
            Steps = alreadyDone
                ? [.. edited.Steps.Select(s => s.State == StepState.Dropped ? s : s with { State = StepState.Done })]
                : edited.Steps,
        };

        var reason = alreadyDone ? RejectionReason.AlreadyDone : (RejectionReason?)null;
        var answer = new PlanEvent(plan, now, again ? PlanEventKind.Reconfirmed : PlanEventKind.Confirmed, reason, note);

        // Steps removed while confirming a shadow plan again are dropped, a transition of its history.
        PlanEvent[] droppedNow =
        [
            .. edited.Steps
                .Where(s => s.State == StepState.Dropped && candidate.Steps.Single(c => c.Id == s.Id).State != StepState.Dropped)
                .Select(s => new PlanEvent(plan, now, PlanEventKind.StepDropped, null, null, s.Id)),
        ];
        var settled = DueSteps.Settle(confirmed, tx.Decisions.Of(plan), now, Occasion.Confirmation, _settings.PollInterval);
        Save(tx, candidate, settled, [answer, .. droppedNow]);
        return settled.Plan;
    }

    /// <summary>Changes a candidate's steps; it stays a candidate.</summary>
    public async Task<Plan> EditCandidateAsync(PlanId plan, CandidateEdit edit, CancellationToken cancellationToken)
    {
        var targets = await BindingTargetsAsync(tx => tx.Plans.Get(plan), edit.Bindings ?? [], cancellationToken);
        return await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var candidate = Candidate(tx, plan);
            if (CandidateEditing.IsEmpty(edit))
            {
                return candidate;
            }

            var edited = CandidateEditing.Apply(candidate, edit, targets);
            tx.Plans.Update(edited, new PlanEvent(plan, _time.GetUtcNow(), PlanEventKind.Edited, null, null));
            tx.Commit();
            return edited;
        }, cancellationToken);
    }

    // ---- Steps of confirmed plans ----

    /// <summary>
    /// Changes a pending or due step of a confirmed plan: its description, its due time (which replaces its
    /// triggers but its wait on other steps, as for a candidate) and its recurrence, which only the user sets.
    /// </summary>
    public Task<Plan> EditStepAsync(StepId step, StepEdit edit, CancellationToken cancellationToken) =>
        StepCommand(step, PlanEventKind.StepEdited, s => StepEditing.Edit(s, edit, _time.GetUtcNow()), cancellationToken);

    /// <summary>
    /// Drops a pending or due step of a confirmed plan: it is never proposed again. A step waiting
    /// on it waits instead on what the dropped step still waited on, as when a step is removed from a candidate.
    /// </summary>
    public Task<Plan> DropStepAsync(StepId step, CancellationToken cancellationToken) =>
        StepCommand(step, PlanEventKind.StepDropped, s => StepEditing.End(s, StepState.Dropped), cancellationToken);

    /// <summary>
    /// The capture box's "Undo": drops the step the box just saved, as <see cref="DropStepAsync"/> does,
    /// and, when the line acted on a suggestion, puts that suggestion back open in the same transaction.
    /// Not an answer: it is never listed among the answered.
    /// </summary>
    /// <remarks>
    /// The acted suggestion's noise event stays: the noise log is append-only, and nothing in it logs a capture undone.
    /// </remarks>
    public Task<Plan> UndoCaptureAsync(StepId step, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var plan = StepChange(tx, step, PlanEventKind.StepDropped, s => StepEditing.End(s, StepState.Dropped));
            foreach (var acted in tx.Suggestions.List().Where(s => s.State == SuggestionState.Acted && s.Plan == plan.Id))
            {
                tx.Suggestions.Update(acted with { State = SuggestionState.Open, AnsweredAt = null, Plan = null });
            }

            tx.Commit();
            return plan;
        }, cancellationToken);

    /// <summary>
    /// Marks a step of a confirmed plan done. Every trigger waiting on it latches in the same command, so a
    /// step waiting on it is due as if its trigger had fired.
    /// </summary>
    public Task<Plan> MarkStepDoneAsync(StepId step, CancellationToken cancellationToken) =>
        StepCommand(step, PlanEventKind.StepDone, s => StepEditing.End(s, StepState.Done), cancellationToken);

    /// <summary>
    /// Binds a condition of a step, or the triggers its text names: to a date, a
    /// PR completed, a work item reaching a state, mentions of the user, several of them, or "I will tell
    /// you". The step keeps the condition's text. A PR or work item the plan has not resolved is looked up first, outside the one-at-a-time section; not found or
    /// could not ask, the command fails with the reason and changes nothing.
    /// </summary>
    public async Task<Plan> BindConditionAsync(ConditionBinding binding, CancellationToken cancellationToken)
    {
        var targets = await BindingTargetsAsync(tx => tx.Plans.OfStep(binding.Step), [binding], cancellationToken);
        return await StepCommand(binding.Step, PlanEventKind.ConditionBound, s => StepEditing.Bind(s, binding, targets), cancellationToken);
    }

    // ---- Private items ----

    /// <summary>
    /// Adds a private item: a confirmed plan of one <c>remind</c> step flagged private, whose description is
    /// the user's <paramref name="text"/>, due at <paramref name="dueAt"/> when one is given and at once otherwise. It
    /// reminds like any step. No extraction is called. An empty text is refused and nothing is changed.
    /// </summary>
    public Task<Plan> AddPrivateItemAsync(string text, DateTimeOffset? dueAt, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            var normalised = text.ReplaceLineEndings("\n").Trim();
            if (normalised.Length == 0)
            {
                throw new LoomCommandException("The text is empty; there is nothing to remind of. Nothing was added.");
            }

            return AddPrivate(
                normalised,
                new Step(StepId.New(), StepAction.Remind, normalised, [], dueAt is { } due ? [new TimeTrigger(due)] : [], StepState.Pending));
        }, cancellationToken);

    // ---- Writing something down in one line ----

    /// <summary>
    /// What saving <paramref name="text"/> would make, in words, before it is saved:
    /// the line's reading with <paramref name="quick"/> or "No reminder" applied, its PRs and work items looked up through the
    /// work trackers as references are, their links, and the quick times. Nothing is written, presented or
    /// counted.
    /// </summary>
    /// <exception cref="LoomCommandException">
    /// The text is empty, the quick time is not offered now, or "No reminder" is asked for a line that says when.
    /// </exception>
    public Task<CapturePreview> PreviewCaptureAsync(string text, QuickTime? quick, bool noReminder, CancellationToken cancellationToken) =>
        PreviewCaptureAsync(text, quick, noReminder, meeting: null, cancellationToken);

    /// <summary>
    /// Writes down <paramref name="text"/> as the preview read it: a private item
    /// of one <c>remind</c> step whose description is the line as typed, with the triggers the line names, or the quick
    /// time picked; with no date and no trigger, due at once, refused, or kept on the list with no reminder, as
    /// <see cref="LoomSettings.NoDate"/> says, or on the list when <paramref name="noReminder"/>. No extraction is called.
    /// </summary>
    /// <exception cref="LoomCommandException">
    /// As for the preview, and a line with no date and no trigger under <see cref="NoDate.Ask"/> with neither a quick time
    /// nor "No reminder". Nothing is saved.
    /// </exception>
    public Task<Captured> CaptureAsync(string text, QuickTime? quick, bool noReminder, CancellationToken cancellationToken) =>
        CaptureAsync(text, quick, noReminder, image: null, cancellationToken);

    /// <summary>
    /// Writes down <paramref name="text"/> as <see cref="CaptureAsync(string, QuickTime?, bool, CancellationToken)"/> does,
    /// with the image the user pasted into the box, if any: recognised as a PNG or a JPEG
    /// by its first bytes, kept as received in its file, written before the plan's transaction and removed if that
    /// transaction fails, so that the line and its image are saved together or not at all. The image is read by no model.
    /// </summary>
    /// <exception cref="LoomCommandException">
    /// As for a line alone (an empty line first, with or without an image), and an image that is neither a PNG nor a JPEG or
    /// is larger than 10 MB. Nothing is saved.
    /// </exception>
    public Task<Captured> CaptureAsync(string text, QuickTime? quick, bool noReminder, byte[]? image, CancellationToken cancellationToken) =>
        CaptureAsync(text, quick, noReminder, image, meeting: null, cancellationToken);

    /// <summary>
    /// What saving <paramref name="text"/> would make, as <see cref="PreviewCaptureAsync(string, QuickTime?, bool, CancellationToken)"/>
    /// says it, with the meeting the user picked with Tab: for a line that waits on
    /// a meeting with someone, the meetings with that person among the events of today already read, best guess first, and
    /// the one bound, <paramref name="meeting"/> or the best guess. No calendar is read: the preview stays instant.
    /// </summary>
    /// <exception cref="LoomCommandException">As for a line alone, and a meeting that is not one loom found for the line.</exception>
    public async Task<CapturePreview> PreviewCaptureAsync(string text, QuickTime? quick, bool noReminder, string? meeting, CancellationToken cancellationToken)
    {
        var deferred = new HashSet<string>(StringComparer.Ordinal);
        var (reading, step, found, people) = await CaptureStepAsync(text, quick, noReminder, meeting, deferred, cancellationToken);
        return Capture.Preview(reading, step, _settings, _pages, people, found, deferred);
    }

    /// <summary>
    /// Writes down <paramref name="text"/> as <see cref="CaptureAsync(string, QuickTime?, bool, byte[], CancellationToken)"/> does,
    /// with the meeting the user picked with Tab: a line that waits on a meeting
    /// with someone found among the events of today already read waits on its end, <paramref name="meeting"/> or the best
    /// guess, and the answer offers to remember a name that is no alias yet; with none found it keeps its condition, and the
    /// next poll reads the calendar for that person.
    /// </summary>
    /// <exception cref="LoomCommandException">As for a line alone, and a meeting that is not one loom found for the line.</exception>
    public Task<Captured> CaptureAsync(string text, QuickTime? quick, bool noReminder, byte[]? image, string? meeting, CancellationToken cancellationToken) =>
        CaptureAsync(text, quick, noReminder, image, meeting, suggestion: null, cancellationToken);

    /// <summary>
    /// Writes down <paramref name="text"/> as <see cref="CaptureAsync(string, QuickTime?, bool, byte[], string, CancellationToken)"/>
    /// does, acting on <paramref name="suggestion"/> when one is given: saved, in the
    /// same transaction as the step, the suggestion becomes acted on, pointing to the plan of the private item made.
    /// </summary>
    /// <exception cref="LoomCommandException">
    /// As for a line alone, and a suggestion this owner does not have or that is not open. Nothing is saved, and a suggestion
    /// stays open whenever the capture is refused.
    /// </exception>
    public async Task<Captured> CaptureAsync(
        string text, QuickTime? quick, bool noReminder, byte[]? image, string? meeting, SuggestionId? suggestion, CancellationToken cancellationToken)
    {
        var (reading, step, found, people) = await CaptureStepAsync(text, quick, noReminder, meeting, deferred: null, cancellationToken);
        var pasted = image is null ? null : PastedImage.Read(image);
        if (!Capture.Saveable(step, _settings.NoDate))
        {
            throw new LoomCommandException(
                "This line has no date, and your setting asks for one: pick a quick time, type a time, or pick \"No reminder\". Nothing was saved.");
        }

        var plan = await OneAtATime(() => AddPrivate(reading.Text, step, pasted, suggestion), cancellationToken);
        var words = Capture.Words(step, _settings.NoDate, reading.TimeNotUsed, _settings, MeetingDrafts.NotInPeople(reading.SetUp, people));
        return new Captured(plan, step.Id, words) { Remember = found?.Remember };
    }

    // ---- People ----

    /// <summary>
    /// The user's people, by alias ignoring case; with <paramref name="search"/>, those whose alias, name or address contains
    /// it, ignoring case.
    /// </summary>
    public Task<IReadOnlyList<Person>> ListPeopleAsync(string? search, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var people = tx.People.List();
            return string.IsNullOrEmpty(search)
                ? people
                : (IReadOnlyList<Person>)[.. people.Where(p => PersonList.Contains(p, search))];
        }, cancellationToken);

    /// <summary>
    /// Adds a person to the user's list: an alias of one word, unique among the user's people ignoring case, a name and an
    /// e-mail address.
    /// </summary>
    /// <exception cref="LoomCommandException">An alias empty, of more than one word or already taken, or an address that is not one. Nothing is changed.</exception>
    public Task<Person> AddPersonAsync(string alias, string name, string address, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var person = PersonList.Checked(new Person(PersonId.New(), alias, name, address), tx.People.List());
            tx.People.Insert(person);
            tx.Commit();
            return person;
        }, cancellationToken);

    /// <summary>Changes a person of the user's list; a value left null is not changed. Checked as when adding.</summary>
    /// <exception cref="LoomCommandException">As when adding, and a person this owner does not have. Nothing is changed.</exception>
    public Task<Person> EditPersonAsync(PersonId person, string? alias, string? name, string? address, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var found = tx.People.Get(person) ?? throw new LoomCommandException(PersonList.NoSuchPerson);
            var changed = PersonList.Checked(
                found with { Alias = alias ?? found.Alias, Name = name ?? found.Name, Address = address ?? found.Address }, tx.People.List());
            _ = tx.People.Update(changed);
            tx.Commit();
            return changed;
        }, cancellationToken);

    /// <summary>Removes a person from the user's list, and answers who was removed. Steps already bound keep their meetings.</summary>
    /// <exception cref="LoomCommandException">A person this owner does not have. Nothing is changed.</exception>
    public Task<Person> RemovePersonAsync(PersonId person, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var found = tx.People.Get(person) ?? throw new LoomCommandException(PersonList.NoSuchPerson);
            _ = tx.People.Remove(person);
            tx.Commit();
            return found;
        }, cancellationToken);

    /// <summary>
    /// The image kept with a step, with its bytes, for the panel and the tray; null when
    /// this owner has no such image, or its file was deleted or is gone. Never offered through MCP: <c>get_plan</c> says a
    /// step has an image, never its bytes.
    /// </summary>
    public Task<ImageContent?> GetImageAsync(ImageId image, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return tx.Images.Get(image) is { DeletedAt: null } kept && _store.ImageFiles.Read(kept.Id, kept.MediaType) is { } bytes
                ? new ImageContent(kept, bytes)
                : null;
        }, cancellationToken);

    // The line read now and the step it makes: its PRs and work items looked up through the trackers as references are,
    // from no repository, outside the one-at-a-time section, the states of each work item it waits on, and the
    // meetings with the person its first meeting clause names among today's events already read, and the
    // user's people for a line that sets up a meeting, else none.
    private async Task<(CaptureReading Reading, Step Step, LineMeeting? Meeting, IReadOnlyList<Person> People)> CaptureStepAsync(
        string text, QuickTime? quick, bool noReminder, string? meeting, HashSet<string>? deferred, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new LoomCommandException("The line is empty; there is nothing to write down. Nothing was saved.");
        }

        var reading = Capture.Read(text, _time.GetUtcNow(), _settings, quick, key => _workTrackers.Any(t => t.Claim(key, origin: null) is not null));
        var trackers = deferred is null ? _workTrackers : [.. _workTrackers.Where(t => !t.LookupsCostARun)];
        List<ProviderCall> calls = [];
        IReadOnlyDictionary<string, ResolvedReference> resolved;
        var states = new Dictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>>();
        try
        {
            resolved = await ReferenceResolver.ResolveAsync(trackers, origin: null, reading.References, calls, cancellationToken);
            if (deferred is not null)
            {
                deferred.UnionWith(reading.References.Where(r => !resolved.ContainsKey(r)
                    && _workTrackers.Any(t => t.LookupsCostARun && t.Claim(r, origin: null) is not null)));
            }

            var waitedOn = reading.Clauses
                .Select(c => c.Reference is { } reference ? resolved.GetValueOrDefault(reference) : null)
                .OfType<ResolvedReference>()
                .Where(r => r.Kind == ReferenceKind.WorkItem)
                .Distinct();
            await ReadStatesAsync(waitedOn, states, calls, cancellationToken);
        }
        finally
        {
            await RecordTrackerCallsAsync(calls);
        }

        var found = await LineMeetingAsync(reading, string.IsNullOrEmpty(meeting) ? null : meeting, cancellationToken);
        IReadOnlyList<Person> people = reading.SetUp is null
            ? []
            : await OneAtATime(() =>
            {
                using var tx = _store.Begin();
                return tx.People.List();
            }, cancellationToken);
        return (reading, Capture.Step(reading, resolved, states, noReminder, _settings.NoDate, found), found, people);
    }

    // The meetings with the person the line's first meeting clause names: among the events of today's last read, never a read now, so that the preview stays instant; none while
    // the calendar is not available, as for the meeting hold. The meeting bound is the one picked with Tab, which must be one
    // of them, or the best guess. With none, loom reads the calendar for that person at the next poll, when the name gives a
    // filter it can put into that read. Null for a line with no meeting clause, and with no calendar configured: the clause
    // is then a condition as any other.
    private async Task<LineMeeting?> LineMeetingAsync(CaptureReading reading, string? picked, CancellationToken cancellationToken)
    {
        if (reading.Clauses.Select(c => c.MeetingWith).FirstOrDefault(p => p is not null) is not { } person || _calendar is not { } calendar)
        {
            return picked is null
                ? null
                : throw new LoomCommandException("That meeting is not one loom found for this line. Nothing was saved.");
        }

        var (people, events) = await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var notAvailable = ConnectorGone(tx, calendar.Name);
            return (tx.People.List(), notAvailable ? [] : tx.Calendar.Last()?.Events ?? []);
        }, cancellationToken);

        var offered = Meetings.With(person, people, events, _time.GetUtcNow());
        var bound = picked is null
            ? (offered.Count > 0 ? offered[0] : null)
            : offered.FirstOrDefault(m => string.Equals(m.Id, picked, StringComparison.Ordinal))
                ?? throw new LoomCommandException($"That meeting is not one loom found with {person} today. Nothing was saved.");
        var remember = bound is not null && Meetings.Alias(person, people) is null
            ? Remember(person, bound.With)
            : null;
        return new LineMeeting(person, offered, bound, LooksLater: bound is null && Meetings.Filter(person, people) is not null, remember);

        static CaptureRemember Remember(string alias, CalendarPerson attendee)
        {
            var name = Meetings.GivenNameFirst(attendee.Name);
            return new CaptureRemember(alias, name, attendee.Address, $"Remember {alias} = {name}?");
        }
    }

    // A private item of one step, confirmed from the start: a step with no trigger is due at once and asked in
    // the next digest, unless it is on the list with no reminder. The image pasted with its line, if any, is
    // written to its file before the plan's transaction and removed if that transaction fails.
    private Plan AddPrivate(string text, Step step, PastedImage? image = null, SuggestionId? suggestion = null)
    {
        if (image is null)
        {
            return AddPrivate(text, step, kept: null, suggestion);
        }

        var kept = new StepImage(ImageId.New(), step.Id, image.MediaType, image.Bytes.Length, _time.GetUtcNow());
        _store.ImageFiles.Write(kept.Id, kept.MediaType, image.Bytes);
        try
        {
            return AddPrivate(text, step, kept, suggestion);
        }
        catch
        {
            _store.ImageFiles.Delete(kept.Id, kept.MediaType);
            throw;
        }
    }

    // A suggestion written down is checked in the plan's transaction, before anything is written,
    // and becomes acted on in it: the line and the answer are saved together or not at all.
    private Plan AddPrivate(string text, Step step, StepImage? kept, SuggestionId? suggestion)
    {
        var now = _time.GetUtcNow();
        var id = PlanId.New();

        // NOTE: every plan names the excerpt it came from, so a private item keeps the user's text as an excerpt of its
        // own source, analysed from the start so that no poll sends it to the extraction.
        // It is listed among the excerpts like any text loom holds, and it never leaves the store.
        var excerpt = new Excerpt(
            ExcerptId.New(), new SourceKey(PrivateItemSource + id), SourceKind.PastedText, _settings.InUserZone(now), PrivateItemContext,
            text, ContentHash(text), ExcerptStatus.Analysed, null, now, null);
        var plan = new Plan(
            id, PlanStatus.Confirmed, excerpt.Id, excerpt.Source, excerpt.Timestamp, now, [step], [], PromptVersion: string.Empty,
            Edited: false, PresentedAt: null, Private: true);

        using var tx = _store.Begin();
        var acted = suggestion is { } answered ? OpenSuggestion(tx, answered, "Nothing was saved.") : null;
        var settled = DueSteps.Settle(plan, [], now, Occasion.Confirmation, _settings.PollInterval);
        tx.Excerpts.Insert(excerpt);
        tx.Plans.Insert(plan, new PlanEvent(id, now, PlanEventKind.PrivateItemAdded, null, null));
        Save(tx, plan, settled);
        if (kept is not null)
        {
            tx.Images.Insert(kept);
        }

        if (acted is not null)
        {
            tx.Suggestions.Update(acted with { State = SuggestionState.Acted, AnsweredAt = now, Plan = id });
            tx.Noise.Append(new NoiseEvent(now, NoiseEventKind.SuggestionActed, acted.Id.ToString()));
        }

        tx.Commit();
        return settled.Plan;
    }

    // The suggestion this owner holds of that id, open; else a refusal that ends with what was not done.
    private static Suggestion OpenSuggestion(IStoreTransaction tx, SuggestionId id, string nothingDone)
    {
        var found = tx.Suggestions.Get(id) ?? throw new LoomCommandException($"There is no suggestion {id}. {nothingDone}");
        return found.State == SuggestionState.Open
            ? found
            : throw new LoomCommandException(
                $"This suggestion was already {(found.State == SuggestionState.Acted ? "acted on" : "ignored")}. {nothingDone}");
    }

    // ---- Decisions ----

    /// <summary>
    /// Answers a decision with one option per step it asks about that is still due (or, for "it happened?", still
    /// waiting). Once only: a decision already answered is refused, and so is an option it does not offer. A
    /// notice, which asks about no step, is answered with no step answer: "OK".
    /// </summary>
    /// <remarks>
    /// An answer from any surface is recorded with what it changed, so that it can be undone until the next digest.
    /// </remarks>
    public Task<Decision> AnswerDecisionAsync(DecisionId decision, IReadOnlyList<StepAnswer> answers, CancellationToken cancellationToken) =>
        OneAtATime(() => Answer(AnswerCardKind.Decision, tx =>
        {
            var asked = FindDecision(tx, decision);
            var plan = asked.Plan is { } id ? tx.Plans.Get(id) : null;
            var now = _time.GetUtcNow();
            var answered = DecisionAnswers.Apply(plan, asked, answers, plan is null ? [] : tx.Decisions.Of(plan.Id), now, _settings);
            if (!tx.Decisions.Update(answered.Decision, asked.Disposition))
            {
                throw new LoomCommandException("This decision is already answered; nothing was changed.");
            }

            foreach (var (other, expected) in answered.Others)
            {
                _ = tx.Decisions.Update(other, expected);
            }

            if (answered.Plan is { } changed)
            {
                var settled = DueSteps.Settle(changed, tx.Decisions.Of(changed.Id), now, Occasion.Command, _settings.PollInterval);
                Save(tx, plan!, settled, [.. answered.Events]);
            }

            return (answered.Decision, decision.ToString(), AnswerOptions.Of(answered.Decision));
        }), cancellationToken);

    /// <summary>Defers an open or presented decision: "later". It stays answerable.</summary>
    public Task<Decision> DeferDecisionAsync(DecisionId decision, CancellationToken cancellationToken) =>
        SetDisposition(decision, DecisionDisposition.Deferred, d => d.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented, cancellationToken);

    /// <summary>Puts a deferred decision back among the open ones, so that it is asked again.</summary>
    public Task<Decision> ResurfaceDecisionAsync(DecisionId decision, CancellationToken cancellationToken) =>
        SetDisposition(decision, DecisionDisposition.Open, d => d.Disposition == DecisionDisposition.Deferred, cancellationToken);

    /// <summary>
    /// Undoes an answer given on a card: every row it changed is put back as it was
    /// before it, by compare-and-set on the state it left, and a decision it opened is withdrawn; nothing is deleted, and
    /// each plan it changed gets an <see cref="PlanEventKind.AnswerUndone"/> event after the answer's own. A merge undone
    /// leaves the plan that stayed without the copied steps and the merged plans candidates again. Returns the answer,
    /// marked undone.
    /// </summary>
    /// <exception cref="LoomCommandException">
    /// Nothing is changed when: another answer changed one of its rows since (the reason names that answer, to undo
    /// first: no cascade); a row was changed since by something else; it was given before the last digest time; it is
    /// already undone; or there is no such answer.
    /// </exception>
    public Task<AnswerRecord> UndoAnswerAsync(AnswerId answer, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var now = _time.GetUtcNow();
            var undone = AnswerUndo.Undo(tx, answer, now, _settings.LatestDigestTime(now), a => FlyoutBuilder.Answer(a, tx, _registeredWords, _pages, _settings));
            tx.Commit();
            return undone;
        }, cancellationToken);

    /// <summary>
    /// The answers given since the last digest time and not undone, newest first: the list of the panel's *Answered*,
    /// each with the id <see cref="UndoAnswerAsync"/> takes.
    /// </summary>
    public Task<IReadOnlyList<FlyoutAnswer>> ListAnswersAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return AnsweredCards.Since(_settings.LatestDigestTime(_time.GetUtcNow()), tx, _registeredWords, _pages, _settings);
        }, cancellationToken);

    /// <summary>
    /// Answers a step of the panel's "Your list" done or drop, at once, as a card: it does
    /// what <see cref="MarkStepDoneAsync"/> or <see cref="DropStepAsync"/> does, and is recorded as an answer that can be
    /// undone until the next digest.
    /// </summary>
    /// <exception cref="LoomCommandException">Any option but done and drop, or a step those commands refuse.</exception>
    public Task<Plan> AnswerStepAsync(StepId step, DecisionOptionKind option, CancellationToken cancellationToken) =>
        OneAtATime(() => Answer(AnswerCardKind.Step, tx =>
        {
            var (kind, end) = option switch
            {
                DecisionOptionKind.Done => (PlanEventKind.StepDone, StepState.Done),
                DecisionOptionKind.Drop => (PlanEventKind.StepDropped, StepState.Dropped),
                _ => throw new LoomCommandException("A step of the list is answered done or drop; nothing was changed."),
            };
            var plan = StepChange(tx, step, kind, s => StepEditing.End(s, end));
            return (plan, step.ToString(), AnswerOptions.Name(option));
        }), cancellationToken);

    // An answer on a card: the command runs over a transaction that reads every plan and decision just
    // before it first writes it, and its record, with those rows before and after, is written in the same transaction, so
    // that no answer is taken without what its undo needs. A command refused records nothing.
    private T Answer<T>(AnswerCardKind card, Func<IStoreTransaction, (T Result, string CardId, string Option)> command)
    {
        using var tx = _store.Begin();
        var recorder = new AnswerRecorder(tx);
        var (result, cardId, option) = command(recorder);
        tx.Answers.Insert(recorder.Record(AnswerId.New(), card, cardId, option, _time.GetUtcNow()));
        tx.Commit();
        return result;
    }

    // ---- Mentions ----

    /// <summary>
    /// Checks again, at once and in one call, the mentions the match operation left not analysed,
    /// against every condition bound to mentions left to check them with. Refused when no mention is not analysed. Returns
    /// those mentions as they are after the retry.
    /// </summary>
    public async Task<IReadOnlyList<Mention>> RetryMentionsAsync(CancellationToken cancellationToken)
    {
        var (failed, round) = await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            List<MentionId> notAnalysed = [.. tx.Mentions.List().Where(m => m.Status == MentionStatus.NotAnalysed).Select(m => m.Id)];
            if (notAnalysed.Count == 0)
            {
                throw new LoomCommandException("No mention is waiting for a retry: none is not analysed. Nothing was called.");
            }

            if (_matchMentions is null)
            {
                throw new LoomCommandException("No match operation is configured; the mentions stay not analysed.");
            }

            // NOTE: a mention not analysed that no condition is left to check (its conditions held or were bound to something
            // else since) is kept again with no call: it has nothing to be checked against now, and a condition bound to
            // mentions later checks it as it checks any mention kept.
            var prepared = MentionMatching.Round(tx, MentionStatus.NotAnalysed);
            if (prepared is null)
            {
                foreach (var id in notAnalysed)
                {
                    tx.Mentions.Update(tx.Mentions.Get(id)! with { Status = MentionStatus.Kept, Detail = null });
                }

                tx.Commit();
            }

            return (notAnalysed, prepared);
        }, cancellationToken);

        if (round is not null)
        {
            await MatchAsync(round, poll: null, cancellationToken);
        }

        return await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return (IReadOnlyList<Mention>)[.. failed.Select(id => tx.Mentions.Get(id)!)];
        }, cancellationToken);
    }

    /// <summary>
    /// Every mention loom kept, in the order kept, with its status; every condition and mention checked together; and every
    /// call the match operation made, whatever its outcome.
    /// </summary>
    public Task<MentionList> ListMentionsAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return new MentionList(tx.Mentions.List(), tx.Mentions.Checks(), tx.ProviderCalls.Of(LlmOperation.MatchMentions));
        }, cancellationToken);

    // ---- The tray ----

    /// <summary>
    /// What the tray must have on screen now, or null for nothing: the present function run on the state now, with every
    /// text the tray shows. Present runs here, on the tray's read, never in the poll; reading changes nothing.
    /// </summary>
    public Task<Flyout?> GetFlyoutAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var decisions = LiveDecisions(tx, _time.GetUtcNow());
            return FlyoutNow(tx, decisions);
        }, cancellationToken);

    /// <summary>
    /// What the web panel shows: the flyout of now, every plan waiting for an answer as the
    /// digest's card, and every deferred decision with its stale mark, read in one transaction. Each plan it carries counts
    /// as presented the first time, by the store's once-only rule, as a flyout reported shown; no decision does,
    /// since a decision's presented disposition drives the flyout and the page is not one.
    /// </summary>
    public Task<Panel> GetPanelAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var now = _time.GetUtcNow();
            var decisions = LiveDecisions(tx, now);
            IReadOnlyList<Plan> waiting = [.. ShadowPlans(tx), .. tx.Plans.List(PlanStatus.Candidate)];
            var answered = AnsweredCards.Since(_settings.LatestDigestTime(now), tx, _registeredWords, _pages, _settings);
            var panel = FlyoutBuilder.Panel(
                FlyoutNow(tx, decisions), decisions, waiting, tx.Plans.List(PlanStatus.Confirmed), answered, tx, _registeredWords, _pages, _settings);
            foreach (var plan in waiting)
            {
                tx.Plans.MarkPresented(plan.Id, now);
            }

            tx.Commit();
            return panel;
        }, cancellationToken);

    /// <summary>
    /// The tray reports a flyout shown: its open decisions become presented, the digest it shows counts as shown, and the
    /// noise log records the flyout when it showed something new. Decisions already answered, deferred or
    /// withdrawn meanwhile are left as they are.
    /// </summary>
    public Task FlyoutShownAsync(FlyoutReport report, CancellationToken cancellationToken) =>
        TrayReport(tx => TrayReports.Shown(tx, report, _time.GetUtcNow()), cancellationToken);

    /// <summary>
    /// The user answered the flyout "later": every decision in it not yet answered is deferred, the
    /// digest it shows is closed, and the noise log records the flyout deferred.
    /// </summary>
    public Task FlyoutLaterAsync(FlyoutReport report, CancellationToken cancellationToken) =>
        TrayReport(tx => TrayReports.Closed(tx, report, NoiseEventKind.FlyoutLater, _time.GetUtcNow()), cancellationToken);

    /// <summary>
    /// The user closed the flyout window: as "later", logged as dismissed. A closed flyout is
    /// never lost and never comes back at the next poll.
    /// </summary>
    public Task FlyoutDismissedAsync(FlyoutReport report, CancellationToken cancellationToken) =>
        TrayReport(tx => TrayReports.Closed(tx, report, NoiseEventKind.FlyoutDismissed, _time.GetUtcNow()), cancellationToken);

    /// <summary>
    /// Answers a candidate of the digest in one click: confirmed as it is, confirmed as already done,
    /// or rejected as not a commitment, as a duplicate or for another reason, with no edit and no note.
    /// </summary>
    /// <remarks>
    /// The answer is checked against the card first: a plan no longer waiting is refused as already answered, without
    /// naming it (the tray shows the reason on the card), and so is an answer the card shows
    /// unavailable. Then it is confirmed or rejected in the same transaction, and recorded with what it changed so that it
    /// can be undone until the next digest; <c>confirm_candidate</c> and <c>reject_candidate</c>, which
    /// answer no card, are not recorded.
    /// </remarks>
    public Task<Plan> AnswerCandidateAsync(PlanId plan, CandidateOptionKind option, CancellationToken cancellationToken) =>
        OneAtATime(() => Answer(AnswerCardKind.Candidate, tx =>
        {
            var found = tx.Plans.Get(plan) ?? throw new LoomCommandException($"There is no plan {plan}.");
            if (found is not ({ Status: PlanStatus.Candidate } or { ConfirmedInShadowMode: true }))
            {
                throw new LoomCommandException("This candidate is already answered; nothing was changed.");
            }

            if (!FlyoutBuilder.CandidateOptions(found).Single(o => o.Kind == option).Available)
            {
                throw new LoomCommandException("This answer is not offered for this plan; nothing was changed.");
            }

            var answered = option is CandidateOptionKind.Confirm or CandidateOptionKind.AlreadyDone
                ? Confirm(tx, plan, null, BindingTargets.None, alreadyDone: option == CandidateOptionKind.AlreadyDone, note: null)
                : Reject(tx, plan, Rejection(option), note: null);
            return (answered, plan.ToString(), AnswerOptions.Name(option));
        }), cancellationToken);

    // The reason of a card's rejection.
    private static RejectionReason Rejection(CandidateOptionKind option) => option switch
    {
        CandidateOptionKind.NotACommitment => RejectionReason.NotACommitment,
        CandidateOptionKind.Duplicate => RejectionReason.Duplicate,
        _ => RejectionReason.Other,
    };

    /// <summary>
    /// Rejects a candidate. The same source content never yields it again. Merged is the reason loom writes
    /// when candidates are merged, never one the user gives.
    /// </summary>
    public Task<Plan> RejectCandidateAsync(PlanId plan, RejectionReason reason, string? note, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            if (reason == RejectionReason.Merged)
            {
                throw new LoomCommandException(
                    "\"merged\" is written by loom when candidates are merged, not given as a reason: merge_candidates merges them; nothing was changed.");
            }

            using var tx = _store.Begin();
            var rejected = Reject(tx, plan, reason, note);
            tx.Commit();
            return rejected;
        }, cancellationToken);

    // A rejection in the transaction given (see RejectCandidateAsync), so that a card's answer records it.
    private Plan Reject(IStoreTransaction tx, PlanId plan, RejectionReason reason, string? note)
    {
        var rejected = Candidate(tx, plan) with { Status = PlanStatus.Rejected };
        tx.Plans.Update(rejected, new PlanEvent(plan, _time.GetUtcNow(), PlanEventKind.Rejected, reason, note));
        return rejected;
    }

    /// <summary>
    /// Merges two or more candidates waiting for an answer into one: the one whose source
    /// was written first stays, with its source, and takes a copy of the others' steps after its own, oldest plan first,
    /// each with its triggers and a new id; it is marked edited. The others are rejected as merged into it, so that their
    /// source content never yields them again and nothing is deleted. Returns the plan that stays.
    /// </summary>
    /// <remarks>
    /// A merge, from any surface, is recorded as an answer that can be undone until the next digest.
    /// </remarks>
    /// <exception cref="LoomCommandException">
    /// Fewer than two different plans are named, or one is not a candidate waiting for an answer (a plan confirmed in
    /// shadow mode included); nothing is changed.
    /// </exception>
    public Task<Plan> MergeCandidatesAsync(IReadOnlyList<PlanId> plans, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            var named = plans.Distinct().ToList();
            if (named.Count < 2)
            {
                throw new LoomCommandException("Merging takes two or more different candidates; nothing was changed.");
            }

            return Answer(AnswerCardKind.Merge, tx =>
            {
                var (stays, merged) = CandidateMerging.Merge([.. named.Select(id => Waiting(tx, id))]);
                var now = _time.GetUtcNow();
                tx.Plans.Update(stays, new PlanEvent(stays.Id, now, PlanEventKind.Edited, null, null));
                foreach (var plan in merged)
                {
                    tx.Plans.Update(plan, new PlanEvent(plan.Id, now, PlanEventKind.Rejected, RejectionReason.Merged, null));
                }

                return (stays, stays.Id.ToString(), AnswerOptions.Merged);
            });
        }, cancellationToken);

    // A candidate still waiting for an answer, for a merge: a plan answered, or confirmed in shadow mode, is refused as
    // already answered, without its id, as on a card.
    private static Plan Waiting(IStoreTransaction tx, PlanId id) =>
        (tx.Plans.Get(id) ?? throw new LoomCommandException($"There is no plan {id}; nothing was changed.")) is { Status: PlanStatus.Candidate } plan
            ? plan
            : throw new LoomCommandException("One of these candidates is already answered; nothing was changed.");

    /// <summary>
    /// Runs one poll. First the confirmed plans are evaluated at the time the poll started: time triggers
    /// latch, steps become due and are asked about, next prompt times are honoured. Then the calendar is read for each person
    /// a line saved since waits on a meeting with. Then the intake: each source feed is
    /// read from the watermarks committed for its sources, and the new excerpts are stored with the new watermark in one
    /// transaction, with the mentions they report. Then every pending excerpt is analysed, those left pending
    /// because the provider could not be reached included. An excerpt being analysed by a paste or a retry is skipped.
    /// Last, the mentions: every condition bound to mentions and every mention left to check them with, in one call.
    /// </summary>
    /// <remarks>
    /// The evaluation comes first because the intake only adds candidates, which are never evaluated, and because a slow
    /// feed or provider must not delay a step that is due. Before it, each work tracker is asked once, outside the
    /// one-at-a-time section, for the PRs and work items the confirmed plans wait on; the evaluation
    /// applies what they found.
    /// </remarks>
    public async Task RunPollAsync(CancellationToken cancellationToken)
    {
        var startedAt = _time.GetUtcNow();
        var (watched, dueKeys) = await OneAtATime(() =>
        {
            using var tx = _store.Begin();

            // A feed switched off is marked so on its own record, once and kept while it stays off:
            // on again, it starts from its baseline instead of reading in one go what its sources got meanwhile.
            foreach (var feed in _switchedOff)
            {
                var record = tx.Sources.Get(feed) ?? new SourceRecord(feed, feed, null, null, 0, null);
                if (record.SwitchedOffAt is null)
                {
                    tx.Sources.Save(record with { SwitchedOffAt = startedAt });
                }
            }

            var items = WatchedItems.Of(tx.Plans.List(PlanStatus.Confirmed));
            tx.Commit();
            var due = _workTrackers.OfType<ITeamKeys>()
                .Where(t => !_nextTeamKeysRead.TryGetValue(t.Id, out var next) || startedAt >= next)
                .Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            return (items, due);
        }, cancellationToken);

        // A tracker with no watched items and no team key refresh due is not asked. NOTE: a watched item of a tracker no longer configured (its
        // organisation removed from loom.json) is not read and counts no failure, so its step waits silently until the user
        // binds it to something else; nothing tells the user yet.
        var reads = new List<TrackerRead>();
        List<ProviderCall> calls = [];
        try
        {
            foreach (var tracker in _workTrackers)
            {
                var items = watched.GetValueOrDefault(tracker.Id) ?? [];
                // An unexpected error fails the read it came from.
                WatchedRead? read = null;
                if (items.Count > 0)
                {
                    try
                    {
                        read = await tracker.ReadWatchedAsync(items, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        read = WatchedRead.CouldNotAsk(SourceFailureKind.FormatNotUnderstood, UnexpectedReadDetail(ex));
                    }
                }

                calls.AddRange(read?.Calls ?? []);
                TeamKeysRead? keys = null;
                if (tracker is ITeamKeys teams && dueKeys.Contains(tracker.Id))
                {
                    try
                    {
                        keys = await teams.ReadTeamKeysAsync(cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        keys = TeamKeysRead.CouldNotAsk(SourceFailureKind.FormatNotUnderstood, UnexpectedReadDetail(ex));
                    }
                }

                calls.AddRange(keys?.Calls ?? []);
                if (read is not null || keys is not null)
                {
                    reads.Add(new TrackerRead(tracker, items, read, keys));
                }
            }
        }
        finally
        {
            await RecordTrackerCallsAsync(calls);
        }

        await OneAtATime(() => Evaluate(startedAt, reads), cancellationToken);
        await OneAtATime(() => DeleteExpiredImages(startedAt), cancellationToken);
        await OneAtATime(() => SkipExpiredTranscripts(startedAt), cancellationToken);
        if (_calendar is { } calendar)
        {
            await FindMeetingsAsync(calendar, cancellationToken);
            if (_transcripts is { } transcripts)
            {
                await WatchTranscriptsAsync(calendar, transcripts, startedAt, cancellationToken);
            }
        }

        foreach (var feed in _feeds)
        {
            await IntakeAsync(feed, cancellationToken);
        }

        var pending = await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return tx.Excerpts.List(ExcerptStatus.Pending);
        }, cancellationToken);

        foreach (var listed in pending)
        {
            // Claimed one at a time and read again: a retry may have analysed it since the list was read.
            var excerpt = await OneAtATime(() => ClaimPending(listed.Id), cancellationToken);
            if (excerpt is not null)
            {
                await AnalyseClaimedAsync(excerpt, startedAt, cancellationToken);
            }
        }

        if (_matchMentions is not null)
        {
            var round = await OneAtATime(() =>
            {
                using var tx = _store.Begin();
                return MentionMatching.Round(tx, MentionStatus.Kept);
            }, cancellationToken);
            if (round is not null)
            {
                await MatchAsync(round, startedAt, cancellationToken);
            }
        }

        await OneAtATime(() => _lastPollAt = _time.GetUtcNow(), cancellationToken);
    }

    // The images whose step has been done or dropped for longer than Capture:ImageDaysKept days, the setting asked now so
    // that a change applies at this poll: each file deleted, its row marked deleted and an
    // "image deleted" event written in its plan's history. A file that cannot be deleted now (held open by another program)
    // is left, with its row, for the next poll, and the rest of the poll goes on. Returns how many were deleted.
    private int DeleteExpiredImages(DateTimeOffset now)
    {
        var daysKept = _settings.ImageDaysKept();
        var deleted = 0;
        using var tx = _store.Begin();
        foreach (var image in tx.Images.Kept())
        {
            if (tx.Plans.OfStep(image.Step) is not { } plan
                || plan.Steps.FirstOrDefault(s => s.Id == image.Step) is not { } step
                || !ImageRetention.Expired(step, tx.Plans.History(plan.Id), daysKept, now))
            {
                continue;
            }

            try
            {
                _store.ImageFiles.Delete(image.Id, image.MediaType);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (tx.Images.MarkDeleted(image.Id, now))
            {
                tx.Plans.Update(plan, new PlanEvent(plan.Id, now, PlanEventKind.ImageDeleted, null, null, step.Id));
                deleted++;
            }
        }

        tx.Commit();
        return deleted;
    }

    // The missing transcripts whose meeting ended Transcripts:MissingDaysKept days ago or more, the setting asked now so that
    // a change applies at this poll: each skipped, as "Skip" skips one, and never read again. Returns how many were skipped.
    private int SkipExpiredTranscripts(DateTimeOffset now)
    {
        var daysKept = _settings.MissingTranscriptDaysKept();
        using var tx = _store.Begin();
        var skipped = SkipWatches(tx, tx.TranscriptWatches.List().Where(w => TranscriptWatches.Expired(w, daysKept, now)), now).Count;
        tx.Commit();
        return skipped;
    }

    /// <summary>
    /// Reads the user's calendar when its schedule says a read is due (<see cref="MeetingHold.NextRead"/>): the
    /// daemon asks at every tick, never at every poll. The window is today; a read replaces the one before. While the
    /// calendar's last failure says it is not available the source is only probed, and read again once the probe
    /// answers. Not available raises one notice at once and makes the meeting hold inactive; another failure counts as a
    /// source's. The read runs outside the one-at-a-time section, as a feed's does. Nothing happens when no calendar
    /// is configured.
    /// </summary>
    public async Task ReadCalendarAsync(CancellationToken cancellationToken)
    {
        if (_calendar is not { } calendar)
        {
            return;
        }

        var (due, notAvailable) = await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var now = _time.GetUtcNow();
            if (now < MeetingHold.NextRead(_lastCalendarAttempt, _lastCalendarFailed, tx.Calendar.Last(), now, _settings))
            {
                return (false, false);
            }

            _lastCalendarAttempt = now;
            return (true, ConnectorGone(tx, calendar.Name));
        }, cancellationToken);
        if (!due)
        {
            return;
        }

        // No full read until a probe answers; a probe that answers is followed by the read at once.
        if (notAvailable && await calendar.ProbeAsync(cancellationToken) is { Failure: not null } stillGone)
        {
            await OneAtATime(() => CommitCalendar(calendar, stillGone, null), CancellationToken.None);
            return;
        }

        var window = MeetingHold.Window(_time.GetUtcNow(), _settings.TimeZone);
        var read = await calendar.ReadAsync(window.From, window.Until, cancellationToken);

        // The read is paid for: it is recorded even if the caller cancels while waiting for the section.
        await OneAtATime(() => CommitCalendar(calendar, read, window), CancellationToken.None);
    }

    /// <summary>
    /// Reads the user's Teams chats once: the user's new messages since the last
    /// read, each chat that has some, at most 10 a read, made one excerpt of kind
    /// <see cref="SourceKind.Chat"/> with its context, whose steps and suggestions become suggestions. The daemon asks on the
    /// chats' own schedule (<c>Chats:ReadEveryMinutes</c>), once at start. Nothing happens when no chat source is configured.
    /// </summary>
    /// <remarks>
    /// The user's address is asked once per run. The search is paged by code from the chats' start less one minute
    /// until a page answers nothing; the first read, and the first after a switch-off, starts from now and
    /// reads no chat: each chat found starts at its newest message. A failed <c>get_me</c> or search
    /// fails the read and nothing moves; a failed chat fails alone, and the chats' record counts one failure per read.
    /// The connector gone is the calendar's record while the calendar is read, and no read is made until its probe sees
    /// it back; with no calendar it is the chats' own record, probed at each due read. The calls run outside the
    /// one-at-a-time section and are recorded as <c>read_chats</c>, serving no excerpt; the excerpts written are
    /// analysed at once.
    /// </remarks>
    /// <returns>What the read did, for the daemon's log line; null when no read was made.</returns>
    public async Task<ChatsRead?> ReadChatsAsync(CancellationToken cancellationToken)
    {
        if (_chats is not { } chats)
        {
            return null;
        }

        var startedAt = _time.GetUtcNow();
        var (calendarGone, ownGone, start, baselinedAt, watermarks) = await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var record = tx.Sources.Get(chats.Name);
            var kept = tx.Sources.List()
                .Where(r => r.Feed == chats.Name && r.Source != chats.Name && ChatReading.LastOf(r.Watermark) is not null)
                .ToDictionary(r => ChatReading.ChatIdOf(r.Source), r => ChatReading.LastOf(r.Watermark)!.Value, StringComparer.Ordinal);
            return (
                _calendar is { } calendar && ConnectorGone(tx, calendar.Name),
                _calendar is null && record?.Failure is { } own && own.Kind.IsConnectorGone(),
                record is { SwitchedOffAt: null } ? ChatReading.StartOf(record.Watermark) : null,
                record?.BaselinedAt,
                (IReadOnlyDictionary<string, long>)kept);
        }, cancellationToken);

        // The calendar's probe brings the connector back; with no calendar, the chats probe it themselves, and a probe
        // that answers is followed by the read at once.
        if (calendarGone)
        {
            return null;
        }

        if (ownGone && await chats.ProbeAsync(cancellationToken) is { } stillGone)
        {
            await OneAtATime(() => CommitChatsFailed(chats, stillGone with { Kind = SourceFailureKind.NotAvailable }, []), CancellationToken.None);
            return null;
        }

        List<ProviderCall> calls = [];
        if (_chatUser is null)
        {
            var me = await chats.GetMeAsync(cancellationToken);
            calls.AddRange(me.Calls);
            if (me.User is not { } user)
            {
                await OneAtATime(() => CommitChatsFailed(chats, me.Failure!, calls), CancellationToken.None);
                return null;
            }

            _chatUser = user;
        }

        // Every page until one answers nothing: neither the tool's "more results" nor a short page marks the end.
        var after = (start ?? startedAt) - ChatReading.SearchMargin;
        List<ChatHit> hits = [];
        var channelHits = 0;
        for (var offset = 0; ; offset += ChatSearchPage.PageSize)
        {
            var page = await chats.SearchAsync(_chatUser.Mail, after, offset, cancellationToken);
            calls.AddRange(page.Calls);
            if (page.Failure is { } failed)
            {
                await OneAtATime(() => CommitChatsFailed(chats, failed, calls), CancellationToken.None);
                return null;
            }

            if (page.Hits.Count == 0 && page.ChannelHits == 0)
            {
                break;
            }

            hits.AddRange(page.Hits);
            channelHits += page.ChannelHits;
        }

        if (start is null)
        {
            await OneAtATime(() => CommitChatsStarted(chats, hits, startedAt, calls), CancellationToken.None);
            return new ChatsRead(0, 0, 0, channelHits);
        }

        var news = ChatReading.News(hits, watermarks, baselinedAt);
        await OneAtATime(() => RecordCalls(LlmOperation.ReadChats, calls), CancellationToken.None);

        List<ChatNews> failedChats = [];
        List<Excerpt> written = [];
        SourceFailure? failure = null;
        var read = 0;
        foreach (var chat in news.Take(ChatReading.ChatsPerRead))
        {
            var answer = await chats.ReadChatAsync(chat.ChatUri, [.. chat.Hits.Select(h => h.MessageUri)], cancellationToken);
            var excerpt = await OneAtATime(() => CommitChat(chats, _chatUser, chat, answer), CancellationToken.None);
            read++;
            if (answer.Failure is { } chatFailure)
            {
                failedChats.Add(chat);
                failure ??= chatFailure;

                // The connector gone stops the read: the chats left are read again, as the ones waiting are.
                if (chatFailure.Kind.IsConnectorGone())
                {
                    failure = chatFailure;
                    break;
                }
            }
            else if (excerpt is not null)
            {
                written.Add(excerpt);
            }
        }

        var waiting = news.Skip(read).ToList();
        await OneAtATime(() => CommitChatsRead(chats, startedAt, [.. waiting, .. failedChats], failure), CancellationToken.None);

        // Analysed at once, as a paste is, unless a poll claimed one meanwhile or has analysed it already.
        foreach (var excerpt in written)
        {
            if (await OneAtATime(() => ClaimPending(excerpt.Id), cancellationToken) is { } claimed)
            {
                await AnalyseClaimedAsync(claimed, startedAt, cancellationToken);
            }
        }

        return new ChatsRead(read - failedChats.Count, waiting.Count, failedChats.Count, channelHits);
    }

    // ---- Queries ----

    /// <summary>
    /// The open candidates, oldest first. The first time a candidate is returned it counts as presented
    /// in the noise log. The plans confirmed in shadow mode that still have a pending step come first, with their
    /// mark, for the user to confirm again: every one of them is older than any candidate, since only
    /// the migration marks a plan so.
    /// </summary>
    public Task<IReadOnlyList<Plan>> ListCandidatesAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            IReadOnlyList<Plan> candidates =
            [
                .. ShadowPlans(tx),
                .. tx.Plans.List(PlanStatus.Candidate).Select(p => Presented(tx, p)),
            ];
            tx.Commit();
            return candidates;
        }, cancellationToken);

    /// <summary>The confirmed plans, oldest first.</summary>
    public Task<IReadOnlyList<Plan>> ListPlansAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return tx.Plans.List(PlanStatus.Confirmed);
        }, cancellationToken);

    /// <summary>
    /// One plan with its history, whatever its status, or null when this owner has no such plan. A candidate
    /// returned here for the first time counts as presented.
    /// </summary>
    public Task<PlanDetail?> GetPlanAsync(PlanId plan, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            if (tx.Plans.Get(plan) is not { } found)
            {
                return null;
            }

            var detail = new PlanDetail(Presented(tx, found), tx.Plans.History(plan))
            {
                Images = [.. found.Steps.Select(step => tx.Images.OfStep(step.Id)).OfType<StepImage>()],
            };
            tx.Commit();
            return detail;
        }, cancellationToken);

    /// <summary>
    /// The decisions not yet answered (open, presented or deferred), oldest first, a deferred one marked stale from the
    /// stale age after it was deferred.
    /// </summary>
    public Task<IReadOnlyList<Decision>> ListDecisionsAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return LiveDecisions(tx, _time.GetUtcNow());
        }, cancellationToken);

    /// <summary>Every excerpt loom holds, oldest first, with its analysis status.</summary>
    public Task<IReadOnlyList<Excerpt>> ListExcerptsAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return (IReadOnlyList<Excerpt>)
            [
                .. Enum.GetValues<ExcerptStatus>().SelectMany(tx.Excerpts.List).OrderBy(e => e.AddedAt),
            ];
        }, cancellationToken);

    /// <summary>
    /// Every ok answer the extraction gave for one excerpt, oldest first, with the steps loom dropped as same-source
    /// duplicates, and every call made to the provider for it; null when this owner has no such
    /// excerpt.
    /// </summary>
    public Task<ExcerptAnalyses?> ListAnalysesAsync(ExcerptId excerpt, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            return tx.Excerpts.Get(excerpt) is null ? null : new ExcerptAnalyses(tx.Analyses.Of(excerpt), tx.ProviderCalls.Of(excerpt));
        }, cancellationToken);

    /// <summary>
    /// The suggestions. With no <paramref name="state"/>, the panel's
    /// default view: the open ones not expired and of no hidden type, newest first. With a state, every suggestion in it,
    /// newest first. Either way, every type hidden now. Nothing is recorded: a listing for MCP is not one for the panel.
    /// </summary>
    public Task<SuggestionList> ListSuggestionsAsync(SuggestionState? state, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            var hideAfter = HideAfter();
            using var tx = _store.Begin();
            return state is { } chosen
                ? SuggestionListing.InState(tx, chosen, hideAfter, _settings)
                : SuggestionListing.Default(tx, _time.GetUtcNow(), hideAfter, _settings);
        }, cancellationToken);

    /// <summary>
    /// The panel reports the suggestions it showed on the selected Suggestions tab of a visible page: each open suggestion of this owner among them is logged shown, once.
    /// </summary>
    /// <remarks>
    /// An id this owner does not hold, or of a suggestion already answered, is left unlogged, as a flyout's report leaves a
    /// decision answered meanwhile.
    /// </remarks>
    public Task SuggestionsShownAsync(IReadOnlyList<SuggestionId> suggestions, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var now = _time.GetUtcNow();
            var shownBefore = tx.Noise.Subjects(NoiseEventKind.SuggestionShown);
            foreach (var id in suggestions.Distinct())
            {
                if (tx.Suggestions.Get(id) is { State: SuggestionState.Open } && !shownBefore.Contains(id.ToString()))
                {
                    tx.Noise.Append(new NoiseEvent(now, NoiseEventKind.SuggestionShown, id.ToString()));
                }
            }

            tx.Commit();
            return true;
        }, cancellationToken);

    /// <summary>
    /// Ignores an open suggestion, now, and answers the default view after it.
    /// </summary>
    /// <exception cref="LoomCommandException">A suggestion this owner does not have, or one already answered. Nothing is changed.</exception>
    public Task<SuggestionList> IgnoreSuggestionAsync(SuggestionId suggestion, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            var hideAfter = HideAfter();
            using var tx = _store.Begin();
            var now = _time.GetUtcNow();
            var open = OpenSuggestion(tx, suggestion, "Nothing was changed.");
            tx.Suggestions.Update(open with { State = SuggestionState.Ignored, AnsweredAt = now });
            tx.Noise.Append(new NoiseEvent(now, NoiseEventKind.SuggestionIgnored, open.Id.ToString()));
            var after = SuggestionListing.Default(tx, now, hideAfter, _settings);
            tx.Commit();
            return after;
        }, cancellationToken);

    /// <summary>
    /// Shows a hidden type again: records the time, so that its count of ignored
    /// suggestions restarts and its open suggestions are in the default view at once; answers the default view after it.
    /// </summary>
    /// <exception cref="LoomCommandException">A type that is not hidden. Nothing is changed.</exception>
    public Task<SuggestionList> ShowSuggestionTypeAsync(string type, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            var hideAfter = HideAfter();
            using var tx = _store.Begin();
            var now = _time.GetUtcNow();
            if (!SuggestionListing.Hidden(tx.Suggestions.List(), tx.Suggestions.TypesShown(), hideAfter).Any(h => string.Equals(h.Type, type, StringComparison.Ordinal)))
            {
                throw new LoomCommandException($"The type \"{type}\" is not hidden. Nothing was changed.");
            }

            tx.Suggestions.TypeShown(type, now);
            var after = SuggestionListing.Default(tx, now, hideAfter, _settings);
            tx.Commit();
            return after;
        }, cancellationToken);

    /// <summary>
    /// The noise counts, the excerpts waiting for analysis, the provider calls of the last 7 and 30 days, and whether the
    /// meeting rule is active: never while loom has no calendar.
    /// </summary>
    public Task<LoomStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            var hideAfter = HideAfter();
            using var tx = _store.Begin();
            return new LoomStatus(
                NoiseCounter.Count(tx, _time.GetUtcNow(), hideAfter),
                tx.Excerpts.List(ExcerptStatus.Pending).Count,
                tx.Excerpts.List(ExcerptStatus.NotAnalysed).Count,
                _lastPollAt,
                [
                    .. tx.Sources.List()
                        .Where(r => r is { Failure: not null, LastFailedAt: not null })
                        .Select(r => new SourceHealth(r.Source, r.Failure!.Kind, r.Failure.Detail, r.ConsecutiveFailures, r.LastFailedAt!.Value)),
                ],
                CallWindows(tx, _time.GetUtcNow()),
                CalendarNow(tx).Available,
                tx.Mentions.List().Count(m => m.Status == MentionStatus.NotAnalysed),
                _calendar is null ? null : tx.Calendar.Last()?.ReadAt);
        }, cancellationToken);

    // The ignored suggestions that hide a type, as the settings say now. Asked before the store's
    // transaction opens: the daemon reads its settings from the same database, and a read made while this owner's transaction
    // holds the file waits for it to end.
    private int HideAfter() => _settings.HideSuggestionsAfterIgnored();

    // The provider calls of the last 7 and 30 days, per provider and model.
    private static ProviderCallWindows CallWindows(IStoreTransaction tx, DateTimeOffset now) =>
        new(tx.ProviderCalls.TotalsSince(now.AddDays(-7)), tx.ProviderCalls.TotalsSince(now.AddDays(-30)));

    public void Dispose()
    {
        // The semaphore needs no disposal: its wait handle is never created.
        _store.Dispose();
    }

    // ---- Intake ----

    // The feed is read outside the one-at-a-time section, as an LLM call is: reading files or a service takes time, and
    // the commands must not wait for it. Only polls read feeds, so the watermarks cannot move in between.
    // While the store holds no read position for the feed at all, neither a watermark of one of its sources nor a
    // baseline committed for it, the feed is asked for its baseline instead of a poll: reading starts from
    // the store's first poll. A baseline that found no source still counts; one that failed does not. A feed marked
    // switched off is asked for its baseline the same way, whatever it holds.
    private async Task IntakeAsync(ISourceFeed feed, CancellationToken cancellationToken)
    {
        // The references of open plans are read with the watermarks: which plans are open is the core's to know, which work
        // items are the user's is the feed's.
        var (since, baselined, readPast, openPlanReferences) = await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var watermarks = tx.Sources.List()
                .Where(r => r.Feed == feed.Name && r.Watermark is not null)
                .ToDictionary(r => r.Source, r => r.Watermark!.Value);
            var record = tx.Sources.Get(feed.Name);
            var switchedOff = record?.SwitchedOffAt is not null;
            // A feed that was never read was never on, whatever the mark a switched-off start left on its record: only a
            // feed read before, switched off and on again starts from its baseline (the
            // mark alone lost the past of a feed off at its first start or listed while off).
            var neverRead = watermarks.Count == 0 && record?.BaselinedAt is null;
            return (
                watermarks,
                !switchedOff && (watermarks.Count > 0 || record?.BaselinedAt is not null),
                feed.ReadsItsPast && neverRead,
                WatchedItems.OpenPlanReferences(tx.Plans.List(PlanStatus.Confirmed)));
        }, cancellationToken);

        FeedPoll poll;
        try
        {
            // A feed that reads its past commits its first poll as a baseline.
            poll = baselined || readPast
                ? await feed.PollAsync(since, openPlanReferences, cancellationToken)
                : await feed.BaselineAsync(openPlanReferences, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Only the feed's call is covered by the isolation rule.
            poll = FeedPoll.Failed(SourceFailureKind.FormatNotUnderstood, UnexpectedReadDetail(ex));
        }

        await OneAtATime(() => CommitIntake(feed.Name, feed.MeansRecord, poll, baseline: !baselined), cancellationToken);
    }

    private static string UnexpectedReadDetail(Exception ex) =>
        $"the read stopped on an error loom does not expect: {ex.GetType().Name}: {ex.Message}";

    // What a feed read and the watermarks it reached are committed together: a crash before the commit makes
    // the next poll read the same content again, which the content hash then recognises. A failure changes nothing but
    // the failure record; a source absent from the answer keeps its record as it is. A baseline is committed
    // as a poll's answer is, and its success is recorded on the feed's own record, in the same transaction. A feed that
    // reads through another source's means records their absence on that source's record (ISourceFeed.MeansRecord).
    private bool CommitIntake(SourceKey feed, SourceKey? means, FeedPoll poll, bool baseline)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        // Feed reads serve no excerpt, including failed reads and baselines.
        foreach (var call in poll.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, LlmOperation.ReadLinear, call));
        }

        if (poll.Failure is { } feedFailure)
        {
            if (means is { } shared && feedFailure.Kind.IsConnectorGone())
            {
                // One cause, one notice: recorded once, and noticed at once, unless that record already holds it,
                // which leaves its own count of failures as its own reads made it.
                if (tx.Sources.Get(shared)?.Failure is not { } held || !held.Kind.IsConnectorGone())
                {
                    RecordFailure(tx, shared, shared, feedFailure, now, noticeAfter: 1);
                }
            }
            else
            {
                RecordFailure(tx, feed, feed, feedFailure, now);
            }
        }
        else
        {
            // The feed answered through the means it shares: their absence recorded there is over.
            if (means is { } shared && tx.Sources.Get(shared) is { Failure: { } held } meansRecord && held.Kind.IsConnectorGone())
            {
                Recovered(tx, meansRecord, now);
            }

            // The whole feed answered: a failure recorded for it is over. A baseline is recorded, and ends the switched-off
            // mark it was asked for.
            var record = tx.Sources.Get(feed) ?? new SourceRecord(feed, feed, null, null, 0, null);
            if (baseline || record.Failure is not null)
            {
                Recovered(tx, record with { BaselinedAt = baseline ? now : record.BaselinedAt, SwitchedOffAt = baseline ? null : record.SwitchedOffAt }, now);
            }

            foreach (var read in poll.Sources)
            {
                if (read.Failure is { } failure)
                {
                    RecordFailure(tx, read.Source, feed, failure, now, displayName: read.DisplayName);
                    continue;
                }

                foreach (var text in read.Excerpts)
                {
                    MentionMatching.Keep(tx, read.Source, text, now);
                    var hash = ContentHash(text.Text);
                    if (tx.Excerpts.Find(read.Source, hash) is null)
                    {
                        tx.Excerpts.Insert(new Excerpt(
                            ExcerptId.New(), read.Source, text.Kind, text.Timestamp, text.Context, text.Text, hash,
                            ExcerptStatus.Pending, null, now, null, text.Origin));
                        AskAboutCopies(tx, text, now);
                    }
                }

                // The words of a read that names the source replace those kept; a read that cannot name it keeps them.
                var before = tx.Sources.Get(read.Source) ?? new SourceRecord(read.Source, feed, null, null, 0, null);
                Recovered(tx, before with { Watermark = read.Watermark, DisplayName = read.DisplayName ?? before.DisplayName }, now);
            }
        }

        tx.Commit();
        return true;
    }

    // A copy is recognised when its text is read, before and whatever its analysis, which goes on as usual: each step the user's comments on the PR copy the message of is asked "mark this step done?", once.
    private static void AskAboutCopies(IStoreTransaction tx, SourceExcerpt text, DateTimeOffset now)
    {
        if (text is not { Item: { } pullRequest, UserComments: { Count: > 0 } comments })
        {
            return;
        }

        var copied = CopyOfDraft.Copied(
            pullRequest, comments, tx.Plans.List(PlanStatus.Confirmed), tx.Decisions.List(), plan => tx.Excerpts.Get(plan.Excerpt)!.Text);
        foreach (var (plan, step) in copied.ToList())
        {
            tx.Decisions.Insert(DueSteps.YesOrNo(DecisionKind.MarkStepDone, plan.Id, step.Id, null, now));
        }
    }

    // The watermark stays where it was, so the next poll reads the same content again; so does a feed's baseline. The
    // failure that reaches the notice threshold opens one notice, unless one was opened since the first of these
    // consecutive failures, answered or not: the user is told once per run of failures. The words a
    // failing read still gives for its source replace those kept, as a successful read's do.
    private void RecordFailure(
        IStoreTransaction tx,
        SourceKey source,
        SourceKey feed,
        SourceFailure failure,
        DateTimeOffset now,
        DecisionKind notice = DecisionKind.SourceUnreachable,
        string? displayName = null,
        int? noticeAfter = null)
    {
        var before = tx.Sources.Get(source);
        var failures = (before?.ConsecutiveFailures ?? 0) + 1;
        var since = before?.FailingSince ?? now;
        tx.Sources.Save(new SourceRecord(
            source, feed, before?.Watermark, failure, failures, now, before?.BaselinedAt, since, displayName ?? before?.DisplayName, before?.SwitchedOffAt));
        if (failures >= (noticeAfter ?? _settings.NoticeAfterFailures) && !tx.Decisions.List().Any(d => d.Source == source && d.OpenedAt >= since))
        {
            tx.Decisions.Insert(new Decision(
                DecisionId.New(), notice, null, [], null, [], DecisionDisposition.Open, now, null, null, null, [], Source: source));
        }
    }

    // A read that succeeded: the record keeps no failure, and the notice still live about it, if any, is withdrawn.
    private static void Recovered(IStoreTransaction tx, SourceRecord record, DateTimeOffset now)
    {
        if (record.Failure is not null)
        {
            foreach (var notice in tx.Decisions.List().Where(d => d.Source == record.Source && DueSteps.Live(d)))
            {
                _ = tx.Decisions.Update(notice with { Disposition = DecisionDisposition.Withdrawn, WithdrawnAt = now }, notice.Disposition);
            }
        }

        tx.Sources.Save(record with
        {
            Failure = null,
            ConsecutiveFailures = 0,
            LastFailedAt = null,
            FailingSince = null,
        });
    }

    private static string ContentHash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // ---- Analysis ----

    // The caller has claimed the excerpt. The LLM call and the reference lookups run outside the one-at-a-time section
    // and the result is recorded inside it. The claim ends here whatever happens: a failure or a cancellation before the
    // result is recorded leaves the excerpt as it was, pending, for the next poll. A poll names the time it started; a
    // paste or a retry names none.
    private async Task<IntakeResult> AnalyseClaimedAsync(Excerpt excerpt, DateTimeOffset? poll, CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await _extract.ExtractAsync(
                new ExtractionRequest(excerpt.Kind, excerpt.Timestamp, excerpt.Context, excerpt.Text, _settings.UserName),
                cancellationToken);
            List<ProviderCall> calls = [];
            var resolved = await ResolveAsync(excerpt, outcome, calls, cancellationToken);
            var states = await StatesAsync(outcome, resolved, calls, cancellationToken);

            // The answer is paid for: it is recorded even if the caller cancels while waiting for the section.
            return await OneAtATime(() => Record(excerpt, outcome, resolved, states, calls, poll), CancellationToken.None);
        }
        finally
        {
            lock (_claimedLock)
            {
                _claimed.Remove(excerpt.Id);
            }
        }
    }

    // The references of every extracted step, resolved from the origin stored with the excerpt, so that a retry resolves
    // as the first analysis did. A step later dropped as a duplicate costs its lookups; the work tracker's
    // answers are not worth a second pass. A cancellation during the lookups records the paid answer unresolved, which
    // the user can still edit, instead of throwing it away.
    private async Task<IReadOnlyDictionary<string, ResolvedReference>> ResolveAsync(
        Excerpt excerpt, ExtractionOutcome outcome, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        if (outcome is not { Status: ExtractionStatus.Ok, Result: { } result })
        {
            return new Dictionary<string, ResolvedReference>();
        }

        try
        {
            return await ReferenceResolver.ResolveAsync(
                _workTrackers, excerpt.Origin, result.Steps.SelectMany(s => s.References), calls, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Dictionary<string, ResolvedReference>();
        }
    }

    // The states of the type of each work item a step waits on alone, asked of its tracker so that the
    // candidate's trigger can preselect one; a work item whose states could not be asked is left out, and its step waits on
    // the user. Like the lookups, a cancellation records the paid answer without them.
    private async Task<IReadOnlyDictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>>> StatesAsync(
        ExtractionOutcome outcome, IReadOnlyDictionary<string, ResolvedReference> resolved, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var states = new Dictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>>();
        if (outcome is not { Status: ExtractionStatus.Ok, Result: { } result })
        {
            return states;
        }

        var waitedOn = result.Steps
            .Where(s => s.Trigger == ExtractedTrigger.WorkItemState)
            .Select(s => WatchedItems.OnlyOne(s.References.Select(r => resolved.GetValueOrDefault(r)), ReferenceKind.WorkItem))
            .OfType<ResolvedReference>()
            .Distinct();
        try
        {
            await ReadStatesAsync(waitedOn, states, calls, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            states.Clear();
        }

        return states;
    }

    private async Task ReadStatesAsync(
        IEnumerable<ResolvedReference> items, Dictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>> states,
        List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        foreach (var item in items)
        {
            if (_workTrackers.FirstOrDefault(t => string.Equals(t.Id, item.Tracker, StringComparison.Ordinal)) is { } tracker)
            {
                var answer = await tracker.StatesAsync(item, cancellationToken);
                calls.AddRange(answer.Calls);
                if (answer.Failure is null)
                {
                    states[item] = answer.States;
                }
            }
        }
    }

    private IntakeResult Record(
        Excerpt excerpt,
        ExtractionOutcome outcome,
        IReadOnlyDictionary<string, ResolvedReference> resolved,
        IReadOnlyDictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>> states,
        IReadOnlyList<ProviderCall> trackerCalls,
        DateTimeOffset? poll)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        Excerpt after;
        var suggestions = 0;
        switch (outcome)
        {
            case { Status: ExtractionStatus.Ok, Result: { } result }:
                // A step that changes a step of a confirmed plan is proposed as that change, before same-source deduplication,
                // which does not compare conditions.
                // NOTE: a step that leaves as a change takes its place in the chain with it: a next step extracted as waiting
                // on the previous step waits on the step before it in the candidate, or on nothing when none is left. A wait
                // on a step of another plan does not exist, and keeping the step would add the second step that is forbidden.
                var changes = StepChanges.Find(result.Steps, resolved, tx.Plans.List(PlanStatus.Confirmed), _settings);
                ProposeChanges(tx, excerpt.Source, changes.Proposed, now);
                Plan? candidate = null;
                IReadOnlyList<DroppedStep> dropped = [];
                List<(string Type, string Text)> found = [];
                if (excerpt.Kind == SourceKind.Chat)
                {
                    // A chat's steps are suggestions, never a candidate, a flyout or a digest item, an owner not stated
                    // included; a change to a confirmed step was proposed above
                    // as from any source.
                    // NOTE: the Teams copy of a message drafted in a Claude session is not recognised: such a copy shows
                    // here as a suggestion, and is revisited if copies show up among them.
                    found.AddRange(changes.Rest.Select(s => (SuggestionTypes.Step(excerpt.Kind, CandidateBuilder.Action(s.Action)), ChatReading.SuggestionText(s))));
                }
                else
                {
                    var overlap = SameSourceOverlap.NewSteps(changes.Rest, tx.ProposedSteps.From(excerpt.Source));
                    var steps = overlap.Kept;
                    dropped = overlap.Dropped;
                    candidate = CandidateBuilder.Build(excerpt, outcome, steps, resolved, states, _settings, now);
                    if (candidate is not null)
                    {
                        tx.Plans.Insert(candidate, new PlanEvent(candidate.Id, now, PlanEventKind.Proposed, null, null));
                        for (var i = 0; i < steps.Count; i++)
                        {
                            var (step, mark) = steps[i];
                            tx.ProposedSteps.Add(new ProposedStep(
                                excerpt.Source, candidate.Id, candidate.Steps[i].Id, step.Action, step.Trigger, step.DueDate, step.References,
                                step.Description, mark?.Step));
                        }
                    }
                }

                found.AddRange(result.Suggestions.Select(s => (SuggestionTypes.Note(excerpt.Kind), s.Text)));
                suggestions = RecordSuggestions(tx, excerpt, found, now);
                KeepDecisions(tx, excerpt, result);

                // The answer as evidence, in the same transaction as what loom made of it.
                tx.Analyses.Add(new Analysis(excerpt.Id, now, outcome.PromptVersion, outcome.Model, result, dropped));
                after = excerpt with { Status = ExcerptStatus.Analysed, Detail = null, Candidate = candidate?.Id };
                break;

            // Not bad output: the excerpt stays pending and the next poll tries again. The provider counts one
            // failure per poll in which an analysis ended so; a paste or a retry does not count.
            case { Status: ExtractionStatus.Unavailable }:
                after = excerpt with { Status = ExcerptStatus.Pending, Detail = Detail(outcome) };
                if (poll is { } startedAt && !(tx.Sources.Get(ProviderSource)?.LastFailedAt >= startedAt))
                {
                    RecordFailure(
                        tx, ProviderSource, ProviderSource, new SourceFailure(SourceFailureKind.Unreachable, after.Detail), now,
                        DecisionKind.ProviderUnavailable);
                }

                break;

            // Bad output: the operation already retried; only the user's retry tries again.
            default:
                after = excerpt with { Status = ExcerptStatus.NotAnalysed, Detail = Detail(outcome) };
                break;
        }

        // Any answer from the provider, bad output included, ends its failures.
        if (outcome.Status != ExtractionStatus.Unavailable && tx.Sources.Get(ProviderSource) is { Failure: not null } failing)
        {
            Recovered(tx, failing, now);
        }

        // Every call the outcome cost, in the transaction that records what the outcome changed, so that a call is counted
        // once and never without its outcome.
        foreach (var call in outcome.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(excerpt.Id, now, LlmOperation.Extract, call));
        }

        foreach (var call in trackerCalls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(excerpt.Id, now, LlmOperation.ReadLinear, call));
        }

        tx.Excerpts.Update(after);
        tx.Commit();
        return Result(after, suggestions, alreadySeen: false);
    }

    // Each change is recorded among the steps proposed from its source, pointing at the step it would change, so that the
    // source read again as it grows proposes nothing more; then it is asked, unless the same value was proposed for that
    // step before, from any source and whatever the answer. A newer value withdraws a change not yet answered.
    private static void ProposeChanges(IStoreTransaction tx, SourceKey source, IReadOnlyList<ProposedChange> changes, DateTimeOffset now)
    {
        foreach (var (step, plan, target, value) in changes)
        {
            tx.ProposedSteps.Add(new ProposedStep(
                source, plan.Id, target.Id, step.Action, step.Trigger, step.DueDate, step.References, step.Description, null));
            var asked = tx.Decisions.Of(plan.Id).Where(d => d.Kind == DecisionKind.ChangeStep && d.Steps.Contains(target.Id)).ToList();
            if (asked.Any(d => Equals(d.NewValue, value)))
            {
                continue;
            }

            foreach (var older in asked.Where(DueSteps.Live))
            {
                _ = tx.Decisions.Update(older with { Disposition = DecisionDisposition.Withdrawn, WithdrawnAt = now }, older.Disposition);
            }

            tx.Decisions.Insert(DueSteps.YesOrNo(DecisionKind.ChangeStep, plan.Id, target.Id, value, now));
        }
    }

    // A suggestion the same source already made, give or take case and spacing, is stored once.
    private static int RecordSuggestions(IStoreTransaction tx, Excerpt excerpt, IReadOnlyList<(string Type, string Text)> found, DateTimeOffset now)
    {
        var known = tx.Suggestions.From(excerpt.Source).Select(s => SameSourceOverlap.Normalise(s.Text)).ToHashSet(StringComparer.Ordinal);
        var recorded = 0;
        foreach (var (type, text) in found.Where(s => known.Add(SameSourceOverlap.Normalise(s.Text))))
        {
            tx.Suggestions.Insert(new Suggestion(SuggestionId.New(), excerpt.Id, type, text, now));
            recorded++;
        }

        return recorded;
    }

    private static string Detail(ExtractionOutcome outcome) => $"{outcome.Status}: {outcome.Detail}";

    // ---- Mentions ----

    // The match operation's call runs outside the one-at-a-time section, as an extraction does, and its outcome is recorded
    // inside it, even if the caller cancels while waiting for the section: the answer is paid for. A poll names the time it
    // started; the user's retry names none.
    private async Task MatchAsync(MentionRound round, DateTimeOffset? poll, CancellationToken cancellationToken)
    {
        var outcome = await _matchMentions!.MatchAsync(round.Request, cancellationToken);
        await OneAtATime(() => RecordMatch(round, outcome, poll), CancellationToken.None);
    }

    private bool RecordMatch(MentionRound round, MentionMatchOutcome outcome, DateTimeOffset? poll)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        MentionMatching.Record(tx, round, outcome, now);

        // As for an extraction: the provider counts one failure per poll in which an
        // operation ended unavailable, whichever it was; the user's retry does not count; any answer ends the failures.
        if (outcome.Status == ExtractionStatus.Unavailable)
        {
            if (poll is { } startedAt && !(tx.Sources.Get(ProviderSource)?.LastFailedAt >= startedAt))
            {
                RecordFailure(
                    tx, ProviderSource, ProviderSource, new SourceFailure(SourceFailureKind.Unreachable, $"{outcome.Status}: {outcome.Detail}"), now,
                    DecisionKind.ProviderUnavailable);
            }
        }
        else if (tx.Sources.Get(ProviderSource) is { Failure: not null } failing)
        {
            Recovered(tx, failing, now);
        }

        // Every call, with no excerpt, in the transaction that records what its outcome changed.
        foreach (var call in outcome.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, LlmOperation.MatchMentions, call));
        }

        tx.Commit();
        return true;
    }

    private static IntakeResult Result(Excerpt excerpt, int suggestions, bool alreadySeen) =>
        new(excerpt.Id, excerpt.Status, excerpt.Candidate, suggestions, alreadySeen);

    // ---- Plans ----

    private static Plan Candidate(IStoreTransaction tx, PlanId id)
    {
        var plan = tx.Plans.Get(id) ?? throw new LoomCommandException($"There is no plan {id}.");
        return plan.Status == PlanStatus.Candidate
            ? plan
            : throw new LoomCommandException($"Plan {id} is {plan.Status.ToString().ToLowerInvariant()}, not a candidate; only a candidate can be confirmed, edited or rejected.");
    }

    private Plan Presented(IStoreTransaction tx, Plan plan)
    {
        if (plan.Status != PlanStatus.Candidate || plan.PresentedAt is not null)
        {
            return plan;
        }

        var now = _time.GetUtcNow();
        tx.Plans.MarkPresented(plan.Id, now);
        return plan with { PresentedAt = now };
    }

    // ---- Claims ----

    // The background claim, a poll's and a chat read's, inside the one-at-a-time section: the stored
    // excerpt is read again and claimed only while it is still pending, so that one analysed meanwhile, and released, is
    // not analysed a second time. A retry claims by its own rule: it may analyse a failed excerpt again.
    private Excerpt? ClaimPending(ExcerptId id)
    {
        using var tx = _store.Begin();
        return tx.Excerpts.Get(id) is { Status: ExcerptStatus.Pending } current && TryClaim(current.Id) ? current : null;
    }

    private bool TryClaim(ExcerptId excerpt)
    {
        lock (_claimedLock)
        {
            return _claimed.Add(excerpt);
        }
    }

    private bool IsClaimed(ExcerptId excerpt)
    {
        lock (_claimedLock)
        {
            return _claimed.Contains(excerpt);
        }
    }

    // ---- Meeting memory ----

    // Why the text of a meeting's excerpt is gone and it was not analysed.
    private const string MeetingDeleted = "its meeting was deleted before its analysis";

    // The subject-and-start half of the same meeting: the same subject, ignoring case and outer
    // spaces, and the same start, as an instant whatever its offset. The calendar event's half is HeldMeeting's.
    private static bool SameMeeting(Meeting held, string subject, DateTimeOffset start) =>
        string.Equals(held.Subject.Trim(), subject, StringComparison.OrdinalIgnoreCase) && held.Start == start;

    // The meeting loom already holds that is the same as this one: the one of
    // the same calendar event, or else the one of the same subject and start; null for none.
    private static Meeting? HeldMeeting(IStoreTransaction tx, Meeting meeting)
    {
        var held = tx.Meetings.List();
        return held.FirstOrDefault(m => meeting.EventId is { } eventId && string.Equals(m.EventId, eventId, StringComparison.Ordinal))
            ?? held.FirstOrDefault(m => SameMeeting(m, meeting.Subject, meeting.Start));
    }

    // Meeting memory's one way in, for a transcript pasted and for one read from Teams: the meeting with its passages, and the excerpt the extraction reads, pending, timed at the meeting's
    // end in the user's zone so that "tomorrow" is the day after the meeting. Null, with nothing kept, when loom already holds
    // the same meeting, so that it never doubles its passages or its candidate.
    private Excerpt? AddMeeting(IStoreTransaction tx, Meeting meeting, IReadOnlyList<Passage> passages, DateTimeOffset now)
    {
        if (HeldMeeting(tx, meeting) is not null)
        {
            return null;
        }

        var input = MeetingInput.Write(meeting.Subject, _settings.InUserZone(meeting.Start), meeting.Attendees, passages);
        var excerpt = new Excerpt(
            ExcerptId.New(), MeetingSource.Of(meeting.Id), SourceKind.Transcript, _settings.InUserZone(meeting.End ?? meeting.Start),
            MeetingContext(meeting), input, ContentHash(input), ExcerptStatus.Pending, null, now, null);
        tx.Meetings.Insert(meeting, passages);
        tx.Excerpts.Insert(excerpt);
        return excerpt;
    }

    private string AlreadyHeld(Meeting held) =>
        $"loom already holds this meeting, {held.Id} (\"{held.Subject}\", {FlyoutBuilder.When(held.Start, _settings)}). "
        + "Delete it with delete_meeting to give it again.";

    // The watch a transcript pasted with its event answers: refused, with nothing
    // kept or sent, for the event of a meeting loom holds (with that meeting's id), for an event loom does not watch, and for
    // a watch already answered or ended; a watch waiting or missing is answered by the paste.
    private TranscriptWatch WatchToPaste(IStoreTransaction tx, string eventId)
    {
        if (tx.Meetings.List().FirstOrDefault(m => string.Equals(m.EventId, eventId, StringComparison.Ordinal)) is { } held)
        {
            throw new LoomCommandException(AlreadyHeld(held));
        }

        var watch = tx.TranscriptWatches.Get(eventId) ?? throw new LoomCommandException(NotWatched(eventId));
        return watch.State is TranscriptWatchState.Waiting or TranscriptWatchState.Missing
            ? watch
            : throw new LoomCommandException(
                $"The transcript of \"{watch.Subject}\" is no longer awaited ({WatchWords(watch)}); give it without its event.");
    }

    // A watch as list_meetings gives it, its times in the user's zone, so that the panel's "Paste it" fills the form's wall-clock
    // fields from them as they are, and a session reads the user's hours.
    private TranscriptWatchSummary WatchSummary(TranscriptWatch watch) =>
        TranscriptWatches.Summary(watch) with { Start = _settings.InUserZone(watch.Start), End = _settings.InUserZone(watch.End) };

    private static string NotWatched(string? eventId) =>
        $"loom watches no transcript for the calendar event {eventId}: list_meetings gives the events of the transcripts it waits for.";

    private static string WatchWords(TranscriptWatch watch) => watch.State switch
    {
        TranscriptWatchState.Waiting => "loom is still waiting for it",
        TranscriptWatchState.Found => $"it was found in {SourceWords(watch.Source)}",
        TranscriptWatchState.NotOnline => "the meeting was not online",
        TranscriptWatchState.Missing => "it is missing",
        TranscriptWatchState.Skipped => "it was skipped",
        TranscriptWatchState.Pasted => "it was pasted",
        TranscriptWatchState.Cancelled => "the meeting was cancelled",
        _ => watch.State.ToString(),
    };

    // What a meeting's excerpt says it is, sent to the extraction as its context and shown as the source line of the candidate
    // made from it: the meeting's subject and start, as the cards write a time.
    private string MeetingContext(Meeting meeting) => $"meeting \"{meeting.Subject}\", {FlyoutBuilder.When(meeting.Start, _settings)}";

    private static MeetingSummary Summary(IStoreTransaction tx, Meeting meeting) => new(
        meeting.Id, meeting.Subject, meeting.Start, meeting.End, meeting.Attendees, meeting.Origin, tx.Meetings.PassageCount(meeting.Id),
        tx.Meetings.Decisions(meeting.Id).Count);

    // The decisions kept with a meeting, and those of its answers dropped because their quote is in no passage: what the
    // answers returned less what was kept.
    private static (int Kept, int Dropped) DecisionCounts(IStoreTransaction tx, MeetingId meeting)
    {
        var kept = tx.Meetings.Decisions(meeting).Count;
        var returned = tx.Excerpts.From(MeetingSource.Of(meeting)).SelectMany(e => tx.Analyses.Of(e.Id)).Sum(a => a.Result.Decisions.Count);
        return (kept, returned - kept);
    }

    // The decisions of an answer about a meeting that loom still holds, kept when their quote is found in one of its passages;
    // in the transaction that records the answer.
    private static void KeepDecisions(IStoreTransaction tx, Excerpt excerpt, ExtractionResult result)
    {
        if (result.Decisions.Count == 0 || MeetingSource.Meeting(excerpt.Source) is not { } meeting || tx.Meetings.Get(meeting) is null)
        {
            return;
        }

        tx.Meetings.AddDecisions(meeting, DecisionQuotes.Found(result.Decisions, tx.Meetings.Passages(meeting)));
    }

    // ---- Steps and decisions ----

    // A command on one pending or due step of a confirmed plan, confirmed in shadow mode or not: the step changed and its
    // event, then the plan settled in the same transaction.
    private Task<Plan> StepCommand(StepId id, PlanEventKind kind, Func<Step, Step> change, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var plan = StepChange(tx, id, kind, change);
            tx.Commit();
            return plan;
        }, cancellationToken);

    // A step command in the transaction given (see StepCommand), so that an answer on a step of the list records it.
    private Plan StepChange(IStoreTransaction tx, StepId id, PlanEventKind kind, Func<Step, Step> change)
    {
        var plan = tx.Plans.OfStep(id) is { Status: PlanStatus.Confirmed } found
            ? found
            : throw new LoomCommandException($"There is no step {id} in a confirmed plan; nothing was changed.");
        if (plan.Steps.Single(s => s.Id == id) is { State: StepState.Done or StepState.Dropped } ended)
        {
            throw new LoomCommandException($"Step {id} is {ended.State.ToString().ToLowerInvariant()}, which is final; nothing was changed.");
        }

        var now = _time.GetUtcNow();
        var changed = plan with { Steps = [.. plan.Steps.Select(s => s.Id == id ? change(s) : s)] };
        var settled = DueSteps.Settle(changed, tx.Decisions.Of(plan.Id), now, Occasion.Command, _settings.PollInterval);
        Save(tx, plan, settled, new PlanEvent(plan.Id, now, kind, null, null, id));
        return settled.Plan;
    }

    private static Decision FindDecision(IStoreTransaction tx, DecisionId id) =>
        tx.Decisions.Get(id) ?? throw new LoomCommandException($"There is no decision {id}.");

    // "Later" and its undoing: a change of disposition only, by compare-and-set on the disposition read.
    private Task<Decision> SetDisposition(
        DecisionId id, DecisionDisposition to, Func<Decision, bool> allowed, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var decision = FindDecision(tx, id);
            var changed = decision with
            {
                Disposition = to,
                DeferredAt = to == DecisionDisposition.Deferred ? _time.GetUtcNow() : decision.DeferredAt,
            };
            if (!allowed(decision) || !tx.Decisions.Update(changed, decision.Disposition))
            {
                throw new LoomCommandException(
                    $"Decision {id} is {decision.Disposition.ToString().ToLowerInvariant()}; it cannot become {to.ToString().ToLowerInvariant()}. Nothing was changed.");
            }

            tx.Commit();
            return changed;
        }, cancellationToken);

    private sealed record TrackerRead(IWorkTracker Tracker, IReadOnlyList<WatchedItem> Items, WatchedRead? Watched, TeamKeysRead? TeamKeys)
    {
        // Either question can fail, but both belong to the same poll of this tracker. When both fail, surface an immediate-notice failure if there is one.
        public SourceFailure? Failure => (TeamKeys?.Failure, Watched?.Failure) switch
        {
            (_, { } watched) when watched.Kind.IsConnectorGone() => watched,
            (var keys, var watched) => keys ?? watched,
        };
    }

    // The evaluation stage of a poll: every confirmed plan not yet complete, with what the trackers read applied
    // to its watched triggers, settled at the time the poll started, so that a step is late by when its poll started, not
    // by how long the poll took. A tracker's failures are counted on a source record keyed by its tracker id,
    // one per poll, and a read that failed changes no trigger.
    private bool Evaluate(DateTimeOffset startedAt, IReadOnlyList<TrackerRead> reads)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        var answers = new Dictionary<(string Tracker, WatchedItem Item), WatchedItemState>();
        foreach (var read in reads)
        {
            var record = new SourceKey(read.Tracker.Id);
            if (read.Failure is { } failure)
            {
                RecordFailure(tx, record, record, failure, now, noticeAfter: failure.Kind.IsConnectorGone() ? 1 : null);
            }
            else if (tx.Sources.Get(record) is { Failure: not null } failing)
            {
                Recovered(tx, failing, now);
            }

            if (read.TeamKeys is { Failure: null } keys)
            {
                tx.TeamKeys.Save(new TrackerTeamKeys(read.Tracker.Id, keys.Keys, now));
            }

            if (read.Watched is { Failure: null } watched)
            {
                foreach (var (item, state) in read.Items.Zip(watched.Items))
                {
                    answers[(read.Tracker.Id, item)] = state;
                }
            }
        }

        foreach (var plan in tx.Plans.List(PlanStatus.Confirmed).Where(p => !p.Complete))
        {
            var read = WatchedItems.Apply(plan, answers, startedAt);
            Save(tx, plan, DueSteps.Settle(read, tx.Decisions.Of(plan.Id), startedAt, Occasion.Poll, _settings.PollInterval));
        }

        tx.Commit();
        foreach (var read in reads)
        {
            if (read.TeamKeys is { Failure: null } keys && read.Tracker is ITeamKeys tracker)
            {
                tracker.UseTeamKeys(keys.Keys);
                _nextTeamKeysRead[tracker.Id] = _settings.NextStartOfDay(startedAt);
            }
        }

        return true;
    }

    // What the reference texts of a command's bindings name: a text equal to a reference of the plan,
    // or to the display form of what one resolved to, takes that resolution; any other is resolved through the trackers
    // from the excerpt's origin, outside the one-at-a-time section, as intake resolves. A work item's type's states
    // come from a trigger of the plan that holds them, or are asked. Anything that cannot be resolved fails the command
    // with the reason, before anything is changed.
    private async Task<BindingTargets> BindingTargetsAsync(
        Func<IStoreTransaction, Plan?> find, IReadOnlyList<ConditionBinding> bindings, CancellationToken cancellationToken)
    {
        List<(ReferenceKind Kind, string Text)> wanted =
        [
            .. bindings
                .SelectMany(b => new[] { (Kind: ReferenceKind.PullRequest, Text: b.PullRequest), (Kind: ReferenceKind.WorkItem, Text: b.WorkItem) })
                .Where(x => x.Text is not null)
                .Select(x => (x.Kind, x.Text!))
                .Distinct(),
        ];
        if (wanted.Count == 0)
        {
            return BindingTargets.None;
        }

        var (references, held, origin) = await OneAtATime(() =>
        {
            using var tx = _store.Begin();
            var plan = find(tx);
            return plan is null
                ? ([], [], null)
                : (plan.Steps.SelectMany(s => s.References).Where(r => r.Resolved is not null).ToList(),
                    plan.Steps.SelectMany(s => s.Triggers).OfType<WorkItemStateTrigger>().ToList(),
                    tx.Excerpts.Get(plan.Excerpt)?.Origin);
        }, cancellationToken);

        var targets = new Dictionary<(ReferenceKind, string), BindingTarget>();
        foreach (var (kind, text) in wanted)
        {
            var reference = references.FirstOrDefault(r =>
                    string.Equals(r.Text, text, StringComparison.Ordinal) || string.Equals(r.Resolved!.Display, text, StringComparison.OrdinalIgnoreCase))
                ?.Resolved;
            if (reference is null)
            {
                reference = await BindingReferenceAsync(origin, text, cancellationToken);
            }

            if (reference.Kind != kind)
            {
                throw new LoomCommandException(
                    $"\"{text}\" names {Named(reference.Kind)}, {reference.Display}, where {Named(kind)} was asked for; nothing was changed.");
            }

            targets[(kind, text)] = kind == ReferenceKind.PullRequest
                ? new BindingTarget(reference, [], null)
                : held.FirstOrDefault(t => t.Reference == reference) is { } trigger
                    ? new BindingTarget(reference, trigger.States, trigger.State)
                    : await StatesTargetAsync(reference, cancellationToken);
        }

        return new BindingTargets(targets);

        static string Named(ReferenceKind kind) => kind == ReferenceKind.PullRequest ? "a PR" : "a work item";
    }

    private async Task<ResolvedReference> BindingReferenceAsync(GitOrigin? origin, string text, CancellationToken cancellationToken)
    {
        List<ProviderCall> calls = [];
        try
        {
            var resolution = await ReferenceResolver.ResolveOneAsync(_workTrackers, origin, text, calls, cancellationToken);
            return resolution.Found ?? throw new LoomCommandException($"{resolution.Why} Nothing was changed.");
        }
        finally
        {
            await RecordTrackerCallsAsync(calls);
        }
    }

    // A work item a binding names, with its type's states as its tracker answers them.
    private async Task<BindingTarget> StatesTargetAsync(ResolvedReference workItem, CancellationToken cancellationToken)
    {
        var tracker = _workTrackers.FirstOrDefault(t => string.Equals(t.Id, workItem.Tracker, StringComparison.Ordinal))
            ?? throw new LoomCommandException($"{workItem.Tracker} is not a configured work tracker; nothing was changed.");
        var states = await tracker.StatesAsync(workItem, cancellationToken);
        await RecordTrackerCallsAsync(states.Calls);
        if (states.Failure is { } failure)
        {
            throw new LoomCommandException($"The states of {workItem.Display} could not be asked: {failure} Nothing was changed.");
        }

        return new BindingTarget(workItem, [.. states.States.Select(s => s.Name)], WatchedItems.Preselected(states.States));
    }

    // Writes a settled plan with its events, those of the change that caused the settling first, then the decisions it
    // opened and withdrew. A plan with no event and no step changed is not written. The decisions withdrawn were read in
    // this transaction, inside the one-at-a-time section, so their compare-and-set cannot fail.
    private static void Save(IStoreTransaction tx, Plan before, Settled settled, params PlanEvent[] cause)
    {
        IReadOnlyList<PlanEvent> events = [.. cause, .. settled.Events];
        if (events.Count > 0 || !before.Steps.SequenceEqual(settled.Plan.Steps))
        {
            tx.Plans.Update(settled.Plan, events);
        }

        foreach (var decision in settled.Opened)
        {
            tx.Decisions.Insert(decision);
        }

        foreach (var (decision, expected) in settled.Changed)
        {
            _ = tx.Decisions.Update(decision, expected);
        }
    }

    // ---- The calendar ----

    // The calendar present sees: none without a configured calendar, otherwise the last
    // read unless the calendar is not available now.
    private CalendarView CalendarNow(IStoreTransaction tx) =>
        _calendar is null ? CalendarView.Unavailable : MeetingHold.View(tx.Calendar.Last(), tx.Sources.Get(_calendar.Name)?.Failure);

    // A read or a probe recorded in one transaction with its calls. A read replaces the last one and ends any
    // failure, withdrawing its notice; a failure counts on the calendar's own record, and "not available" raises its notice
    // at once, since it is an answer, not a hiccup. A probe that failed carries no window: whatever stopped it,
    // the calendar stays not available until a read succeeds, so that the hold never comes back on the last read meanwhile.
    private bool CommitCalendar(ICalendarSource calendar, CalendarRead read, (DateTimeOffset From, DateTimeOffset Until)? window)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        _lastCalendarFailed = read.Failure is not null;
        if (read.Failure is { } failed)
        {
            var failure = window is null ? failed with { Kind = SourceFailureKind.NotAvailable } : failed;
            RecordFailure(tx, calendar.Name, calendar.Name, failure, now, noticeAfter: failure.Kind.IsConnectorGone() ? 1 : null);
        }
        else if (window is { } covered)
        {
            // The last read is the only place its meetings that ended after the last poll are known (the computer asleep or
            // off before the next poll, and this read of a new day): their watches open now, as that poll would have opened
            // them, and follow this read below.
            if (_transcripts is { } transcripts && tx.Sources.Get(transcripts.Name)?.BaselinedAt is { } firstStart)
            {
                OpenEndedWatches(tx, firstStart, now, now);
            }

            tx.Calendar.Replace(new CalendarSnapshot(now, covered.From, covered.Until, [.. read.Events.OrderBy(e => e.Start)]));
            Recovered(tx, tx.Sources.Get(calendar.Name) ?? new SourceRecord(calendar.Name, calendar.Name, null, null, 0, null), now);
            FollowMeetings(tx, read.Events, covered, now);
            FollowWatches(tx, read.Events, covered, now);
        }

        foreach (var call in read.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, LlmOperation.ReadCalendar, call));
        }

        tx.Commit();
        return true;
    }

    // Every meeting trigger not yet latched of a pending step follows what today's read says of its meeting: moved, it waits on the new end; cancelled, or gone from a read covering its
    // start, the step waits on the condition again, with the meeting's subject in its text, asked in the digest. Settled as a
    // command is, so that a condition back opens its "it happened?" and nothing else latches here.
    private void FollowMeetings(IStoreTransaction tx, IReadOnlyList<CalendarEvent> events, (DateTimeOffset From, DateTimeOffset Until) window, DateTimeOffset now)
    {
        foreach (var plan in tx.Plans.List(PlanStatus.Confirmed).Where(p => !p.Complete))
        {
            var followed = plan with
            {
                Steps =
                [
                    .. plan.Steps.Select(s => s.State != StepState.Pending ? s : s with
                    {
                        Triggers = [.. s.Triggers.Select(t => t is MeetingTrigger meeting ? Meetings.Follow(meeting, events, window.From, window.Until) : t)],
                    }),
                ],
            };
            if (!followed.Steps.SequenceEqual(plan.Steps))
            {
                Save(tx, plan, DueSteps.Settle(followed, tx.Decisions.Of(plan.Id), now, Occasion.Command, _settings.PollInterval));
            }
        }
    }

    // ---- Meeting transcripts (two sources) ----

    // The transcript watches of one poll: the meetings of the
    // calendar's last read whose end has passed are watched, then each waiting watch whose end has passed is tried once on the
    // source it holds, one read at a time, outside the one-at-a-time section as a feed's read is, and its answer committed at
    // once; then the other source of each watch that went missing under "ask" is checked, and the checks that failed at an
    // earlier poll are made again. A source that answers its connector gone is not asked again in this poll: the calendar's
    // connector pauses the Teams watches until the calendar's probe brings them back; another source's absence lets their
    // grace period run, and its adapter is asked again at the next poll.
    private async Task WatchTranscriptsAsync(ICalendarSource calendar, ITranscriptSource transcripts, DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        var (due, again, calendarGone) = await OneAtATime(() => OpenWatches(calendar, transcripts, startedAt), cancellationToken);
        var poll = new TranscriptPoll(calendarGone ? [TranscriptService.Teams] : []);
        foreach (var watch in due)
        {
            if (poll.Gone.Contains(watch.Source) || TranscriptSource(watch.Source) is not { } source)
            {
                await OneAtATime(() => CommitAbsent(watch.Event, poll), CancellationToken.None);
                continue;
            }

            var read = await source.ReadAsync(TranscriptWatches.Watched(watch), cancellationToken);

            // The read is paid for: it is recorded even if the caller cancels while waiting for the section.
            await OneAtATime(() => CommitTry(calendar, watch.Source, source, watch.Event, read, poll), CancellationToken.None);
        }

        foreach (var watch in poll.ToCheck.Concat(again.Where(w => !poll.ToCheck.Any(c => c.Event == w.Event))))
        {
            if (TranscriptWatches.Untried(watch) is not { } other || poll.Gone.Contains(other) || TranscriptSource(other) is not { } source)
            {
                continue;
            }

            var check = await source.CheckAsync(TranscriptWatches.Watched(watch), cancellationToken);
            await OneAtATime(() => CommitCheck(calendar, other, source, watch.Event, check, poll), CancellationToken.None);
        }
    }

    // What one poll of the watches learns as it goes: the sources whose connector answered gone, not asked again until the
    // next poll, and the watches that went missing under "ask", whose other source is checked once the tries are done.
    private sealed record TranscriptPoll(HashSet<TranscriptService> Gone)
    {
        public List<TranscriptWatch> ToCheck { get; } = [];
    }

    // The source registered for a service, or null: Teams with the calendar, Fireflies when the host registers it.
    private ITranscriptSource? TranscriptSource(TranscriptService service) =>
        service == TranscriptService.Fireflies ? _fireflies : _transcripts;

    // The source a watch opens on: the primary one, Teams when the primary one is not registered.
    private TranscriptService OpeningSource =>
        TranscriptSource(_settings.TranscriptPrimary) is null ? TranscriptService.Teams : _settings.TranscriptPrimary;

    // The operation a source's calls are recorded under.
    private static LlmOperation ReadOperation(TranscriptService service) =>
        service == TranscriptService.Fireflies ? LlmOperation.ReadFireflies : LlmOperation.ReadTranscript;

    // Whether a watch's other source can be moved to or checked in this poll: registered, and its connector not known to be
    // gone, the calendar's for Teams.
    private bool OtherOpen(TranscriptWatch watch, TranscriptPoll poll) =>
        TranscriptWatches.Untried(watch) is { } other && TranscriptSource(other) is not null && !poll.Gone.Contains(other);

    // Opens the watches of the meetings ended since the transcripts' first start and not watched yet, and gives the watches to
    // try now, the earliest end first, the missing ones whose failed check is made again, and whether the calendar's
    // connector is gone, which keeps the Teams watches from being tried. The first start is the first poll that has the
    // transcripts, kept as the baseline of their own record: a store polled before the transcripts existed fetches none of
    // the meetings ended before it.
    private (List<TranscriptWatch> Due, List<TranscriptWatch> Again, bool CalendarGone) OpenWatches(
        ICalendarSource calendar, ITranscriptSource transcripts, DateTimeOffset startedAt)
    {
        using var tx = _store.Begin();
        var record = tx.Sources.Get(transcripts.Name);
        if (record?.BaselinedAt is not { } firstStart)
        {
            firstStart = startedAt;
            tx.Sources.Save((record ?? new SourceRecord(transcripts.Name, transcripts.Name, null, null, 0, null)) with { BaselinedAt = firstStart });
        }

        OpenEndedWatches(tx, firstStart, startedAt, _time.GetUtcNow());
        var calendarGone = ConnectorGone(tx, calendar.Name);
        var watches = tx.TranscriptWatches.List();
        List<TranscriptWatch> due =
        [
            .. watches.Where(w => TranscriptWatches.Due(w, startedAt) && !(calendarGone && OnCalendarsConnector(w.Source))).OrderBy(w => w.End),
        ];
        List<TranscriptWatch> again =
        [
            .. watches.Where(w => _checksAgain.Contains(w.Event) && TranscriptWatches.CheckAgain(w, startedAt, _settings.TranscriptGrace)),
        ];
        _checksAgain.IntersectWith(again.Select(w => w.Event));
        tx.Commit();
        return (due, again, calendarGone);
    }

    // Opens, at now, the watches of the calendar's last read whose meetings hold, ended by endedBy and after the transcripts'
    // first start, and are not watched yet: at a poll, and at a read about to replace it.
    // Each opens on the primary source of the moment.
    private void OpenEndedWatches(IStoreTransaction tx, DateTimeOffset firstStart, DateTimeOffset endedBy, DateTimeOffset now)
    {
        foreach (var meeting in TranscriptWatches.ToOpen(tx.Calendar.Last(), firstStart, endedBy, e => tx.TranscriptWatches.Get(e) is not null))
        {
            tx.TranscriptWatches.Insert(TranscriptWatches.Opened(meeting, OpeningSource, now));
        }
    }

    // One try's answer: its calls
    // recorded under the source's operation; the connector gone recorded where its source's absence is kept and the watch
    // left to that rule; any other failure counted on the source's own record and as a try of the watch; a transcript found
    // put in meeting memory, pending its extraction, unless loom holds the same meeting. A watch answered by the user while it
    // was read takes nothing from the try.
    private bool CommitTry(
        ICalendarSource calendar, TranscriptService service, ITranscriptSource source, string eventId, TranscriptRead read, TranscriptPoll poll)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        foreach (var call in read.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, ReadOperation(service), call));
        }

        var watch = tx.TranscriptWatches.Get(eventId) is { State: TranscriptWatchState.Waiting } waiting && waiting.Source == service ? waiting : null;
        if (read.Failure is { } gone && Absence(service, gone.Kind))
        {
            SourceGone(tx, calendar, service, source, gone, asOther: watch?.MovedAt is not null, now);
            poll.Gone.Add(service);
            if (watch is not null && !OnCalendarsConnector(service))
            {
                Update(tx, watch, TranscriptWatches.Absent(watch, now, _settings.TranscriptGrace, _settings.WhenTranscriptMissing, OtherOpen(watch, poll)), poll);
            }

            tx.Commit();
            return true;
        }

        if (read.Failure is { } failed)
        {
            RecordFailure(tx, source.Name, source.Name, failed, now, noticeAfter: failed.Kind == SourceFailureKind.NotReadOnly ? 1 : null);
        }
        else
        {
            Recovered(tx, tx.Sources.Get(source.Name) ?? new SourceRecord(source.Name, source.Name, null, null, 0, null), now);
        }

        if (watch is not null)
        {
            Update(tx, watch, Answered(tx, watch, read, now, OtherOpen(watch, poll)), poll);
        }

        tx.Commit();
        return false;
    }

    // A watch whose source is known gone in this poll, or not registered:
    // the calendar's connector pauses it, as it was; any other source's absence is applied with no call and no try counted.
    private bool CommitAbsent(string eventId, TranscriptPoll poll)
    {
        using var tx = _store.Begin();
        if (tx.TranscriptWatches.Get(eventId) is { State: TranscriptWatchState.Waiting } watch && !OnCalendarsConnector(watch.Source))
        {
            var now = _time.GetUtcNow();
            Update(tx, watch, TranscriptWatches.Absent(watch, now, _settings.TranscriptGrace, _settings.WhenTranscriptMissing, OtherOpen(watch, poll)), poll);
        }

        tx.Commit();
        return true;
    }

    // Whether a source reads through the calendar's connector, Microsoft 365, whose absence is the calendar's: Teams. Fireflies has its own connector and record.
    private static bool OnCalendarsConnector(TranscriptService service) => service == TranscriptService.Teams;

    // Whether a try's failure says its source is absent rather than that the try failed. On the calendar's connector both
    // kinds of "connector gone" pause the watches. On another connector only "not available" does: a
    // call stopped because the connector offered a write tool is the guard refusing that call, whose deny list is read
    // again at the next one, so the try counts as failed and is retried, noticed at once, instead of ending the watch as if
    // the source had none.
    private static bool Absence(TranscriptService service, SourceFailureKind kind) =>
        OnCalendarsConnector(service) ? kind.IsConnectorGone() : kind == SourceFailureKind.NotAvailable;

    // A watch's new state stored, and queued for its other source's check when it just went missing under "ask".
    private void Update(IStoreTransaction tx, TranscriptWatch before, TranscriptWatch after, TranscriptPoll poll)
    {
        if (after == before)
        {
            return;
        }

        tx.TranscriptWatches.Update(after);
        if (TranscriptWatches.ToCheck(before, after, _settings.WhenTranscriptMissing) && OtherOpen(after, poll))
        {
            poll.ToCheck.Add(after);
        }
    }

    // One check's answer: its calls recorded under the source's
    // operation; the answer kept on the watch while it is still missing on its first source; a failure other than the
    // connector gone counted on the source's own record and the check made again at the next polls; the connector gone
    // recorded where its source's absence is kept, and not asked again.
    private bool CommitCheck(
        ICalendarSource calendar, TranscriptService service, ITranscriptSource source, string eventId, TranscriptCheck check, TranscriptPoll poll)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        foreach (var call in check.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, ReadOperation(service), call));
        }

        _checksAgain.Remove(eventId);
        if (check.Failure is { } gone && gone.Kind.IsConnectorGone())
        {
            SourceGone(tx, calendar, service, source, gone, asOther: true, now);
            poll.Gone.Add(service);
        }
        else if (check.Failure is { } failed)
        {
            RecordFailure(tx, source.Name, source.Name, failed, now);
            _checksAgain.Add(eventId);
        }
        else
        {
            Recovered(tx, tx.Sources.Get(source.Name) ?? new SourceRecord(source.Name, source.Name, null, null, 0, null), now);
            if (tx.TranscriptWatches.Get(eventId) is { State: TranscriptWatchState.Missing, MovedAt: null } watch && watch.OtherAnswer != check.Answer)
            {
                tx.TranscriptWatches.Update(watch with { OtherAnswer = check.Answer });
            }
        }

        tx.Commit();
        return true;
    }

    // A source's connector gone: the Microsoft 365
    // connector's is the calendar's, recorded on its record with its notice at once, the calendar's probe bringing it back;
    // another source's is recorded on its own record with its notice at once, except "not available" while it is the other
    // source, which is no failure. The stop of the read-only guard is noticed in either role.
    private void SourceGone(
        IStoreTransaction tx, ICalendarSource calendar, TranscriptService service, ITranscriptSource source, SourceFailure gone, bool asOther, DateTimeOffset now)
    {
        if (OnCalendarsConnector(service))
        {
            _lastCalendarFailed = true;
            RecordFailure(tx, calendar.Name, calendar.Name, gone, now, noticeAfter: 1);
        }
        else if (!(asOther && gone.Kind == SourceFailureKind.NotAvailable))
        {
            RecordFailure(tx, source.Name, source.Name, gone, now, noticeAfter: 1);
        }
    }

    // What a try's answer makes of a waiting watch. A transcript whose text holds no one speaking is taken as none yet.
    private TranscriptWatch Answered(IStoreTransaction tx, TranscriptWatch watch, TranscriptRead read, DateTimeOffset now, bool otherOpen)
    {
        var passages = read.Outcome == TranscriptReadOutcome.Found ? TranscriptWatches.Passages(read.Transcripts) : [];
        if (read.Outcome != TranscriptReadOutcome.Found || passages.Count == 0)
        {
            var outcome = read.Outcome == TranscriptReadOutcome.Found ? TranscriptReadOutcome.NotYet : read.Outcome;
            return TranscriptWatches.Tried(watch, outcome, now, _settings.TranscriptGrace, _settings.WhenTranscriptMissing, otherOpen);
        }

        var tried = TranscriptWatches.Tried(watch, TranscriptReadOutcome.Found, now, _settings.TranscriptGrace, _settings.WhenTranscriptMissing, otherOpen);
        var meeting = TranscriptWatches.Meeting(watch, now);
        var kept = AddMeeting(tx, meeting, passages, now) is null ? HeldMeeting(tx, meeting)!.Id : meeting.Id;
        return TranscriptWatches.Closed(tried, TranscriptWatchState.Found, now, kept);
    }

    // Whether a source's record says its connector is gone.
    private static bool ConnectorGone(IStoreTransaction tx, SourceKey source) =>
        tx.Sources.Get(source)?.Failure is { } failure && failure.Kind.IsConnectorGone();

    // Every waiting watch follows what a read of the calendar says of its meeting: moved, it waits for the new end; cancelled, or gone from a read covering its start, it ends with no notice.
    private static void FollowWatches(IStoreTransaction tx, IReadOnlyList<CalendarEvent> events, (DateTimeOffset From, DateTimeOffset Until) window, DateTimeOffset now)
    {
        foreach (var watch in tx.TranscriptWatches.List().Where(w => w.State == TranscriptWatchState.Waiting))
        {
            var followed = TranscriptWatches.Follow(watch, events, window.From, window.Until, now);
            if (!ReferenceEquals(followed, watch))
            {
                tx.TranscriptWatches.Update(followed);
            }
        }
    }

    // ---- Teams chats ----

    // A read that failed before any chat was read: its calls recorded, nothing moved, the failure counted.
    private bool CommitChatsFailed(IChatSource chats, SourceFailure failure, IReadOnlyList<ProviderCall> calls)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        AddChatCalls(tx, calls, now);
        ChatsFailed(tx, chats, failure, now);
        tx.Commit();
        return true;
    }

    // The connector gone is an answer, not a hiccup, so it raises its notice at once: on the calendar's record
    // while the calendar is read, whose probe then brings the chats back, else on the chats' own. Any other
    // failure counts on the chats' record, its notice after three reads in a row.
    private void ChatsFailed(IStoreTransaction tx, IChatSource chats, SourceFailure failure, DateTimeOffset now)
    {
        if (!failure.Kind.IsConnectorGone())
        {
            RecordFailure(tx, chats.Name, chats.Name, failure, now);
        }
        else if (_calendar is { } calendar)
        {
            _lastCalendarFailed = true;
            RecordFailure(tx, calendar.Name, calendar.Name, failure, now, noticeAfter: 1);
        }
        else
        {
            RecordFailure(tx, chats.Name, chats.Name, failure, now, noticeAfter: 1);
        }
    }

    // The first read, and the first after a switch-off: every chat found starts at its newest message,
    // none is read, and the chats' search starts from this read.
    private bool CommitChatsStarted(IChatSource chats, IReadOnlyList<ChatHit> hits, DateTimeOffset startedAt, IReadOnlyList<ProviderCall> calls)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        AddChatCalls(tx, calls, now);
        foreach (var chat in hits.GroupBy(h => h.ChatId, StringComparer.Ordinal))
        {
            var key = ChatReading.Key(chat.Key);
            var before = tx.Sources.Get(key) ?? new SourceRecord(key, chats.Name, null, null, 0, null);
            var newest = chat.Max(h => h.Id);
            if (!(ChatReading.LastOf(before.Watermark) >= newest))
            {
                tx.Sources.Save(before with { Watermark = ChatReading.Last(newest) });
            }
        }

        var record = tx.Sources.Get(chats.Name) ?? new SourceRecord(chats.Name, chats.Name, null, null, 0, null);
        // The start of this reading of the chats: a message of the user sent before it is never new.
        Recovered(tx, record with { Watermark = ChatReading.Start(startedAt), BaselinedAt = startedAt, SwitchedOffAt = null }, now);
        tx.Commit();
        return true;
    }

    // One chat call's answer: its call recorded; read, the chat's excerpt written from its listing and its
    // new messages, unless the same excerpt is already held, and its watermark moved to the user's last message in it. A chat
    // whose call failed keeps its watermark, and nothing else changes. Returns the excerpt written, if any.
    private Excerpt? CommitChat(IChatSource chats, ChatUser user, ChatNews chat, ChatRead answer)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        AddChatCalls(tx, answer.Calls, now);
        if (answer.Failure is not null)
        {
            tx.Commit();
            return null;
        }

        var key = ChatReading.Key(chat.ChatId);
        var before = tx.Sources.Get(key) ?? new SourceRecord(key, chats.Name, null, null, 0, null);
        Excerpt? written = null;

        // The user's messages the search has not found yet are new too, as their preview.
        var news = chat.Hits.Select(h => h.Id)
            .Concat(ChatReading.Unsearched(
                answer.Listing, writer => IsChatUser(writer, user), ChatReading.LastOf(before.Watermark), tx.Sources.Get(chats.Name)?.BaselinedAt))
            .ToHashSet();
        var lines = ChatReading.Lines(answer.Listing, answer.Messages, news, _settings.InUserZone);
        if (lines.Count > 0)
        {
            var text = ChatInput.Write(lines);
            // Same words at the same time of day can be different messages.
            var ids = string.Join(',', news.Order().Select(id => id.ToString(CultureInfo.InvariantCulture)));
            var hash = ContentHash(ids + "\n" + text);
            if (tx.Excerpts.Find(key, hash) is null)
            {
                var name = ChatReading.Name(chat.ChatId, answer.Listing, writer => IsChatUser(writer, user), tx.Calendar.Last());
                written = new Excerpt(
                    ExcerptId.New(), key, SourceKind.Chat, lines.Last(l => l.New).Time, name, text, hash, ExcerptStatus.Pending, null, now, null);
                tx.Excerpts.Insert(written);
            }
        }

        tx.Sources.Save(before with { Watermark = ChatReading.Last(news.Max()) });
        tx.Commit();
        return written;
    }

    // The end of a read: the chats' search starts next from the oldest new message of a chat left waiting by
    // the cap or whose call failed, so that none is lost, else from this read; one failure counted for the read whatever
    // the number of chats that failed, and a read with none ends the failures and withdraws their notice.
    private bool CommitChatsRead(IChatSource chats, DateTimeOffset startedAt, IReadOnlyList<ChatNews> left, SourceFailure? failure)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        var start = left.Count > 0 ? left.Min(c => c.Oldest) : startedAt;
        var record = (tx.Sources.Get(chats.Name) ?? new SourceRecord(chats.Name, chats.Name, null, null, 0, null)) with { Watermark = ChatReading.Start(start) };
        tx.Sources.Save(record);
        if (failure is not null)
        {
            ChatsFailed(tx, chats, failure, now);
        }
        else
        {
            Recovered(tx, record, now);
        }

        tx.Commit();
        return true;
    }

    // Every call of a chat read, with no excerpt.
    private static void AddChatCalls(IStoreTransaction tx, IEnumerable<ProviderCall> calls, DateTimeOffset now)
    {
        foreach (var call in calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, LlmOperation.ReadChats, call));
        }
    }

    // A writer of a chat's listing who is the user: by the name the connector gives the user, or the name loom knows, each
    // given name first, since Teams writes "Surname, Name".
    private bool IsChatUser(string writer, ChatUser user) =>
        string.Equals(ChatReading.Person(writer), ChatReading.Person(user.DisplayName), StringComparison.OrdinalIgnoreCase)
        || string.Equals(ChatReading.Person(writer), ChatReading.Person(_settings.UserName), StringComparison.OrdinalIgnoreCase);

    // The reads for a person: one per step whose line waits on a meeting
    // with someone no event of today showed, from now to seven days ahead, through the connector's attendee filter, outside
    // the one-at-a-time section as a calendar read is; then the meetings found are asked about in the digest. A read that
    // fails counts as the calendar's failure and is made again at the next poll; while the calendar is not available none is
    // made.
    private async Task FindMeetingsAsync(ICalendarSource calendar, CancellationToken cancellationToken)
    {
        var wanted = await OneAtATime(() => MeetingsToFind(calendar), cancellationToken);
        foreach (var (step, filter) in wanted)
        {
            var now = _time.GetUtcNow();
            var read = await calendar.ReadWithAsync(filter, now, now + Meetings.ReadAhead, cancellationToken);

            // The read is paid for: it is recorded even if the caller cancels while waiting for the section.
            await OneAtATime(() => CommitMeetingsFound(calendar, step, read), CancellationToken.None);
        }
    }

    // The steps still waiting for a read for a person, each with the filter of that read; none while the calendar is not
    // available. A step that no longer waits for one (done or dropped, its condition answered or bound to something else, or
    // a name that gives no filter the read can quote) stops waiting, in the same transaction, and is never read for.
    private List<(StepId Step, string Filter)> MeetingsToFind(ICalendarSource calendar)
    {
        using var tx = _store.Begin();
        if (ConnectorGone(tx, calendar.Name))
        {
            return [];
        }

        var people = tx.People.List();
        var wanted = new List<(StepId Step, string Filter)>();
        foreach (var plan in tx.Plans.List(PlanStatus.Confirmed).Where(p => p.Steps.Any(s => s.FindMeetingWith is not null)))
        {
            var steps = plan.Steps
                .Select(s => s.FindMeetingWith is { } person && (MeetingCondition(s) is null || Meetings.Filter(person, people) is null)
                    ? s with { FindMeetingWith = null }
                    : s)
                .ToList();
            if (!steps.SequenceEqual(plan.Steps))
            {
                tx.Plans.Update(plan with { Steps = steps }, []);
            }

            wanted.AddRange(steps.Where(s => s.FindMeetingWith is not null).Select(s => (s.Id, Meetings.Filter(s.FindMeetingWith!, people)!)));
        }

        tx.Commit();
        return wanted;
    }

    // A read for a person recorded in one transaction with its calls: a failure as a read of the calendar's, the
    // step still waiting for it; an answer ends the calendar's failure, opens "is it this meeting?" about the step when it
    // found meetings with that person, and the step no longer waits for a read, whatever it found. A step that stopped
    // waiting during the read is left as it is.
    private bool CommitMeetingsFound(ICalendarSource calendar, StepId stepId, CalendarRead read)
    {
        using var tx = _store.Begin();
        var now = _time.GetUtcNow();
        foreach (var call in read.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, LlmOperation.ReadCalendar, call));
        }

        if (read.Failure is { } failure)
        {
            RecordFailure(tx, calendar.Name, calendar.Name, failure, now, noticeAfter: failure.Kind.IsConnectorGone() ? 1 : null);
        }
        else
        {
            if (tx.Sources.Get(calendar.Name) is { Failure: not null } failing)
            {
                Recovered(tx, failing, now);
            }

            if (tx.Plans.OfStep(stepId) is { Status: PlanStatus.Confirmed } plan
                && plan.Steps.Single(s => s.Id == stepId) is { FindMeetingWith: { } person } step
                && MeetingCondition(step) is { } condition)
            {
                var found = Meetings.With(person, tx.People.List(), read.Events, now);
                if (found.Count > 0)
                {
                    tx.Decisions.Insert(MeetingQuestion.Ask(plan.Id, stepId, condition, found, now));
                }

                tx.Plans.Update(plan with { Steps = [.. plan.Steps.Select(s => s.Id == stepId ? s with { FindMeetingWith = null } : s)] }, []);
            }
        }

        tx.Commit();
        return true;
    }

    // The condition a step's read for a person is about: its first condition not yet latched whose text is a meeting clause
    // naming that person, while the step is pending; null otherwise.
    private static UserAssertedTrigger? MeetingCondition(Step step) =>
        step is { State: StepState.Pending, FindMeetingWith: { } person }
            ? step.Triggers.OfType<UserAssertedTrigger>()
                .FirstOrDefault(t => t.LatchedAt is null && string.Equals(Capture.MeetingWith(t.Text), person, StringComparison.Ordinal))
            : null;

    // ---- The tray ----

    // The decisions not yet answered nor withdrawn, oldest first, with the stale mark derived now.
    private IReadOnlyList<Decision> LiveDecisions(IStoreTransaction tx, DateTimeOffset now) =>
        [.. tx.Decisions.List().Where(DueSteps.Live).Select(d => d with { Stale = Present.IsStale(d, now, _settings.StaleAfter) })];

    // The present function run on the state now, with every text the tray shows, or null for nothing.
    private Flyout? FlyoutNow(IStoreTransaction tx, IReadOnlyList<Decision> decisions)
    {
        var (lastShownAt, lastDigest) = TrayReports.Last(tx.Noise);
        var calendar = CalendarNow(tx);
        var input = new PresentInput(_time.GetUtcNow(), decisions, PanelItems(tx), calendar, lastShownAt, lastDigest, _settings);
        if (Present.Flyout(input) is not { } presentation)
        {
            return null;
        }

        var flyout = FlyoutBuilder.Build(presentation, decisions, calendar, tx, _registeredWords, _pages, _settings);
        var since = _settings.LatestDigestTime(_time.GetUtcNow());
        return flyout with { Answered = AnsweredCards.OnFlyout(flyout, decisions, since, tx, _registeredWords, _pages, _settings) };
    }

    // The plans confirmed in shadow mode still waiting to be confirmed again.
    private static IEnumerable<Plan> ShadowPlans(IStoreTransaction tx) =>
        tx.Plans.List(PlanStatus.Confirmed).Where(p => p.ConfirmedInShadowMode && p.Steps.Any(s => s.State == StepState.Pending));

    // What the digest lists that is not a decision, each with when it entered the panel.
    private static IReadOnlyList<DigestItem> PanelItems(IStoreTransaction tx) =>
    [
        .. tx.Plans.List(PlanStatus.Candidate).Select(p => new DigestItem(DigestItemKind.Candidate, p.Id.ToString(), p.CreatedAt)),
        .. ShadowPlans(tx).Select(p => new DigestItem(DigestItemKind.ShadowPlan, p.Id.ToString(), p.CreatedAt)),
        .. tx.Excerpts.List(ExcerptStatus.NotAnalysed).Select(e => new DigestItem(DigestItemKind.ExcerptNotAnalysed, e.Id.ToString(), e.AddedAt)),
    ];

    // One report of the tray, in one transaction.
    private Task<bool> TrayReport(Action<IStoreTransaction> report, CancellationToken cancellationToken) =>
        OneAtATime(() =>
        {
            using var tx = _store.Begin();
            report(tx);
            tx.Commit();
            return true;
        }, cancellationToken);

    // ---- One at a time ----

    private async Task<T> OneAtATime<T>(Func<T> body, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            return body();
        }
        finally
        {
            _oneAtATime.Release();
        }
    }
}

/// <summary>The ports the application is opened with.</summary>
/// <param name="Store">The store.</param>
/// <param name="Extract">The extraction.</param>
/// <param name="Time">The clock.</param>
/// <param name="Feeds">The polled sources, read in this order by every poll; null or empty when only pasted text comes in.</param>
/// <param name="WorkTrackers">
/// The work trackers references are resolved through, and the
/// watched PRs and work items read through, one per configured credential; null or empty when none
/// is configured, and then every reference stays unresolved and nothing is watched.
/// </param>
/// <param name="MatchMentions">
/// The match operation, which checks new mentions against the conditions bound to mentions, one call
/// per poll; null when none is configured, and then the mentions are kept and nothing is checked.
/// </param>
/// <param name="SwitchedOff">
/// The feeds the configuration switches off (<c>Sources:ClaudeCode:Enabled</c>), not among
/// <paramref name="Feeds"/>: each poll marks their records switched off, so that a feed on again starts from its baseline.
/// Null or empty when every feed is on.
/// </param>
/// <param name="Calendar">
/// The user's calendar, read by <see cref="LoomApp.ReadCalendarAsync"/>; null when none is configured, and then
/// the meeting hold is inactive.
/// </param>
/// <param name="Transcripts">
/// The Teams transcripts of the meetings of the calendar read, read by each poll for the watches open;
/// null when none is configured, and then no meeting is watched.
/// </param>
/// <param name="AnswerRecall">The Answer recall operation of <c>recall</c>, or null for none.</param>
/// <param name="RewriteQuestion">
/// The Rewrite question operation, which gives <c>recall</c> search terms before it searches, or
/// null for none: then recall searches on the question's own terms and says the rewrite is unavailable.
/// </param>
/// <param name="TranscriptFiles">
/// The reader of transcript files for <c>add_transcript_file</c> and the panel's files, or null
/// for none, and then a file is refused.
/// </param>
/// <param name="Chats">
/// The user's Teams chats, read by <see cref="LoomApp.ReadChatsAsync"/> on their own schedule; null when
/// they are never read (<c>Chats:ReadEveryMinutes</c> 0).
/// </param>
/// <param name="Fireflies">
/// The Fireflies transcripts of the meetings of the calendar read, the transcript watch's second source beside
/// <paramref name="Transcripts"/>; null when none is configured, and then no watch moves to it.
/// </param>
public sealed record LoomPorts(
    IStore Store,
    IExtractOperation Extract,
    TimeProvider Time,
    IReadOnlyList<ISourceFeed>? Feeds = null,
    IReadOnlyList<IWorkTracker>? WorkTrackers = null,
    IMatchMentionsOperation? MatchMentions = null,
    IReadOnlyList<SourceKey>? SwitchedOff = null,
    ICalendarSource? Calendar = null,
    ITranscriptSource? Transcripts = null,
    IAnswerRecallOperation? AnswerRecall = null,
    IRewriteQuestionOperation? RewriteQuestion = null,
    ITranscriptFiles? TranscriptFiles = null,
    IChatSource? Chats = null,
    ITranscriptSource? Fireflies = null);

/// <summary>Per-user settings the core needs.</summary>
/// <param name="UserName">The user's name as it appears in sources; the extraction turns this person's commitments into steps.</param>
/// <param name="TimeZone">The user's time zone.</param>
/// <param name="StartOfDay">The local time a step due on a date becomes due.</param>
public sealed record LoomSettings(string UserName, TimeZoneInfo TimeZone, TimeOnly StartOfDay)
{
    /// <summary>
    /// The interval between two polls, as the daemon runs them (Lifecycle). A time trigger latched by a poll
    /// that started more than one interval after its instant marks its step late.
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The grouping window: after a flyout showed something new, what becomes due is held until this much time
    /// has passed, then shown together.
    /// </summary>
    public TimeSpan GroupingWindow { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// The local times a digest is due every day; null for the default, the start of day and
    /// 14:00; never empty.
    /// </summary>
    public IReadOnlyList<TimeOnly>? DigestTimes { get; init; }

    /// <summary>
    /// How often the calendar is read while an event of today is still to end;
    /// <c>Calendar:ReadEveryMinutes</c>, 30 by default.
    /// </summary>
    public TimeSpan CalendarReadEvery { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long after a meeting's end its transcript is awaited before it is reported missing: the setting <c>Transcripts:GraceMinutes</c>, 60 minutes by default.
    /// </summary>
    public TimeSpan TranscriptGrace { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// The source a transcript watch tries first: the setting
    /// <c>Transcripts:Primary</c>, Teams by default.
    /// </summary>
    public TranscriptService TranscriptPrimary { get; init; } = TranscriptService.Teams;

    /// <summary>
    /// What loom does when the first source has no transcript after the grace period: the setting <c>Transcripts:WhenMissing</c>, by default <see cref="TranscriptWhenMissing.Ask"/>.
    /// </summary>
    public TranscriptWhenMissing WhenTranscriptMissing { get; init; } = TranscriptWhenMissing.Ask;

    /// <summary>How long after it was deferred a decision is marked stale.</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// The consecutive failed reads of a source, or polls with the provider unavailable, after which loom tells the user
    /// once.
    /// </summary>
    public int NoticeAfterFailures { get; init; } = 3;

    /// <summary>
    /// What a line written down with no date and no trigger does: the setting
    /// <c>QuickAdd:NoDate</c>, by default <see cref="NoDate.Digest"/>.
    /// </summary>
    public NoDate NoDate { get; init; } = NoDate.Digest;

    /// <summary>
    /// How long the Outlook draft of a meeting to set up lasts when its line gives a time: the setting <c>Calendar:MeetingMinutes</c>, 30 minutes by default. The draft ends this long after the time
    /// the line gives; a line that gives a day and no time, or no day, has no end in its draft.
    /// </summary>
    public TimeSpan MeetingLength { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How many whole days the image of a step done or dropped is kept: the setting
    /// <c>Capture:ImageDaysKept</c>, from 1 to 30, by default <see cref="ImageRetention.DefaultDaysKept"/>. Asked at each
    /// poll, so that a change applies at the next poll without a restart.
    /// </summary>
    public Func<int> ImageDaysKept { get; init; } = () => ImageRetention.DefaultDaysKept;

    /// <summary>
    /// How many whole days after its meeting's end a missing transcript is listed before the poll skips it: the setting
    /// <c>Transcripts:MissingDaysKept</c>, from 1 to 30, by default <see cref="TranscriptWatches.DefaultMissingDaysKept"/>.
    /// Asked at each poll, so that a change applies at the next poll without a restart.
    /// </summary>
    public Func<int> MissingTranscriptDaysKept { get; init; } = () => TranscriptWatches.DefaultMissingDaysKept;

    /// <summary>
    /// How many suggestions of one type, ignored with none of that type acted on between them, hide the type from the panel's
    /// default view: the setting <c>Suggestions:HideAfterIgnored</c>, a whole number of
    /// at least 1, by default <see cref="SuggestionTypes.DefaultHideAfterIgnored"/>. Asked at each read, so that a change
    /// applies at once.
    /// </summary>
    public Func<int> HideSuggestionsAfterIgnored { get; init; } = () => SuggestionTypes.DefaultHideAfterIgnored;

    /// <summary>The instant <paramref name="now"/> as the user's wall clock shows it.</summary>
    internal DateTimeOffset InUserZone(DateTimeOffset now) => TimeZoneInfo.ConvertTime(now, TimeZone);

    /// <summary>
    /// When a reminder postponed at <paramref name="now"/> by <paramref name="postponement"/> is asked about again:
    /// hours on the clock; days and months on the user's calendar, at the same local time, a month after 31 January being
    /// the last day of February.
    /// </summary>
    internal DateTimeOffset Postponed(DateTimeOffset now, Postponement postponement)
    {
        var local = InUserZone(now).DateTime;
        return postponement.Unit switch
        {
            PostponeUnit.Hours => now.AddHours(postponement.Amount),
            PostponeUnit.Days => AtLocal(local.AddDays(postponement.Amount)),
            _ => AtLocal(local.AddMonths(postponement.Amount)),
        };
    }

    /// <summary>The user's start of day on <paramref name="date"/>, in the user's zone.</summary>
    internal DateTimeOffset StartOfDayOn(DateOnly date) => On(date, StartOfDay);

    /// <summary>The user's wall-clock <paramref name="time"/> on <paramref name="date"/>, as an instant.</summary>
    internal DateTimeOffset At(DateOnly date, TimeOnly time) => On(date, time);

    /// <summary>The user's calendar date at <paramref name="now"/>.</summary>
    internal DateOnly Today(DateTimeOffset now) => DateOnly.FromDateTime(InUserZone(now).DateTime);

    /// <summary>The user's first start of day after <paramref name="now"/>: when a snooze "until tomorrow" ends.</summary>
    internal DateTimeOffset NextStartOfDay(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(InUserZone(now).DateTime);
        return StartOfDayOn(today) is var start && start > now ? start : StartOfDayOn(today.AddDays(1));
    }

    /// <summary>
    /// The latest of the digest times at or before <paramref name="now"/>, today or yesterday, in the user's zone.
    /// </summary>
    internal DateTimeOffset LatestDigestTime(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(InUserZone(now).DateTime);
        return (DigestTimes ?? [StartOfDay, new TimeOnly(14, 0)])
            .SelectMany(time => new[] { On(today, time), On(today.AddDays(-1), time) })
            .Where(digest => digest <= now)
            .Max();
    }

    private DateTimeOffset On(DateOnly date, TimeOnly time) => AtLocal(date.ToDateTime(time, DateTimeKind.Unspecified));

    // A wall-clock time of the user's zone as an instant.
    private DateTimeOffset AtLocal(DateTime local) => new(local, TimeZone.GetUtcOffset(local));
}

/// <summary>Changes to a candidate's steps.</summary>
/// <param name="Changes">Per-step changes.</param>
/// <param name="Removed">Steps to remove. A step that waited on a removed step waits on what the removed step waited on.</param>
/// <param name="Bindings">
/// Bindings of the candidate's conditions; a condition left out stays "I will tell you".
/// </param>
/// <param name="Owners">
/// Answers to "yours, someone else's (who?), or nobody's?" for the steps whose owner the source does not state:
/// <see cref="DecisionOptionKind.Mine"/>, <see cref="DecisionOptionKind.SomeoneElse"/> with the person, or
/// <see cref="DecisionOptionKind.Nobody"/>. Like a binding, part of confirming, not a correction of the extraction; a step
/// left out stays "owner not stated".
/// </param>
public sealed record CandidateEdit(
    IReadOnlyList<StepChange> Changes,
    IReadOnlyList<StepId> Removed,
    IReadOnlyList<ConditionBinding>? Bindings = null,
    IReadOnlyList<StepAnswer>? Owners = null);

/// <summary>
/// Binds one condition of a step, or replaces any trigger a binding can name by its text:
/// to a time, a PR completed, a work item reaching a state, mentions of the user, several of them (all must
/// hold), or, with none, "I will tell you". Every trigger bound keeps the condition's text.
/// </summary>
/// <param name="Step">The step.</param>
/// <param name="Condition">The condition's text, as the step shows it.</param>
/// <param name="At">The time the condition stands for, or null.</param>
/// <param name="PullRequest">
/// A PR the condition waits to be completed, written as a reference is (<c>PR 7101</c>); one the plan has not resolved is
/// looked up during the command. Null for none.
/// </param>
/// <param name="WorkItem">A work item the condition waits on, written as a reference is; null for none.</param>
/// <param name="State">
/// The state <paramref name="WorkItem"/> must reach, one of its type's states; null for the state preselected from the
/// Completed category.
/// </param>
/// <param name="Mentions">
/// True to bind the condition to mentions: it stays asserted by the user, and every new mention
/// of the user is checked against it; with other targets, all must hold.
/// </param>
public sealed record ConditionBinding(
    StepId Step,
    string Condition,
    DateTimeOffset? At = null,
    string? PullRequest = null,
    string? WorkItem = null,
    string? State = null,
    bool Mentions = false);

/// <summary>Changes to one step of a confirmed plan; a null field is left as it is.</summary>
/// <param name="Description">A new description.</param>
/// <param name="DueAt">A time the step is due: it replaces every trigger of the step except those on other steps.</param>
/// <param name="Recurrence">How often the step is asked about again until done; <see cref="TimeSpan.Zero"/> removes it.</param>
public sealed record StepEdit(string? Description = null, DateTimeOffset? DueAt = null, TimeSpan? Recurrence = null);

/// <summary>Changes to one step; a null field is left as it is.</summary>
/// <param name="Step">The step to change.</param>
/// <param name="Description">A new description.</param>
/// <param name="Action">A new action.</param>
/// <param name="References">New references, replacing the old ones.</param>
/// <param name="DueAt">A time the step is due: it replaces every trigger of the step except those on other steps.</param>
public sealed record StepChange(
    StepId Step,
    string? Description = null,
    StepAction? Action = null,
    IReadOnlyList<string>? References = null,
    DateTimeOffset? DueAt = null);

/// <summary>A plan and its history, oldest event first.</summary>
public sealed record PlanDetail(Plan Plan, IReadOnlyList<PlanEvent> History)
{
    /// <summary>
    /// The images written down with its steps, one per step at most, deleted ones included: that a step has an image, never
    /// its bytes.
    /// </summary>
    public IReadOnlyList<StepImage> Images { get; init; } = [];
}

/// <summary>What <see cref="LoomApp.GetStatusAsync"/> reports.</summary>
/// <param name="Noise">The noise log's counts.</param>
/// <param name="ExcerptsPending">Excerpts waiting for analysis.</param>
/// <param name="ExcerptsNotAnalysed">Excerpts whose analysis failed and wait for the user's retry.</param>
/// <param name="LastPollAt">When the last poll since the daemon started ended, or null before the first.</param>
/// <param name="FailingSources">The sources, and feeds, whose last read failed, with the failure; empty when every read succeeded.</param>
/// <param name="ProviderCalls">The calls made to the LLM provider in the last 7 and 30 days, per provider and model.</param>
/// <param name="MeetingHoldActive">
/// Whether no flyout is raised during a meeting: false while loom has no calendar, has not read it yet, or it is not
/// available.
/// </param>
/// <param name="MentionsNotAnalysed">
/// Mentions the match operation left not analysed, waiting for the user's retry.
/// </param>
/// <param name="CalendarReadAt">
/// When the calendar was last read, whose age says how current the meeting hold is; null before the
/// first read or with no calendar.
/// </param>
public sealed record LoomStatus(
    NoiseCounts Noise,
    int ExcerptsPending,
    int ExcerptsNotAnalysed,
    DateTimeOffset? LastPollAt,
    IReadOnlyList<SourceHealth> FailingSources,
    ProviderCallWindows ProviderCalls,
    bool MeetingHoldActive = false,
    int MentionsNotAnalysed = 0,
    DateTimeOffset? CalendarReadAt = null);

/// <summary>
/// A command that cannot run as asked: an unknown id, a plan that is no longer a candidate, an empty text.
/// Nothing was changed. Surfaces show the message to the user.
/// </summary>
public sealed class LoomCommandException : Exception
{
    public LoomCommandException()
    {
    }

    public LoomCommandException(string message)
        : base(message)
    {
    }

    public LoomCommandException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
