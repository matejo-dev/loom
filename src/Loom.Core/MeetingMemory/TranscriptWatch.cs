using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// A service holding the transcripts of the user's meetings, as an adapter reads it: Teams, and Fireflies, behind one port. Each is asked for the meeting the watch
/// holds, not for an event id alone: Teams reads by the event's id, Fireflies matches by the meeting chat's thread and the
/// start. The meeting's subject, times and attendees are the calendar's, never the transcript's.
/// </summary>
public interface ITranscriptSource
{
    /// <summary>The key of the source's own record, which holds its failures and its notice.</summary>
    SourceKey Name { get; }

    /// <summary>The source in plain words, for its notice.</summary>
    string DisplayName { get; }

    /// <summary>
    /// What a try finds for <paramref name="meeting"/>: its transcripts, none yet, a meeting that was not online, or why it
    /// could not be read. <see cref="SourceFailureKind.NotAvailable"/> says the connector is gone.
    /// </summary>
    Task<TranscriptRead> ReadAsync(WatchedMeeting meeting, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the source holds <paramref name="meeting"/>, asked before it is offered as the other source of a missing
    /// transcript, without reading the transcript itself.
    /// </summary>
    Task<TranscriptCheck> CheckAsync(WatchedMeeting meeting, CancellationToken cancellationToken);
}

/// <summary>The meeting of a transcript watch as a source is asked for it.</summary>
/// <param name="EventId">The calendar event's id.</param>
/// <param name="Subject">Its subject, from the calendar: Fireflies matches a meeting with no chat thread by it.</param>
/// <param name="Start">Its start, from the calendar.</param>
/// <param name="End">Its end, from the calendar.</param>
/// <param name="ChatThread">
/// The thread of its Teams meeting chat, <c>19:meeting_…@thread.v2</c>, from the calendar read; null for a meeting
/// that is not a Teams meeting.
/// </param>
public sealed record WatchedMeeting(string EventId, string Subject, DateTimeOffset Start, DateTimeOffset End, string? ChatThread);

/// <summary>A source of meeting transcripts, as the settings and the store name it.</summary>
public enum TranscriptService
{
    /// <summary>Teams, through the Microsoft 365 connector.</summary>
    Teams,

    /// <summary>Fireflies, through its connector.</summary>
    Fireflies,
}

/// <summary>
/// What loom does when the first source has no transcript after the grace period: the
/// setting <c>Transcripts:WhenMissing</c>.
/// </summary>
public enum TranscriptWhenMissing
{
    /// <summary>The transcript is missing, with the other source among its answers when that source has the meeting.</summary>
    Ask,

    /// <summary>The watch moves to the other source, with no notice.</summary>
    Other,

    /// <summary>The transcript is missing, with "Paste it", "Give a file" and "Skip" only.</summary>
    Nothing,
}

/// <summary>What the other source answered for a missing transcript.</summary>
public enum OtherSourceAnswer
{
    /// <summary>Not asked, or its answer could not be had.</summary>
    Unknown,

    /// <summary>It holds the meeting: "Take it from" that source is offered.</summary>
    HasIt,

    /// <summary>It does not hold the meeting.</summary>
    None,
}

/// <summary>What a source answered when asked whether it holds a meeting.</summary>
/// <param name="Answer">Whether it holds it; <see cref="OtherSourceAnswer.Unknown"/> when the check failed.</param>
/// <param name="Failure">Why the check failed; null unless it did.</param>
/// <param name="Calls">The provider calls the check cost.</param>
public sealed record TranscriptCheck(OtherSourceAnswer Answer, SourceFailure? Failure, IReadOnlyList<ProviderCall> Calls)
{
    /// <summary>The source holds the meeting.</summary>
    public static TranscriptCheck HasIt(params ProviderCall[] calls) => new(OtherSourceAnswer.HasIt, null, calls);

    /// <summary>The source does not hold the meeting.</summary>
    public static TranscriptCheck None(params ProviderCall[] calls) => new(OtherSourceAnswer.None, null, calls);

    /// <summary>The check failed.</summary>
    public static TranscriptCheck Failed(SourceFailureKind kind, string detail, params ProviderCall[] calls) =>
        new(OtherSourceAnswer.Unknown, new SourceFailure(kind, detail), calls);
}

/// <summary>What one try of a transcript watch found.</summary>
public enum TranscriptReadOutcome
{
    /// <summary>One transcript or more.</summary>
    Found,

    /// <summary>The meeting is online and has no transcript yet (<c>transcripts: []</c>).</summary>
    NotYet,

    /// <summary>The event's details carry no <c>meetingTranscriptUrl</c>: the meeting was not online.</summary>
    NotOnline,

    /// <summary>The try could not be read or did not read what it was asked; no transcript is taken from it.</summary>
    Failed,
}

/// <summary>What a read of a meeting's transcripts answered.</summary>
/// <param name="Outcome">What the try found.</param>
/// <param name="Transcripts">The transcripts found; empty unless <see cref="TranscriptReadOutcome.Found"/>.</param>
/// <param name="Failure">Why the try failed; null unless <see cref="TranscriptReadOutcome.Failed"/>.</param>
/// <param name="Calls">
/// The provider calls the try cost, recorded as <see cref="LlmOperation.ReadTranscript"/> for Teams and
/// <see cref="LlmOperation.ReadFireflies"/> for Fireflies.
/// </param>
public sealed record TranscriptRead(
    TranscriptReadOutcome Outcome,
    IReadOnlyList<TeamsTranscript> Transcripts,
    SourceFailure? Failure,
    IReadOnlyList<ProviderCall> Calls)
{
    /// <summary>The meeting's transcripts.</summary>
    public static TranscriptRead Found(IReadOnlyList<TeamsTranscript> transcripts, params ProviderCall[] calls) =>
        new(TranscriptReadOutcome.Found, transcripts, null, calls);

    /// <summary>No transcript yet.</summary>
    public static TranscriptRead NotYet(params ProviderCall[] calls) => new(TranscriptReadOutcome.NotYet, [], null, calls);

    /// <summary>The meeting was not online.</summary>
    public static TranscriptRead NotOnline(params ProviderCall[] calls) => new(TranscriptReadOutcome.NotOnline, [], null, calls);

    /// <summary>The try failed.</summary>
    public static TranscriptRead Failed(SourceFailureKind kind, string detail, params ProviderCall[] calls) =>
        new(TranscriptReadOutcome.Failed, [], new SourceFailure(kind, detail), calls);
}

/// <summary>
/// One transcript of a meeting as a connector gives it: Teams' WebVTT, or Fireflies' sentence lines
/// <c>[mm:ss - mm:ss] Family, Given: text</c>, both read by <see cref="TranscriptPassages"/>.
/// </summary>
/// <param name="Id">The transcript's id.</param>
/// <param name="CreatedAt">When it was created; a meeting's transcripts are joined in this order.</param>
/// <param name="EndedAt">When it ended, or null when not given.</param>
/// <param name="Content">Its WebVTT text with voice tags.</param>
public sealed record TeamsTranscript(string Id, DateTimeOffset CreatedAt, DateTimeOffset? EndedAt, string Content);

/// <summary>Where a transcript watch is.</summary>
public enum TranscriptWatchState
{
    /// <summary>Read at every poll after the meeting's end until a transcript comes or the grace period has passed.</summary>
    Waiting,

    /// <summary>A transcript was found and the meeting is in meeting memory.</summary>
    Found,

    /// <summary>The meeting was not online.</summary>
    NotOnline,

    /// <summary>The grace period passed with no transcript; listed in the panel.</summary>
    Missing,

    /// <summary>The user answered "Skip".</summary>
    Skipped,

    /// <summary>The user pasted the transcript with the meeting's event.</summary>
    Pasted,

    /// <summary>The meeting was cancelled or left the calendar.</summary>
    Cancelled,
}

/// <summary>
/// One transcript watch as the store keeps it (schema 23): a meeting of the calendar read,
/// watched from its end until its transcript comes or the user answers.
/// </summary>
/// <param name="Event">The calendar event's id.</param>
/// <param name="Subject">The meeting's subject, from the calendar.</param>
/// <param name="Start">Its start, from the calendar.</param>
/// <param name="End">Its end, from the calendar; the grace period runs from it.</param>
/// <param name="Attendees">Its organizer and attendees with their addresses, from the calendar.</param>
/// <param name="State">Where the watch is.</param>
/// <param name="Tries">How many reads were made for it.</param>
/// <param name="LastTryAt">When the last read was made, or null before the first.</param>
/// <param name="LastOutcome">What the last read found, or null before the first.</param>
/// <param name="Meeting">The meeting of meeting memory once found or pasted, else null.</param>
/// <param name="OpenedAt">When the watch was opened.</param>
/// <param name="ClosedAt">When it stopped, or null while it is waiting or missing.</param>
public sealed record TranscriptWatch(
    string Event,
    string Subject,
    DateTimeOffset Start,
    DateTimeOffset End,
    IReadOnlyList<CalendarPerson> Attendees,
    TranscriptWatchState State,
    int Tries,
    DateTimeOffset? LastTryAt,
    TranscriptReadOutcome? LastOutcome,
    MeetingId? Meeting,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt)
{
    /// <summary>
    /// The thread of the meeting's Teams chat, from the calendar read (schema 27); null for a
    /// meeting that is not a Teams meeting, and for a watch stored before schema 27.
    /// </summary>
    public string? ChatThread { get; init; }

    /// <summary>The source the watch is trying now: the primary one until it moves.</summary>
    public TranscriptService Source { get; init; } = TranscriptService.Teams;

    /// <summary>
    /// When the watch moved to the other source, by the user's answer or by <c>Transcripts:WhenMissing</c> <c>other</c>; null
    /// while it tries the primary source, whose grace period runs from the meeting's end.
    /// </summary>
    public DateTimeOffset? MovedAt { get; init; }

    /// <summary>What the other source answered when asked whether it holds the meeting.</summary>
    public OtherSourceAnswer OtherAnswer { get; init; } = OtherSourceAnswer.Unknown;
}

/// <summary>One watch still waiting or missing, as <c>list_meetings</c> lists it.</summary>
/// <param name="Event">The calendar event's id, which <c>skip_transcript</c> and <c>add_transcript</c> take.</param>
/// <param name="Subject">The meeting's subject.</param>
/// <param name="Start">Its start.</param>
/// <param name="End">Its end.</param>
/// <param name="Attendees">Its organizer and attendees by name, "Given Family".</param>
/// <param name="State">Waiting or missing.</param>
/// <param name="Tries">How many reads were made for it.</param>
/// <remarks>Two summaries are equal when their fields are, the attendees compared name by name in order.</remarks>
public sealed record TranscriptWatchSummary(
    string Event,
    string Subject,
    DateTimeOffset Start,
    DateTimeOffset End,
    IReadOnlyList<string> Attendees,
    TranscriptWatchState State,
    int Tries)
{
    /// <summary>The source the watch is trying, or tried last.</summary>
    public TranscriptService Source { get; init; } = TranscriptService.Teams;

    /// <summary>What the other source answered for a missing transcript.</summary>
    public OtherSourceAnswer OtherAnswer { get; init; } = OtherSourceAnswer.Unknown;

    public bool Equals(TranscriptWatchSummary? other) =>
        other is not null
        && Event == other.Event && Subject == other.Subject && Start == other.Start && End == other.End
        && Attendees.SequenceEqual(other.Attendees, StringComparer.Ordinal) && State == other.State && Tries == other.Tries
        && Source == other.Source && OtherAnswer == other.OtherAnswer;

    public override int GetHashCode() => HashCode.Combine(Event, Subject, Start, End, Attendees.Count, State, Tries, (Source, OtherAnswer));
}

/// <summary>What <c>list_meetings</c> answers.</summary>
/// <param name="Meetings">The meetings of meeting memory, latest start first.</param>
/// <param name="Watches">The transcript watches still waiting or missing, latest start first.</param>
public sealed record MeetingList(IReadOnlyList<MeetingSummary> Meetings, IReadOnlyList<TranscriptWatchSummary> Watches);
