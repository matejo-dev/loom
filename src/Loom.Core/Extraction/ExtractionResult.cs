namespace Loom.Core.Extraction;

/// <summary>
/// The typed result of the extract operation for one source text.
/// It is the core's input type: turning it into a candidate plan is core logic.
/// </summary>
public sealed record ExtractionResult(
    IReadOnlyList<ExtractedStep> Steps,
    IReadOnlyList<ExtractedSuggestion> Suggestions,
    IReadOnlyList<CommitmentByOther> CommitmentsByOthers)
{
    /// <summary>
    /// The decisions a meeting took, each with the words of the transcript that support it:
    /// asked only when the source is a transcript, so empty for every other source kind and for every answer stored before
    /// this field existed. As the extraction returned them: the core checks each quote against the meeting's passages.
    /// </summary>
    public IReadOnlyList<ExtractedDecision> Decisions { get; init; } = [];
}

/// <summary>A decision taken in a meeting, as the extraction read it from a transcript.</summary>
/// <param name="Text">The decision, in the extraction's words.</param>
/// <param name="Quote">The words of the transcript that support it, meant to be verbatim.</param>
public sealed record ExtractedDecision(string Text, string Quote);

/// <summary>Something the user committed to do, as the extraction read it.</summary>
/// <param name="Action">What the step does.</param>
/// <param name="Trigger">What makes the step due.</param>
/// <param name="Conditions">Condition texts; meaningful only for <see cref="ExtractedTrigger.Condition"/>.</param>
/// <param name="References">PR numbers, work item numbers, people, meeting titles, as written in the source.</param>
/// <param name="DueDate">The absolute date for <see cref="ExtractedTrigger.Time"/>, otherwise null.</param>
/// <param name="Description">Free text; not scored deterministically.</param>
/// <param name="OwnerStated">
/// Whether the source states who owns the step. False for something to do whose owner the source
/// does not state: it is still a step, neither attributed to the user nor dropped, and the confirmation asks whose it is.
/// True for the user's own commitments, and for every answer stored before this property existed.
/// </param>
public sealed record ExtractedStep(
    ExtractedAction Action,
    ExtractedTrigger Trigger,
    IReadOnlyList<string> Conditions,
    IReadOnlyList<string> References,
    DateOnly? DueDate,
    string Description,
    bool OwnerStated = true);

/// <summary>Something the user might want to track but did not commit to.</summary>
public sealed record ExtractedSuggestion(string Text);

/// <summary>A commitment made by someone other than the user.</summary>
public sealed record CommitmentByOther(string Person, string Text);

/// <summary>
/// The action of an extracted step: the kind of work the source names. The extraction's vocabulary,
/// not the core's; the core keeps every value under the same name.
/// </summary>
public enum ExtractedAction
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
/// What makes an extracted step due, as the extraction read it. The core maps it to its own triggers:
/// <see cref="Manual"/> has none, <see cref="Condition"/> becomes user-asserted triggers.
/// </summary>
public enum ExtractedTrigger
{
    PrCompleted,
    WorkItemState,
    MeetingEnded,
    Time,
    AfterPreviousStep,
    Manual,
    Condition,
}
