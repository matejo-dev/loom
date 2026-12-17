using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Core.Mentions;

/// <summary>
/// A comment that mentions the user in person, kept by loom whether or not a condition is bound to mentions: nothing is called for it until a condition bound to mentions has to be checked against
/// it. A mention is kept once per source and comment, however many reads report it.
/// </summary>
/// <param name="Id">The mention's id.</param>
/// <param name="Source">The source it was written in, as the feed names it (a PR, or a work item).</param>
/// <param name="CommentId">The tracker's id of the comment, unique within <paramref name="Source"/>.</param>
/// <param name="Author">Who wrote it, as the transcript names them.</param>
/// <param name="WrittenAt">When it was written; checked against the conditions of plans whose source was written before.</param>
/// <param name="Text">Its text as the transcript writes it.</param>
/// <param name="Context">The context of the excerpt it came with: the PR or work item and the user's part in it.</param>
/// <param name="Item">
/// The PR or work item it was written on, as its work tracker resolves it; null when the feed reported none. The store
/// keeps it in the column <c>pull_request</c>.
/// </param>
/// <param name="KeptAt">When loom kept it.</param>
/// <param name="Status">Kept, or not analysed after the match operation's bad output.</param>
/// <param name="Detail">Why its last check failed, when it is not analysed; null otherwise.</param>
public sealed record Mention(
    MentionId Id,
    SourceKey Source,
    string CommentId,
    string Author,
    DateTimeOffset WrittenAt,
    string Text,
    string Context,
    ResolvedReference? Item,
    DateTimeOffset KeptAt,
    MentionStatus Status,
    string? Detail);

/// <summary>What became of a mention's checks.</summary>
public enum MentionStatus
{
    /// <summary>Kept: checked, or to be checked at the next poll against every condition left to check it with.</summary>
    Kept,

    /// <summary>
    /// The match operation's output was truncated, malformed or refused after its retries: no poll sends the
    /// mention again until the user retries, and <c>get_status</c> counts it.
    /// </summary>
    NotAnalysed,
}

/// <summary>
/// One condition and one mention checked together by the match operation: each pair is checked
/// once, so a match on a pair already checked is dropped, and a declined match never comes back.
/// </summary>
/// <param name="Step">The step of the condition.</param>
/// <param name="Condition">The condition's text, as the step shows it.</param>
/// <param name="Mention">The mention.</param>
/// <param name="At">When the check was recorded.</param>
/// <param name="Matched">True when the operation found that the mention says the condition happened.</param>
public sealed record MentionCheck(StepId Step, string Condition, MentionId Mention, DateTimeOffset At, bool Matched);

/// <summary>
/// What loom kept about mentions: every mention, oldest first, every check made, and every provider
/// call the match operation made, oldest first, whatever its outcome.
/// </summary>
/// <param name="Mentions">Every mention kept, in the order kept.</param>
/// <param name="Checks">Every condition and mention checked together, in the order checked.</param>
/// <param name="ProviderCalls">Every call of <see cref="LlmOperation.MatchMentions"/>, oldest first.</param>
public sealed record MentionList(
    IReadOnlyList<Mention> Mentions,
    IReadOnlyList<MentionCheck> Checks,
    IReadOnlyList<ProviderCallRecord> ProviderCalls);
