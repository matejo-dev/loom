using Loom.Core.Calendar;
using Loom.Core.Plans;

namespace Loom.Core.Decisions;

/// <summary>
/// One question loom puts to the user, answered once by compare-and-set: a second answer is
/// refused as already answered.
/// </summary>
/// <param name="Id">The decision's id.</param>
/// <param name="Kind">What the question is about.</param>
/// <param name="Plan">The plan whose steps it asks about; null for a notice, which is about a source.</param>
/// <param name="Steps">
/// The steps it asks about, in the plan's order. For steps due, every step of the plan due on the same trigger;
/// for "it happened?", the step waiting on the condition.
/// </param>
/// <param name="Trigger">
/// For steps due, the trigger that fired, the key that groups them with <see cref="Plan"/>; null for steps due at
/// confirmation and for a step asked about again at its next prompt time. For "it happened?", the condition asked about.
/// </param>
/// <param name="Options">What the user can answer, per step.</param>
/// <param name="Disposition">Open, presented, deferred or answered.</param>
/// <param name="OpenedAt">When loom opened it.</param>
/// <param name="PresentedAt">When the tray reported it shown, or null.</param>
/// <param name="DeferredAt">When it was last deferred ("later"), or null.</param>
/// <param name="AnsweredAt">When it was answered, or null.</param>
/// <param name="Answer">The answer, one option per step it asked about; empty until answered.</param>
/// <param name="WithdrawnAt">
/// When loom withdrew it because no step was left to ask about, or, for a notice, because its source answered again; or
/// null.
/// </param>
/// <param name="Source">
/// For a notice: the source, feed or provider it is about, as its failure record names
/// it; null for a decision about steps. A notice asks about no step and offers no option per step: it is answered with no
/// step answer, "OK".
/// </param>
/// <param name="NewValue">
/// For "change this step?": the date or the conditions a later source gives the step, applied
/// only when the user answers yes. Null for every other kind.
/// </param>
/// <param name="Evidence">
/// For a mention match: every mention the match operation found to say the condition happened, in
/// the order found, each with its quote. A second match before the answer adds to it; the answer covers every evidence
/// listed. Null for every other kind.
/// </param>
/// <param name="Meetings">
/// For "is it this meeting?": the meetings the read for the person found, best guess
/// first, at most three. Null for every other kind.
/// </param>
public sealed record Decision(
    DecisionId Id,
    DecisionKind Kind,
    PlanId? Plan,
    IReadOnlyList<StepId> Steps,
    Trigger? Trigger,
    IReadOnlyList<DecisionOption> Options,
    DecisionDisposition Disposition,
    DateTimeOffset OpenedAt,
    DateTimeOffset? PresentedAt,
    DateTimeOffset? DeferredAt,
    DateTimeOffset? AnsweredAt,
    IReadOnlyList<StepAnswer> Answer,
    DateTimeOffset? WithdrawnAt = null,
    SourceKey? Source = null,
    NewValue? NewValue = null,
    IReadOnlyList<MentionEvidence>? Evidence = null,
    IReadOnlyList<MeetingChoice>? Meetings = null)
{
    /// <summary>
    /// True for a deferred decision older than the stale age (default 7 days) counted from when it was deferred:
    /// derived when decisions are read, never stored. A stale decision is still listed and still answerable.
    /// </summary>
    public bool Stale { get; init; }
}

/// <summary>The kinds of decision.</summary>
public enum DecisionKind
{
    /// <summary>Steps of one plan due on one trigger.</summary>
    StepsDue,

    /// <summary>"It happened?" for a condition the user said they will tell.</summary>
    ConditionHappened,

    /// <summary>A notice: a source or a feed whose third consecutive read failed.</summary>
    SourceUnreachable,

    /// <summary>A notice: the LLM provider could not be reached at three polls in a row.</summary>
    ProviderUnavailable,

    /// <summary>
    /// "Mark this step done?": the user wrote on a PR a copy of the message a <c>send_message</c> step was to send.
    /// Answered yes or no; loom never marks the step done by itself.
    /// </summary>
    MarkStepDone,

    /// <summary>
    /// "Change this step?": a later source gives a step of a confirmed plan another date or other conditions, carried as the decision's <see cref="Decision.NewValue"/>. Answered yes or no.
    /// </summary>
    ChangeStep,

    /// <summary>
    /// "Yours, someone else's (who?), or nobody's?" about one step whose owner the source does not state, left unanswered
    /// when its plan was confirmed. Answered <see cref="DecisionOptionKind.Mine"/>,
    /// <see cref="DecisionOptionKind.SomeoneElse"/> with the person's name, or <see cref="DecisionOptionKind.Nobody"/>.
    /// </summary>
    OwnerNotStated,

    /// <summary>
    /// "This looks like '&lt;condition&gt;' happened: ... Is it?" about one condition bound to mentions, which mentions of
    /// the user seem to say happened, with their quotes as <see cref="Decision.Evidence"/>. A
    /// flyout. Answered <see cref="DecisionOptionKind.Yes"/>, which latches the condition, or
    /// <see cref="DecisionOptionKind.No"/>; the condition is met only on the user's yes.
    /// </summary>
    MentionMatch,

    /// <summary>
    /// "Is it "&lt;subject&gt;", &lt;day&gt; &lt;start&gt;–&lt;end&gt;?" about one step that waits on a meeting with someone,
    /// after the read for that person found one in the next seven days, with the meetings
    /// as <see cref="Decision.Meetings"/>. Asked in the digest. Answered <see cref="DecisionOptionKind.Yes"/> (the first),
    /// <see cref="DecisionOptionKind.OtherMeeting"/> (one of the next two), each binding the meeting trigger, or
    /// <see cref="DecisionOptionKind.No"/>, which keeps the condition.
    /// </summary>
    MeetingFound,
}

/// <summary>One mention a mention match quotes as evidence that its condition happened.</summary>
/// <param name="Mention">The mention kept.</param>
/// <param name="Quote">The words of the mention that say so, verbatim from its text.</param>
/// <param name="Author">Who wrote the mention.</param>
/// <param name="Source">Where it was written, as the user reads it: the PR and its title.</param>
/// <param name="WrittenAt">When it was written.</param>
public sealed record MentionEvidence(MentionId Mention, string Quote, string Author, string Source, DateTimeOffset WrittenAt);

/// <summary>
/// What "change this step?" proposes for the step: the date a later source gives it, or the conditions it
/// states; exactly one of the two is set.
/// </summary>
/// <param name="DueAt">The time the step would be due, or null.</param>
/// <param name="Conditions">The conditions the step would wait on, as the source states them, or null.</param>
/// <remarks>Equality is by value, the conditions included.</remarks>
public sealed record NewValue(DateTimeOffset? DueAt = null, IReadOnlyList<string>? Conditions = null)
{
    public bool Equals(NewValue? other) =>
        other is not null
        && DueAt == other.DueAt
        && (Conditions ?? []).SequenceEqual(other.Conditions ?? [], StringComparer.Ordinal)
        && (Conditions is null) == (other.Conditions is null);

    public override int GetHashCode() => HashCode.Combine(DueAt, Conditions?.Count);
}

/// <summary>
/// <c>open → presented → answered</c>, or <c>deferred</c>. A deferred decision is still answerable, and
/// <c>resurface_decision</c> opens it again. <see cref="Withdrawn"/> ends a decision left with no step to ask about.
/// </summary>
public enum DecisionDisposition
{
    Open,
    Presented,
    Deferred,
    Answered,

    /// <summary>
    /// No step is left to ask about: each was done, dropped or re-dated by command, or its condition was bound to
    /// something else; for a notice, its source answered again. No longer listed,
    /// and no longer answerable.
    /// </summary>
    Withdrawn,
}

/// <summary>One answer the user can give about one step.</summary>
/// <param name="Step">The step.</param>
/// <param name="Kind">The answer.</param>
public sealed record DecisionOption(StepId Step, DecisionOptionKind Kind)
{
    /// <summary>For <see cref="DecisionOptionKind.OtherMeeting"/>, the calendar's id of the meeting it binds; null otherwise.</summary>
    public string? Meeting { get; init; }
}

/// <summary>
/// The answers of "Options of a due step", "it happened", the yes or no of
/// "mark this step done?" and "change this step?", and the three answers to "yours, someone else's
/// (who?), or nobody's?".
/// </summary>
public enum DecisionOptionKind
{
    /// <summary>The step is done.</summary>
    Done,

    /// <summary>Ask again in one hour.</summary>
    SnoozeOneHour,

    /// <summary>Ask again at the user's next start of day.</summary>
    SnoozeUntilStartOfDay,

    /// <summary>
    /// Ask again after a number of hours, days or months the user picks on the card; the
    /// answer carries its <see cref="Postponement"/>.
    /// </summary>
    Postpone,

    /// <summary>Drop the step; it is never proposed again.</summary>
    Drop,

    /// <summary>
    /// "You do it", the answer a work item step was given before the step became a reminder. No
    /// decision offers it any more, since a work item step is a reminder from the start:
    /// it is kept only so that the answers given with it, and the decisions answered with it, still load and are named.
    /// </summary>
    YouDoIt,

    /// <summary>The condition asked about happened: its trigger latches.</summary>
    ItHappened,

    /// <summary>
    /// Yes: the step is marked done, or changed to the new value; for a mention match, the condition
    /// happened and latches.
    /// </summary>
    Yes,

    /// <summary>
    /// No: the step is left as it is; for a mention match, the match is declined and none of its mentions is proposed again
    /// for that condition.
    /// </summary>
    No,

    /// <summary>The step whose owner was not stated is the user's: it is kept as a step.</summary>
    Mine,

    /// <summary>
    /// The step whose owner was not stated is someone else's: it moves to the plan's context, as a commitment by that person.
    /// The answer names the person.
    /// </summary>
    SomeoneElse,

    /// <summary>The step whose owner was not stated is nobody's: it is dropped, visibly.</summary>
    Nobody,

    /// <summary>
    /// For "is it this meeting?", another meeting the read found than the one asked about: the answer names it, and
    /// the step waits on its end.
    /// </summary>
    OtherMeeting,
}

/// <summary>The option the user picked for one step of a decision.</summary>
/// <param name="Step">The step.</param>
/// <param name="Option">The option picked.</param>
/// <param name="Person">
/// For <see cref="DecisionOptionKind.SomeoneElse"/>, whose step it is; null for every other option.
/// </param>
/// <param name="Postpone">
/// For <see cref="DecisionOptionKind.Postpone"/>, by how much; null for every other option.
/// </param>
/// <param name="Meeting">
/// For <see cref="DecisionOptionKind.OtherMeeting"/>, the calendar's id of the meeting picked; null for every other
/// option.
/// </param>
public sealed record StepAnswer(StepId Step, DecisionOptionKind Option, string? Person = null, Postponement? Postpone = null, string? Meeting = null);

/// <summary>The units a reminder can be postponed by.</summary>
public enum PostponeUnit
{
    Hours,
    Days,
    Months,
}

/// <summary>
/// By how much a reminder is postponed: a number from <see cref="Least"/> to
/// <see cref="Most"/> of hours, days or months. Hours are counted on the clock; days and months on the user's calendar, so
/// that the reminder comes back at the same local time, and a month after 31 January is the last day of February.
/// </summary>
/// <param name="Amount">How many units, from <see cref="Least"/> to <see cref="Most"/>.</param>
/// <param name="Unit">The unit.</param>
public sealed record Postponement(int Amount, PostponeUnit Unit)
{
    /// <summary>The smallest number a reminder is postponed by.</summary>
    public const int Least = 1;

    /// <summary>The largest number a reminder is postponed by.</summary>
    public const int Most = 99;

    /// <summary>The postponement the user asked for, as a surface received it.</summary>
    /// <exception cref="FormatException">The number is missing or outside 1 to 99, or the unit is missing.</exception>
    public static Postponement Of(int? amount, PostponeUnit? unit) =>
        amount is >= Least and <= Most && unit is { } given
            ? new Postponement(amount.Value, given)
            : throw new FormatException("Postpone takes a number from 1 to 99 and a unit: hours, days or months.");
}
