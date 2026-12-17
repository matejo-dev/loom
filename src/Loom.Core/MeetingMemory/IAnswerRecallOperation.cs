using Loom.Core.Extraction;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// The port through which the core asks what the passages a search found say about a question: the Answer recall operation,
/// one call per <c>recall</c> that found something. Scenario
/// tests fake it at the level of its meaning: "given the recall operation answers that the passage saying S shows the
/// decision D".
/// </summary>
public interface IAnswerRecallOperation
{
    Task<RecallOutcome> AnswerAsync(RecallRequest request, CancellationToken cancellationToken);
}

/// <summary>Everything one call reads.</summary>
/// <param name="Question">The question, as asked.</param>
/// <param name="Passages">
/// The passages the search found and their context, and the passage of each decision of their meetings that the search did
/// not find, each with an id of the call
/// (<c>P1</c>, <c>P2</c>, ...), in the order of the search's answer: the meetings latest first, a meeting's passages by number.
/// </param>
/// <param name="Decisions">The decisions of the meetings found, each with an id of the call (<c>D1</c>, <c>D2</c>, ...), in the same order of meetings.</param>
public sealed record RecallRequest(string Question, IReadOnlyList<RecallPassage> Passages, IReadOnlyList<RecallDecision> Decisions);

/// <summary>One passage as the Answer recall operation receives it.</summary>
/// <param name="Id">Its id in this call, chosen by the core; a finding names it.</param>
/// <param name="Meeting">Its meeting's subject.</param>
/// <param name="Start">When its meeting started: a finding is superseded only by a finding of a meeting that started later.</param>
/// <param name="Speaker">Who spoke.</param>
/// <param name="Offset">How far into the meeting it started; null for plain lines.</param>
/// <param name="Text">What was said; a finding's quote must be found in it.</param>
public sealed record RecallPassage(string Id, string Meeting, DateTimeOffset Start, string Speaker, TimeSpan? Offset, string Text);

/// <summary>One decision meeting memory holds, as the Answer recall operation receives it.</summary>
/// <param name="Id">Its id in this call, chosen by the core.</param>
/// <param name="Meeting">Its meeting's subject.</param>
/// <param name="Start">When its meeting started.</param>
/// <param name="Text">The decision, in the extraction's words.</param>
/// <param name="Quote">The words of its passage that support it.</param>
/// <param name="PassageId">
/// The id in this call of the passage that holds its quote: that passage is always sent, so that every decision sent can be
/// a finding.
/// </param>
public sealed record RecallDecision(string Id, string Meeting, DateTimeOffset Start, string Text, string Quote, string PassageId);

/// <summary>
/// The outcome of one Answer recall. <see cref="Covered"/> and <see cref="Findings"/> are set only when <see cref="Status"/>
/// is <see cref="ExtractionStatus.Ok"/>: an answer naming a passage not sent, quoting words not in its passage, covered with
/// no finding or not covered with one, or marking a finding superseded with no finding from a later meeting, is malformed,
/// so no unchecked finding leaves the operation.
/// </summary>
/// <param name="Status">How the call ended, as every operation reports it.</param>
/// <param name="Covered">Whether the passages answer the question; null when the status is not ok.</param>
/// <param name="Findings">The findings, latest meeting first, or null when the status is not ok.</param>
/// <param name="PromptVersion">The version of the prompt and schema that produced it.</param>
/// <param name="Detail">Why the call failed, for diagnostics; null when it succeeded.</param>
/// <param name="Model">The model the service reported, or null.</param>
public sealed record RecallOutcome(
    ExtractionStatus Status,
    bool? Covered,
    IReadOnlyList<RecallFindingAnswer>? Findings,
    string PromptVersion,
    string? Detail,
    string? Model = null)
{
    /// <summary>
    /// Every call made to the provider for this outcome, one per attempt in the order made, retries and attempts that were not
    /// ok included; empty when no provider was called.
    /// </summary>
    public IReadOnlyList<ProviderCall> Calls { get; init; } = [];
}

/// <summary>One finding of the Answer recall operation, checked by code.</summary>
/// <param name="PassageId">The id in the call of the passage that shows it.</param>
/// <param name="Decision">What the passage shows was decided, in the model's words.</param>
/// <param name="Quote">The words of the passage that support it, verbatim, with the passage's own characters.</param>
/// <param name="Superseded">True when a later meeting among the findings changed it.</param>
public sealed record RecallFindingAnswer(string PassageId, string Decision, string Quote, bool Superseded);

/// <summary>
/// What <c>recall</c> answers: whether meeting memory covers the
/// question, the findings latest meeting first, and the passages the search found, which a Claude session can read whatever
/// the operation answered.
/// </summary>
/// <param name="Status">
/// <see cref="ExtractionStatus.Ok"/> when the question was answered, by the operation or by code when the search found
/// nothing; otherwise how the operation failed.
/// </param>
/// <param name="Covered">Whether a meeting covers the question; false when the search found nothing; null when the operation failed.</param>
/// <param name="Findings">The findings, latest meeting first; empty when not covered or when the operation failed.</param>
/// <param name="Found">
/// What the search found: the same as <c>search_meetings</c> answers for the question when the rewrite added no term; from
/// the rewrite on, the search over the question's own terms and the rewrite's, its terms listing both.
/// </param>
/// <param name="Detail">Why the operation failed; null otherwise.</param>
/// <param name="Rewrite">
/// What the rewrite of the question gave the search: its status and the terms it added,
/// whatever recall answered; null when no rewrite was asked, for a blank question.
/// </param>
public sealed record RecallAnswer(
    ExtractionStatus Status,
    bool? Covered,
    IReadOnlyList<RecallFinding> Findings,
    MeetingSearchResult Found,
    string? Detail,
    RecallRewrite? Rewrite = null);

/// <summary>One finding of <c>recall</c>: the decision, the meeting, its date and the supporting passage.</summary>
/// <param name="Meeting">The meeting.</param>
/// <param name="Subject">Its subject.</param>
/// <param name="Start">When it started, as given.</param>
/// <param name="Passage">The number of the passage that shows it.</param>
/// <param name="Speaker">That passage's speaker.</param>
/// <param name="Offset">That passage's offset, or null.</param>
/// <param name="Decision">What was decided, in the model's words.</param>
/// <param name="Quote">The supporting words, as the passage writes them.</param>
/// <param name="Superseded">True when a later meeting changed it.</param>
public sealed record RecallFinding(
    MeetingId Meeting,
    string Subject,
    DateTimeOffset Start,
    int Passage,
    string Speaker,
    TimeSpan? Offset,
    string Decision,
    string Quote,
    bool Superseded);
