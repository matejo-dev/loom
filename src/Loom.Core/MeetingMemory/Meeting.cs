using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// One meeting of meeting memory: its subject, times and attendees, kept so that they
/// outlive the calendar's window, until the user deletes it. Its passages and its decisions are kept beside it.
/// </summary>
/// <param name="Id">The meeting's id.</param>
/// <param name="Subject">The meeting's subject, as given.</param>
/// <param name="Start">When it started, as given.</param>
/// <param name="End">When it ended, or null when it was not given.</param>
/// <param name="Attendees">The people invited, by name, as given; empty when none was given.</param>
/// <param name="Origin">Where the transcript came from.</param>
/// <param name="EventId">The calendar event's id when there is one; null for a transcript given by hand.</param>
/// <param name="AddedAt">When loom received it.</param>
public sealed record Meeting(
    MeetingId Id,
    string Subject,
    DateTimeOffset Start,
    DateTimeOffset? End,
    IReadOnlyList<string> Attendees,
    MeetingOrigin Origin,
    string? EventId,
    DateTimeOffset AddedAt)
{
    /// <summary>
    /// The attendees' e-mail addresses, in the order of <see cref="Attendees"/>, when the meeting came from the calendar; empty for a transcript given by hand.
    /// </summary>
    public IReadOnlyList<string> AttendeeAddresses { get; init; } = [];
}

/// <summary>Where a meeting's transcript came from.</summary>
public enum MeetingOrigin
{
    /// <summary>Given by the user as text, through <c>add_transcript</c> or the panel's form.</summary>
    Pasted,

    /// <summary>Read from Teams after the meeting's end.</summary>
    Teams,

    /// <summary>Read from a <c>.vtt</c>, <c>.docx</c> or <c>.pdf</c> file the user gave.</summary>
    File,

    /// <summary>Read from Fireflies after the meeting's end.</summary>
    Fireflies,
}

/// <summary>
/// Consecutive turns of one speaker in a transcript, merged.
/// </summary>
/// <param name="Number">Its place in the meeting, from 1.</param>
/// <param name="Speaker">The speaker as written, "Given Family" when the transcript wrote "Family, Given".</param>
/// <param name="Offset">How far into the meeting its first cue started; null for plain lines, which carry no time.</param>
/// <param name="Text">What was said, the cues' texts joined by one space.</param>
public sealed record Passage(int Number, string Speaker, TimeSpan? Offset, string Text);

/// <summary>
/// A decision kept in meeting memory: its quote was found in one passage, ignoring case,
/// and is kept with the passage's own characters.
/// </summary>
/// <param name="Id">The decision's id.</param>
/// <param name="Text">The decision, in the extraction's words.</param>
/// <param name="Quote">The supporting words as the passage writes them.</param>
/// <param name="Passage">The number of the passage the quote was found in.</param>
public sealed record MeetingDecision(MeetingDecisionId Id, string Text, string Quote, int Passage);

/// <summary>What happened to one transcript given to loom (<c>add_transcript</c>).</summary>
/// <param name="Meeting">The meeting it was kept as.</param>
/// <param name="Passages">How many passages it was read into.</param>
/// <param name="Excerpt">The excerpt that holds the extraction's input, its source <c>meeting:&lt;id&gt;</c>.</param>
/// <param name="Status">The excerpt's status after this command.</param>
/// <param name="Candidate">The one candidate made of the user's steps, when there are any.</param>
/// <param name="Decisions">How many decisions were kept, their quotes found.</param>
/// <param name="DecisionsDropped">How many decisions were dropped because their quote was not found in any passage.</param>
public sealed record TranscriptIntake(
    MeetingId Meeting,
    int Passages,
    ExcerptId Excerpt,
    ExcerptStatus Status,
    PlanId? Candidate,
    int Decisions,
    int DecisionsDropped);

/// <summary>One meeting as <c>list_meetings</c> lists it.</summary>
/// <param name="Id">The meeting.</param>
/// <param name="Subject">Its subject.</param>
/// <param name="Start">When it started.</param>
/// <param name="End">When it ended, or null when not given.</param>
/// <param name="Attendees">The people invited, by name, as the meeting keeps them; empty when none was given.</param>
/// <param name="Origin">Where its transcript came from.</param>
/// <param name="Passages">How many passages it holds.</param>
/// <param name="Decisions">How many decisions it holds.</param>
/// <remarks>Two summaries are equal when their fields are, the attendees compared name by name in order.</remarks>
public sealed record MeetingSummary(
    MeetingId Id,
    string Subject,
    DateTimeOffset Start,
    DateTimeOffset? End,
    IReadOnlyList<string> Attendees,
    MeetingOrigin Origin,
    int Passages,
    int Decisions)
{
    public bool Equals(MeetingSummary? other) =>
        other is not null
        && Id == other.Id && Subject == other.Subject && Start == other.Start && End == other.End
        && Attendees.SequenceEqual(other.Attendees, StringComparer.Ordinal) && Origin == other.Origin
        && Passages == other.Passages && Decisions == other.Decisions;

    public override int GetHashCode() => HashCode.Combine(Id, Subject, Start, End, Attendees.Count, Origin, Passages, Decisions);
}

/// <summary>One meeting as <c>get_meeting</c> reads it.</summary>
/// <param name="Meeting">The meeting.</param>
/// <param name="Passages">How many passages it holds.</param>
/// <param name="Decisions">Its decisions with their quotes, in the order of the extraction's answer.</param>
/// <param name="DecisionsDropped">How many decisions of the answer were dropped, their quote not found.</param>
/// <param name="CommitmentsByOthers">Other people's commitments, kept as context.</param>
/// <param name="Plan">The candidate or plan made from it, or null when the user had no step in it or it is not analysed yet.</param>
public sealed record MeetingDetail(
    Meeting Meeting,
    int Passages,
    IReadOnlyList<MeetingDecision> Decisions,
    int DecisionsDropped,
    IReadOnlyList<CommitmentByOther> CommitmentsByOthers,
    PlanId? Plan);
