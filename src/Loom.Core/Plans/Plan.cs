using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Core.Plans;

/// <summary>
/// The steps from one source. <i>Candidate</i> is a status, not a type: the same steps are edited
/// in place and confirmed by one transition.
/// </summary>
/// <param name="Id">The plan's id.</param>
/// <param name="Status">Candidate, confirmed or rejected.</param>
/// <param name="Excerpt">The excerpt the plan was extracted from.</param>
/// <param name="Source">The source of that excerpt.</param>
/// <param name="SourceTimestamp">When the source was written; relative dates were resolved against it.</param>
/// <param name="CreatedAt">When loom proposed the candidate.</param>
/// <param name="Steps">The steps, in the order of the source.</param>
/// <param name="CommitmentsByOthers">Context: what other people committed to in the same source.</param>
/// <param name="PromptVersion">The prompt version of the extraction that produced the candidate.</param>
/// <param name="Edited">True once the user changed the candidate before confirming it.</param>
/// <param name="PresentedAt">When a read first returned the candidate to the user (the noise log's "presented"), or null.</param>
/// <param name="ConfirmedInShadowMode">
/// True for a plan confirmed in shadow mode that still had a pending step when plan evaluation first opened the
/// store. Such a plan is never evaluated: its triggers do not latch and its
/// steps never become due. It is listed with the candidates until the user confirms it again, which clears the mark.
/// </param>
/// <param name="Private">True for a private item.</param>
/// <param name="MergedInto">
/// For a candidate merged into another: the plan that took its steps. Such a plan is
/// rejected with the reason <see cref="RejectionReason.Merged"/>; null for every other plan.
/// </param>
/// <remarks>Equality is by value, lists included: the same plan read twice from the store is equal to itself.</remarks>
public sealed record Plan(
    PlanId Id,
    PlanStatus Status,
    ExcerptId Excerpt,
    SourceKey Source,
    DateTimeOffset SourceTimestamp,
    DateTimeOffset CreatedAt,
    IReadOnlyList<Step> Steps,
    IReadOnlyList<CommitmentByOther> CommitmentsByOthers,
    string PromptVersion,
    bool Edited,
    DateTimeOffset? PresentedAt,
    bool ConfirmedInShadowMode = false,
    bool Private = false,
    PlanId? MergedInto = null)
{
    /// <summary>
    /// A confirmed plan is complete when every step is done or dropped; derived, never stored.
    /// </summary>
    public bool Complete => Status == PlanStatus.Confirmed && Steps.All(s => s.State is StepState.Done or StepState.Dropped);

    public bool Equals(Plan? other) =>
        other is not null
        && (Id, Status, Excerpt, Source, SourceTimestamp, CreatedAt, PromptVersion, Edited, PresentedAt, ConfirmedInShadowMode, Private, MergedInto)
            == (other.Id, other.Status, other.Excerpt, other.Source, other.SourceTimestamp, other.CreatedAt, other.PromptVersion,
                other.Edited, other.PresentedAt, other.ConfirmedInShadowMode, other.Private, other.MergedInto)
        && Steps.SequenceEqual(other.Steps)
        && CommitmentsByOthers.SequenceEqual(other.CommitmentsByOthers);

    public override int GetHashCode() => HashCode.Combine(Id, Status);
}

/// <summary>One step of a plan.</summary>
/// <param name="Id">The step's id.</param>
/// <param name="Action">What the step does.</param>
/// <param name="Description">Free text from the source, editable by the user.</param>
/// <param name="References">
/// PRs, work items, people and meetings as written in the source, each with the PR or work item loom resolved it to,
/// if any.
/// </param>
/// <param name="Triggers">What the step waits for; all must hold (AND). Empty means due at confirmation.</param>
/// <param name="State">Exactly one of pending, due, done, dropped.</param>
/// <param name="PossibleDuplicateOf">
/// The step proposed before from the same source that this step equals in everything but its description, or null. It is shown to the user, who keeps, edits or removes the step as any other.
/// </param>
/// <param name="Recurrence">
/// How often a due step is asked about again while no decision about it is open, or null. Set only by the
/// user with <c>edit_step</c>, never by the extraction.
/// </param>
/// <param name="NextPromptAt">
/// The step's next prompt time: when a due step with no open or presented decision gets a new one. Set by a
/// snooze and by the recurrence; null when nothing will ask again.
/// </param>
/// <param name="Late">
/// On a step made due by a time trigger that latched more than one poll interval after its instant: that
/// instant, the original due time shown to the user. Null otherwise. A mark, not a state.
/// </param>
/// <param name="OwnerNotStated">
/// True for a step whose owner the source does not state, until the user answers "yours, someone else's (who?),
/// or nobody's?". Such a step is never the user's by default: on a confirmed plan it stays pending, is never
/// evaluated, and its question is listed in the digest until answered.
/// </param>
/// <param name="NoPrompt">
/// True for a step written down with no reminder (the <c>list</c> choice of
/// <c>QuickAdd:NoDate</c> or "No reminder"): pending with no trigger, never evaluated, so never due, never in a flyout or a
/// digest; listed in the panel's list until the user marks it done or drops it. A due time set on it later clears the mark.
/// </param>
/// <remarks>Equality is by value, lists included: the same step read twice from the store is equal to itself.</remarks>
public sealed record Step(
    StepId Id,
    StepAction Action,
    string Description,
    IReadOnlyList<StepReference> References,
    IReadOnlyList<Trigger> Triggers,
    StepState State,
    PossibleDuplicate? PossibleDuplicateOf = null,
    TimeSpan? Recurrence = null,
    DateTimeOffset? NextPromptAt = null,
    DateTimeOffset? Late = null,
    bool OwnerNotStated = false,
    bool NoPrompt = false)
{
    /// <summary>
    /// Why a pending step cannot become due as things stand: the reason of the first PR or work item
    /// it waits on that its tracker last read abandoned, closed without merging or not found; null otherwise. A mark derived
    /// from the step's triggers, not a fifth state: the step stays pending and its next read may clear it.
    /// </summary>
    public string? Blocked =>
        State == StepState.Pending
            ? Triggers.OfType<WatchedTrigger>().Where(t => t.LatchedAt is null).Select(t => t.Blocked).FirstOrDefault(b => b is not null)
            : null;

    /// <summary>
    /// The person, as typed, of a line that waits on a meeting with someone none of today's events read showed: loom has still to read the calendar for that person, once, at the next poll it can, and to
    /// ask in the digest which meeting it is. Null once that read found meetings or found none, or cannot be made, and on
    /// every other step.
    /// </summary>
    public string? FindMeetingWith { get; init; }

    public bool Equals(Step? other) =>
        other is not null
        && Id == other.Id
        && Action == other.Action
        && string.Equals(Description, other.Description, StringComparison.Ordinal)
        && References.SequenceEqual(other.References)
        && Triggers.SequenceEqual(other.Triggers)
        && State == other.State
        && PossibleDuplicateOf == other.PossibleDuplicateOf
        && Recurrence == other.Recurrence
        && NextPromptAt == other.NextPromptAt
        && Late == other.Late
        && OwnerNotStated == other.OwnerNotStated
        && NoPrompt == other.NoPrompt
        && string.Equals(FindMeetingWith, other.FindMeetingWith, StringComparison.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Id, Action, State);
}

/// <summary>
/// One reference of a step: the text the source gave and, when loom resolved it, the PR or work item it names.
/// A null <paramref name="Resolved"/> is what the user sees as unresolved.
/// </summary>
/// <param name="Text">The reference as written in the source, or as the user edited it.</param>
/// <param name="Resolved">The PR or work item it was resolved to, or null.</param>
public sealed record StepReference(string Text, ResolvedReference? Resolved = null);

/// <summary>
/// A PR or work item of a work tracker that a reference was resolved to. Two references name the same PR or work item when their tracker and locator are equal.
/// </summary>
/// <param name="Tracker">The tracker id, <c>{kind}:{name}</c>, e.g. <c>ado:example</c>.</param>
/// <param name="Kind">PR or work item; for the core an issue of another tracker is a work item.</param>
/// <param name="Locator">
/// The tracker's own address of the PR or work item, opaque to the core like a watermark: the tracker writes it and reads
/// it back for every later call.
/// </param>
/// <param name="Display">What the user reads: <c>PR 7001</c>, <c>work item 4512</c>.</param>
/// <param name="Title">Its title when it was resolved, shown so that the user can tell a wrong resolution.</param>
public sealed record ResolvedReference(string Tracker, ReferenceKind Kind, string Locator, string Display, string Title);

public enum ReferenceKind
{
    PullRequest,
    WorkItem,
}

/// <summary>The earlier step a step may duplicate: enough for the user to tell which one it is.</summary>
/// <param name="Plan">The plan the earlier step was proposed in, whatever became of it.</param>
/// <param name="Step">The earlier step's id in that plan.</param>
/// <param name="Description">The earlier step's description, as the source proposed it.</param>
public sealed record PossibleDuplicate(PlanId Plan, StepId Step, string Description);

public enum PlanStatus
{
    Candidate,
    Confirmed,
    Rejected,
}

/// <summary>The four states of a step; blocked, late and snoozed are marks, not states.</summary>
public enum StepState
{
    Pending,
    Due,
    Done,
    Dropped,
}

/// <summary>
/// The core's actions. Same names as the extraction's, but the core's own vocabulary: the core carries
/// out <see cref="CreateWorkItem"/>, <see cref="UpdateWorkItem"/> and <see cref="PrepareMeeting"/>; every other action
/// is a reminder that keeps its name, so the user sees the kind of work.
/// </summary>
/// <remarks>
/// NOTE: nothing is carried out yet, so no code tells the three apart from the reminders.
/// The action runner and the reminder must treat every action outside the three as a reminder.
/// </remarks>
public enum StepAction
{
    CreateWorkItem,
    UpdateWorkItem,
    PrepareMeeting,
    Remind,
    RequestFromUser,
    SendMessage,
    WriteDocument,
    ChangeCode,
    ReviewPullRequest,
    Decide,
    Investigate,
}

/// <summary>
/// The reasons a user gives when rejecting a candidate. <see cref="AlreadyDone"/> is also
/// the one reason a confirmation can carry: confirmed as already done.
/// </summary>
public enum RejectionReason
{
    NotACommitment,
    Duplicate,
    AlreadyDone,
    Other,

    /// <summary>
    /// Merged into another candidate: the reason loom writes when the user merges
    /// candidates, never one the user gives; the noise counts show it on its own line.
    /// </summary>
    Merged,
}

/// <summary>One thing a step waits for.</summary>
public abstract record Trigger
{
    /// <summary>
    /// When the trigger latched: once satisfied it stays satisfied, so it fires exactly once. Null
    /// while it does not hold.
    /// </summary>
    public DateTimeOffset? LatchedAt { get; init; }

    /// <summary>
    /// The text of the condition this trigger was bound from, kept so that the user still sees
    /// what the step waits for; on a watched trigger made at extraction, the text the step waited on before it was watched.
    /// Either way, the text a binding names it by. Null on any other trigger. A
    /// <see cref="UserAssertedTrigger"/> carries its text itself.
    /// </summary>
    public string? Condition { get; init; }
}

/// <summary>
/// A trigger on a PR or a work item that its work tracker watches. It is read at
/// every poll from the plan's confirmation until it latches, never before, and latches on the first read that
/// finds what it waits for.
/// </summary>
/// <param name="Reference">The PR or work item, as its tracker resolved it; the tracker id routes every read.</param>
public abstract record WatchedTrigger(ResolvedReference Reference) : Trigger
{
    /// <summary>
    /// Why the step cannot become due as things stand, as the last read found it: the PR abandoned or closed without
    /// merging, the PR or work item not found. Null when the last read found nothing in the way; a later
    /// read that finds the PR active again clears it.
    /// </summary>
    public string? Blocked { get; init; }

    /// <summary>
    /// Where the next read of the item starts, written by its tracker and opaque to the core like a source's watermark;
    /// null until the first read, which starts from the source's timestamp.
    /// </summary>
    public Watermark? Watermark { get; init; }
}

/// <summary>The step waits until the PR is completed; on GitHub, merged.</summary>
public sealed record PullRequestTrigger(ResolvedReference Reference) : WatchedTrigger(Reference);

/// <summary>
/// The step waits until the work item reaches <paramref name="State"/>, the state the user picked when confirming, or the
/// one preselected for them.
/// </summary>
/// <param name="Reference">The work item.</param>
/// <param name="State">The state that latches the trigger, spelled as the work item's type names it.</param>
/// <param name="States">
/// Every state of the work item's type, in the type's order, kept so that the confirmation can show the others beside the
/// one preselected.
/// </param>
public sealed record WorkItemStateTrigger(ResolvedReference Reference, string State, IReadOnlyList<string> States) : WatchedTrigger(Reference)
{
    public bool Equals(WorkItemStateTrigger? other) =>
        base.Equals(other)
        && string.Equals(State, other!.State, StringComparison.Ordinal)
        && States.SequenceEqual(other.States, StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), State);
}

/// <summary>The step waits until another step of the same plan is done.</summary>
public sealed record AfterStepTrigger(StepId Step) : Trigger;

/// <summary>The step waits until an absolute time.</summary>
public sealed record TimeTrigger(DateTimeOffset At) : Trigger;

/// <summary>
/// The step waits until a meeting of the user's calendar ends: bound from a line
/// that waits on a meeting with someone, at capture from today's read or from the digest after a read for that person. It
/// latches on the first poll at or after <paramref name="End"/>. A read that sees the meeting moved changes its end; one
/// that sees it cancelled, or that covers its day and no longer has it, turns it back into the condition, with
/// <paramref name="Subject"/> in its text. Its <see cref="Trigger.Condition"/> is the clause the line waited on.
/// </summary>
/// <param name="EventId">The calendar's id of the event.</param>
/// <param name="Subject">The meeting's subject, kept only for the condition's text and the card's words.</param>
/// <param name="Start">When the meeting starts, for the card's words.</param>
/// <param name="End">When the meeting ends: when the step is due.</param>
/// <param name="With">The attendee the line named, as the calendar writes the name, with the address.</param>
public sealed record MeetingTrigger(string EventId, string Subject, DateTimeOffset Start, DateTimeOffset End, CalendarPerson With) : Trigger;

/// <summary>
/// The step waits until the user says it happened. A condition is one; so is a PR, work item or meeting
/// reference loom cannot resolve, which keeps the text the source gave.
/// </summary>
public sealed record UserAssertedTrigger(string Text) : Trigger
{
    /// <summary>
    /// True for a condition bound to mentions: still asserted by the
    /// user, whose yes alone latches it, but every new mention of the user is checked against it and a match is proposed
    /// as a decision. False for "I will tell you".
    /// </summary>
    public bool Mentions { get; init; }
}

/// <summary>One state transition of a plan, kept forever as its history.</summary>
/// <param name="Plan">The plan that changed.</param>
/// <param name="At">When.</param>
/// <param name="Kind">What happened.</param>
/// <param name="Reason">
/// Set for a rejection; on a confirmation, <see cref="RejectionReason.AlreadyDone"/> for one as already done
/// and null otherwise; null on every other event.
/// </param>
/// <param name="Note">The user's free-text note, if any.</param>
/// <param name="Step">The step the event is about, for the step events; null on a plan's own events.</param>
public sealed record PlanEvent(
    PlanId Plan,
    DateTimeOffset At,
    PlanEventKind Kind,
    RejectionReason? Reason,
    string? Note,
    StepId? Step = null);

/// <remarks>
/// The step events record a step's transitions and the user's changes to a confirmed plan's
/// steps, each with its step, so that the plan's history shows them.
/// </remarks>
public enum PlanEventKind
{
    Proposed,
    Edited,
    Confirmed,
    Rejected,
    StepDue,
    StepDone,
    StepDropped,
    StepEdited,
    ConditionBound,

    /// <summary>
    /// A plan confirmed in shadow mode confirmed again, as usual or as already done (reason
    /// <see cref="RejectionReason.AlreadyDone"/>). Not a <see cref="Confirmed"/>: the candidate was answered once, in
    /// shadow mode, and the noise counts must not count it twice.
    /// </summary>
    Reconfirmed,

    /// <summary>
    /// A private item added by the user: the one event that creates it, confirmed from the start. Neither
    /// <see cref="Proposed"/> nor <see cref="Confirmed"/>: no candidate was proposed or answered, and the noise counts must
    /// not count one.
    /// </summary>
    PrivateItemAdded,

    /// <summary>
    /// An answer given on a card undone: the plan's rows are back as they were before the
    /// answer, and its history keeps the answer's own events and this one, on every plan the answer changed.
    /// </summary>
    AnswerUndone,

    /// <summary>
    /// The file of the image kept with a step deleted, <c>Capture:ImageDaysKept</c> days after the step was done or dropped,
    /// with the step. The image's row stays, marked deleted.
    /// </summary>
    ImageDeleted,
}
