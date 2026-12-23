using Loom.Core.Answering;
using Loom.Core.Calendar;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Images;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Core.Mentions;
using Loom.Core.Noise;
using Loom.Core.People;
using Loom.Core.Plans;

namespace Loom.Core.Storage;

/// <summary>
/// The store port. The only way in is <see cref="ForOwner"/>, which fixes the owner for every
/// read and write that follows.
/// </summary>
public interface IStore
{
    IOwnerStore ForOwner(OwnerId owner);
}

/// <summary>The store as seen by one owner.</summary>
public interface IOwnerStore : IDisposable
{
    /// <summary>Starts a transaction. Nothing is written unless <see cref="IStoreTransaction.Commit"/> is called.</summary>
    IStoreTransaction Begin();

    /// <summary>
    /// The files of the images kept with steps, beside the database in loom's data folder.
    /// Not transactional: the core writes a file before the transaction that saves its row, and removes it if that
    /// transaction fails. A file is read only for an image this owner's rows hold.
    /// </summary>
    IImageFiles ImageFiles { get; }
}

/// <summary>
/// One transaction with one repository per aggregate. Events are written only inside repository methods,
/// so the core cannot change a plan and forget its history.
/// </summary>
public interface IStoreTransaction : IDisposable
{
    IPlanRepository Plans { get; }

    IExcerptRepository Excerpts { get; }

    ISuggestionRepository Suggestions { get; }

    INoiseLog Noise { get; }

    ISourceRecordRepository Sources { get; }

    IProposedStepRepository ProposedSteps { get; }

    IAnalysisRepository Analyses { get; }

    IProviderCallRepository ProviderCalls { get; }

    IDecisionRepository Decisions { get; }

    IMentionRepository Mentions { get; }

    ICalendarRepository Calendar { get; }

    IAnswerRepository Answers { get; }

    IStepImageRepository Images { get; }

    /// <summary>The user's own list of people.</summary>
    IPersonRepository People { get; }

    /// <summary>Meeting memory: the meetings, their passages and their decisions.</summary>
    IMeetingRepository Meetings { get; }

    /// <summary>The transcript watches of the meetings of the calendar read.</summary>
    ITranscriptWatchRepository TranscriptWatches { get; }

    /// <summary>The last team keys read of each tracker that has them (schema version 28).</summary>
    ITeamKeysRepository TeamKeys { get; }

    void Commit();
}

public interface IPlanRepository
{
    Plan? Get(PlanId id);

    /// <summary>The plan holding the step <paramref name="step"/>, whatever its status, or null.</summary>
    Plan? OfStep(StepId step);

    /// <summary>The plans with the given status, oldest first.</summary>
    IReadOnlyList<Plan> List(PlanStatus status);

    /// <summary>The plans merged into <paramref name="plan"/>, in the order they were stored.</summary>
    IReadOnlyList<Plan> MergedInto(PlanId plan);

    /// <summary>Stores a new plan together with the event that created it.</summary>
    void Insert(Plan plan, PlanEvent created);

    /// <summary>Replaces a stored plan together with the event that changed it.</summary>
    void Update(Plan plan, PlanEvent change);

    /// <summary>
    /// Replaces a stored plan together with the events that changed it, in order. With none, the change is to marks and
    /// times only (a trigger latched while its step still waits, a snooze, a next prompt time), which are not state
    /// transitions; the decision answered or the poll that caused them is their record.
    /// </summary>
    void Update(Plan plan, IReadOnlyList<PlanEvent> changes);

    /// <summary>
    /// Records that a read returned a candidate to the user for the first time: stamps the plan's
    /// <see cref="Plan.PresentedAt"/> and appends the noise event, together. A plan already presented is left as it is.
    /// </summary>
    /// <remarks>
    /// Being shown is not a state transition, so it is not a plan event; it gets its own method so that the stamp
    /// and the noise event cannot be written one without the other.
    /// </remarks>
    void MarkPresented(PlanId id, DateTimeOffset at);

    /// <summary>Every event of one plan, oldest first.</summary>
    IReadOnlyList<PlanEvent> History(PlanId id);

    /// <summary>Every plan event at or after <paramref name="since"/>, oldest first.</summary>
    IReadOnlyList<PlanEvent> EventsSince(DateTimeOffset since);
}

public interface IExcerptRepository
{
    Excerpt? Get(ExcerptId id);

    /// <summary>The excerpt with this content from this source, if loom has seen it.</summary>
    Excerpt? Find(SourceKey source, string contentHash);

    /// <summary>The excerpts with the given status, oldest first.</summary>
    IReadOnlyList<Excerpt> List(ExcerptStatus status);

    void Insert(Excerpt excerpt);

    void Update(Excerpt excerpt);

    /// <summary>
    /// Every excerpt of <paramref name="source"/>, oldest first: a meeting's (<c>meeting:&lt;id&gt;</c>)
    /// is found this way. The store answers it with one query; this default, for a repository that only wraps another, reads
    /// every status.
    /// </summary>
    IReadOnlyList<Excerpt> From(SourceKey source) =>
        [.. Enum.GetValues<ExcerptStatus>().SelectMany(List).Where(e => e.Source == source).OrderBy(e => e.AddedAt)];
}

/// <summary>
/// The suggestions: each with its type and state, and the times the user showed a hidden
/// type again.
/// </summary>
public interface ISuggestionRepository
{
    void Insert(Suggestion suggestion);

    /// <summary>The suggestion, or null when this owner has none of that id.</summary>
    Suggestion? Get(SuggestionId id);

    /// <summary>Replaces the stored suggestion's state, answer time and plan.</summary>
    void Update(Suggestion suggestion);

    /// <summary>Every suggestion, oldest first.</summary>
    IReadOnlyList<Suggestion> List();

    /// <summary>Every suggestion drawn from an excerpt of <paramref name="source"/>, oldest first.</summary>
    IReadOnlyList<Suggestion> From(SourceKey source);

    /// <summary>Records that the user showed the type <paramref name="type"/> again at <paramref name="at"/>.</summary>
    void TypeShown(string type, DateTimeOffset at);

    /// <summary>The last time the user showed each type again, by type; a type never shown again is absent.</summary>
    IReadOnlyDictionary<string, DateTimeOffset> TypesShown();
}

/// <summary>The noise stream of the event table. Append-only.</summary>
public interface INoiseLog
{
    void Append(NoiseEvent noiseEvent);

    /// <summary>Every noise event at or after <paramref name="since"/>, oldest first.</summary>
    IReadOnlyList<NoiseEvent> Since(DateTimeOffset since);

    /// <summary>The noise event of this kind appended last, or null when there is none.</summary>
    NoiseEvent? Last(NoiseEventKind kind);

    /// <summary>
    /// The subject of every noise event of this kind, whenever it was appended: what was ever logged so, such as the
    /// suggestions shown once.
    /// </summary>
    IReadOnlySet<string> Subjects(NoiseEventKind kind);
}

/// <summary>
/// The source records: per source, the read position the core committed and the failure record. The
/// watermark is written in the same transaction as the excerpts read up to it.
/// </summary>
public interface ISourceRecordRepository
{
    SourceRecord? Get(SourceKey source);

    /// <summary>Every source record of this owner.</summary>
    IReadOnlyList<SourceRecord> List();

    /// <summary>Stores the record, replacing the one of the same source.</summary>
    void Save(SourceRecord record);
}

/// <summary>What loom keeps about one source between polls.</summary>
/// <param name="Source">The source, or a feed for a failure of the whole feed.</param>
/// <param name="Feed">The feed that reports the source.</param>
/// <param name="Watermark">Where the next read starts; null until a read succeeded.</param>
/// <param name="Failure">Why the last read failed, or null when it succeeded.</param>
/// <param name="ConsecutiveFailures">Reads failed in a row; zero after a success.</param>
/// <param name="LastFailedAt">When the last read failed, or null.</param>
/// <param name="BaselinedAt">
/// On a feed's own record, when the feed's baseline was committed: from then on the feed is
/// polled. Null on a source's record, and on a feed's record until a baseline succeeded.
/// </param>
/// <param name="FailingSince">
/// When the first of the reads failed in a row failed, the time a notice names; null after a
/// success.
/// </param>
/// <param name="DisplayName">
/// The source in plain words, the last a read of its feed gave (<see cref="SourcePoll.DisplayName"/>), kept so that
/// a notice about the source names it so while its reads fail and name it no more; null until a
/// read named it, and on a feed's, a tracker's or the provider's own record, which are named by what is registered.
/// </param>
/// <param name="SwitchedOffAt">
/// On a feed's own record, since when the daemon has run with the feed switched off: set by the first
/// poll with the feed off, kept while it stays off; the feed's first read once it is on again is its baseline, every source
/// read to its end, and a baseline that succeeds clears it. Null on a source's record and on a feed that stayed on.
/// </param>
public sealed record SourceRecord(
    SourceKey Source,
    SourceKey Feed,
    Watermark? Watermark,
    SourceFailure? Failure,
    int ConsecutiveFailures,
    DateTimeOffset? LastFailedAt,
    DateTimeOffset? BaselinedAt = null,
    DateTimeOffset? FailingSince = null,
    string? DisplayName = null,
    DateTimeOffset? SwitchedOffAt = null);

/// <summary>
/// Every step a source proposed, as the extraction gave it. Written with the candidate
/// and never changed: an edit or a removal before confirming does not touch it, so that a source read again is compared
/// with what it said, not with what the user made of it.
/// </summary>
public interface IProposedStepRepository
{
    void Add(ProposedStep step);

    /// <summary>Every step proposed from <paramref name="source"/>, whatever became of its plan, oldest first.</summary>
    IReadOnlyList<ProposedStep> From(SourceKey source);

    /// <summary>The steps proposed in <paramref name="plan"/>, in their order, whatever the user did to the plan since.</summary>
    IReadOnlyList<ProposedStep> Of(PlanId plan);
}

/// <summary>
/// One step of a candidate as the source proposed it: the fields that same-source deduplication compares, and the mark
/// loom gave it.
/// </summary>
/// <param name="Source">The source the step came from.</param>
/// <param name="Plan">
/// The candidate the step was proposed in; for a step that proposed "change this step?" instead, the
/// confirmed plan of the step it would change.
/// </param>
/// <param name="Step">The step's id in that candidate, or the id of the confirmed step it would change.</param>
/// <param name="Action">The extracted action.</param>
/// <param name="Trigger">The extracted trigger kind.</param>
/// <param name="DueDate">The extracted due date, if any.</param>
/// <param name="References">The references as the source wrote them.</param>
/// <param name="Description">The description as the source wrote it.</param>
/// <param name="PossibleDuplicateOf">
/// The earlier proposed step this one was marked as a possible duplicate of, or null; what the noise counts
/// of possible duplicates are counted from, since the user may remove the step from its plan.
/// </param>
public sealed record ProposedStep(
    SourceKey Source,
    PlanId Plan,
    StepId Step,
    ExtractedAction Action,
    ExtractedTrigger Trigger,
    DateOnly? DueDate,
    IReadOnlyList<string> References,
    string Description,
    StepId? PossibleDuplicateOf);

/// <summary>
/// The extraction's ok answers, one per analysis, kept as evidence. An analysis is never changed, and is removed only with
/// the text it quotes.
/// </summary>
public interface IAnalysisRepository
{
    void Add(Analysis analysis);

    /// <summary>Every analysis of <paramref name="excerpt"/>, oldest first.</summary>
    IReadOnlyList<Analysis> Of(ExcerptId excerpt);

    /// <summary>Removes every analysis of <paramref name="excerpt"/>, whose text the user deleted: an answer quotes it.</summary>
    void Delete(ExcerptId excerpt);
}

/// <summary>
/// The calls loom made to the LLM provider, one per call. Append-only: a call is never changed or
/// removed.
/// </summary>
public interface IProviderCallRepository
{
    void Add(ProviderCallRecord call);

    /// <summary>Every call made for <paramref name="excerpt"/>, oldest first.</summary>
    IReadOnlyList<ProviderCallRecord> Of(ExcerptId excerpt);

    /// <summary>Every call made by <paramref name="operation"/>, oldest first.</summary>
    IReadOnlyList<ProviderCallRecord> Of(LlmOperation operation);

    /// <summary>
    /// The totals of the calls recorded at or after <paramref name="since"/>, one per provider and reported model, ordered
    /// by provider then model.
    /// </summary>
    IReadOnlyList<ProviderCallTotals> TotalsSince(DateTimeOffset since);
}

/// <summary>
/// The decisions: one row each, whose times record every change of disposition. Answering is a
/// compare-and-set: <see cref="Update"/> replaces the row only while it still has the disposition the caller read.
/// </summary>
public interface IDecisionRepository
{
    Decision? Get(DecisionId id);

    /// <summary>Every decision of this owner, oldest first.</summary>
    IReadOnlyList<Decision> List();

    /// <summary>The decisions about steps of <paramref name="plan"/>, oldest first.</summary>
    IReadOnlyList<Decision> Of(PlanId plan);

    void Insert(Decision decision);

    /// <summary>
    /// Replaces the stored decision with <paramref name="decision"/> if its stored disposition is still
    /// <paramref name="expected"/>; returns false, changing nothing, otherwise.
    /// </summary>
    bool Update(Decision decision, DecisionDisposition expected);
}

/// <summary>
/// The mentions kept and the checks made. A mention is kept once per source and comment; a
/// check is appended once per condition and mention, never changed.
/// </summary>
public interface IMentionRepository
{
    void Insert(Mention mention);

    /// <summary>Replaces a stored mention: its status and detail change, nothing else.</summary>
    void Update(Mention mention);

    Mention? Get(MentionId id);

    /// <summary>The mention kept for this comment of this source, if any.</summary>
    Mention? Find(SourceKey source, string commentId);

    /// <summary>Every mention of this owner, in the order kept.</summary>
    IReadOnlyList<Mention> List();

    void AddCheck(MentionCheck check);

    /// <summary>Every check of this owner, in the order checked.</summary>
    IReadOnlyList<MentionCheck> Checks();
}

/// <summary>
/// The calendar's current state: the last read only, each read replacing the one before, with the time
/// it was read. No history: the calendar is Outlook's.
/// </summary>
public interface ICalendarRepository
{
    /// <summary>Replaces whatever the last read left with <paramref name="snapshot"/>: an event gone from it is gone.</summary>
    void Replace(CalendarSnapshot snapshot);

    /// <summary>The last read, or null before the first.</summary>
    CalendarSnapshot? Last();
}

/// <summary>
/// The answers given on cards, each with the rows it changed before and after. An answer
/// is never removed; undoing it is a compare-and-set on its undone mark, so that it is undone once.
/// </summary>
public interface IAnswerRepository
{
    void Insert(AnswerRecord answer);

    AnswerRecord? Get(AnswerId id);

    /// <summary>Every answer given at or after <paramref name="since"/>, undone ones included, oldest first.</summary>
    IReadOnlyList<AnswerRecord> Since(DateTimeOffset since);

    /// <summary>
    /// Marks the answer undone at <paramref name="at"/> if it is not undone yet; returns false, changing nothing, otherwise
    /// or when this owner has no such answer.
    /// </summary>
    bool MarkUndone(AnswerId id, DateTimeOffset at);
}

/// <summary>
/// The rows of the images kept with steps: never removed; deleting an
/// image's file is recorded by a compare-and-set on its deleted mark, so that it is recorded once.
/// </summary>
public interface IStepImageRepository
{
    void Insert(StepImage image);

    /// <summary>The image, deleted or not, or null when this owner has no such image.</summary>
    StepImage? Get(ImageId id);

    /// <summary>The image written down with <paramref name="step"/>, deleted or not, or null.</summary>
    StepImage? OfStep(StepId step);

    /// <summary>Every image of this owner whose file is not deleted, oldest received first.</summary>
    IReadOnlyList<StepImage> Kept();

    /// <summary>
    /// Marks the image deleted at <paramref name="at"/> if it is not marked yet; returns false, changing nothing, otherwise
    /// or when this owner has no such image.
    /// </summary>
    bool MarkDeleted(ImageId id, DateTimeOffset at);
}

/// <summary>
/// The image files in loom's data folder, <c>images/&lt;id&gt;.&lt;png|jpg&gt;</c>: written
/// atomically (a temporary file in the same folder, then a rename), read and deleted by the image's id and kind.
/// </summary>
public interface IImageFiles
{
    /// <summary>Writes the file, atomically; no temporary file is left behind.</summary>
    void Write(ImageId id, ImageMediaType mediaType, byte[] bytes);

    /// <summary>The file's bytes, or null when there is no such file.</summary>
    byte[]? Read(ImageId id, ImageMediaType mediaType);

    /// <summary>Deletes the file; returns false when there was none.</summary>
    bool Delete(ImageId id, ImageMediaType mediaType);
}

/// <summary>
/// The user's own list of people: one owner's only. A person removed is
/// gone from the list: the people are the user's data, not a history.
/// </summary>
public interface IPersonRepository
{
    void Insert(Person person);

    /// <summary>The person, or null when this owner has no such person.</summary>
    Person? Get(PersonId id);

    /// <summary>Every person of this owner, by alias ignoring case.</summary>
    IReadOnlyList<Person> List();

    /// <summary>Replaces the person's alias, name and address; returns false, changing nothing, when this owner has no such person.</summary>
    bool Update(Person person);

    /// <summary>Removes the person; returns false, changing nothing, when this owner has no such person.</summary>
    bool Remove(PersonId id);
}

/// <summary>
/// Meeting memory (schema version 22): one <c>meeting</c> row per meeting, its passages
/// in <c>meeting_passage</c> with an external-content FTS5 index for recall, and its decisions in
/// <c>meeting_decision</c>; one owner's only. Kept until the user deletes the meeting.
/// </summary>
public interface IMeetingRepository
{
    /// <summary>Adds a meeting with its passages, in their order.</summary>
    void Insert(Meeting meeting, IReadOnlyList<Passage> passages);

    /// <summary>The meeting, or null when this owner has no such meeting.</summary>
    Meeting? Get(MeetingId id);

    /// <summary>Every meeting of this owner, latest start first.</summary>
    IReadOnlyList<Meeting> List();

    /// <summary>The meeting's passages by number; empty when this owner has no such meeting.</summary>
    IReadOnlyList<Passage> Passages(MeetingId meeting);

    /// <summary>How many passages the meeting holds, without reading them; 0 when this owner has no such meeting.</summary>
    int PassageCount(MeetingId meeting);

    /// <summary>Adds decisions to a meeting, after those it holds.</summary>
    void AddDecisions(MeetingId meeting, IReadOnlyList<MeetingDecision> decisions);

    /// <summary>The meeting's decisions in the order they were added; empty when this owner has no such meeting.</summary>
    IReadOnlyList<MeetingDecision> Decisions(MeetingId meeting);

    /// <summary>
    /// Deletes the meeting with its passages, their index entries and its decisions; returns false, changing nothing, when
    /// this owner has no such meeting.
    /// </summary>
    bool Delete(MeetingId id);

    /// <summary>
    /// The passages of this owner's meetings that hold any of <paramref name="terms"/>, each searched as a prefix, best first
    /// by FTS5's <c>bm25</c>, at most <paramref name="limit"/>. A term is always searched as
    /// words, never read as FTS5's syntax: its quotes, operators and punctuation change nothing but the words it holds, and a
    /// term holding no word finds nothing. Diacritics are ignored, as the index's tokenizer ignores them. Empty for no term.
    /// </summary>
    IReadOnlyList<PassageHit> Search(IReadOnlyList<string> terms, int limit);

    /// <summary>
    /// Every word the index holds for this owner's passages, each once, as the index stores it: lowercased, its accents folded
    /// by the tokenizer (<c>unicode61 remove_diacritics 2</c>), stop words and one-letter words included; never a word only
    /// another owner's passages hold, nor a speaker's name, which is not indexed. The order is not fixed. Read through FTS5's
    /// vocabulary table over the index (schema version 26); the core chooses the variants among
    /// them (<see cref="MeetingMemory.MeetingSearch.Variants(IReadOnlyList{string}, IReadOnlyList{string}, IEnumerable{string})"/>).
    /// </summary>
    IReadOnlyList<string> Words();
}

/// <summary>
/// The last team keys read of each work tracker that has them (schema version 28): one row per
/// tracker id, one owner's only, kept across a restart so that a restart claims at once.
/// </summary>
public interface ITeamKeysRepository
{
    /// <summary>The last keys read of <paramref name="tracker"/>, or null before its first read ever.</summary>
    TrackerTeamKeys? Get(string tracker);

    /// <summary>Replaces the tracker's last keys read with <paramref name="keys"/>.</summary>
    void Save(TrackerTeamKeys keys);
}

/// <summary>
/// The transcript watches (schema version 23): one <c>transcript_watch</c> row per calendar event
/// watched, one owner's only, kept across a restart.
/// </summary>
public interface ITranscriptWatchRepository
{
    /// <summary>Adds a watch; its event must not be watched yet for this owner.</summary>
    void Insert(TranscriptWatch watch);

    /// <summary>Replaces the watch of the same event.</summary>
    void Update(TranscriptWatch watch);

    /// <summary>The watch of the event, or null when this owner has none.</summary>
    TranscriptWatch? Get(string eventId);

    /// <summary>Every watch of this owner, whatever its state, latest start first.</summary>
    IReadOnlyList<TranscriptWatch> List();
}
