using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Presenting;
using Loom.Core.Storage;

namespace Loom.Core.MeetingMemory;

/// <summary>Puts a meeting and its passages in meeting memory, once per meeting.</summary>
internal sealed class MeetingIntake(LoomSettings settings)
{
    // The subject-and-start half of the same meeting: the same subject, ignoring case and outer
    // spaces, and the same start, as an instant whatever its offset. The calendar event's half is HeldMeeting's.
    private static bool SameMeeting(Meeting held, string subject, DateTimeOffset start) =>
        string.Equals(held.Subject.Trim(), subject, StringComparison.OrdinalIgnoreCase) && held.Start == start;

    // The meeting loom already holds that is the same as this one: the one of
    // the same calendar event, or else the one of the same subject and start; null for none.
    internal static Meeting? HeldMeeting(IStoreTransaction tx, Meeting meeting)
    {
        var held = tx.Meetings.List();
        return held.FirstOrDefault(m => meeting.EventId is { } eventId && string.Equals(m.EventId, eventId, StringComparison.Ordinal))
            ?? held.FirstOrDefault(m => SameMeeting(m, meeting.Subject, meeting.Start));
    }

    // Meeting memory's one way in, for a transcript pasted and for one read from Teams: the meeting with its passages, and the excerpt the extraction reads, pending, timed at the meeting's
    // end in the user's zone so that "tomorrow" is the day after the meeting. Null, with nothing kept, when loom already holds
    // the same meeting, so that it never doubles its passages or its candidate.
    internal Excerpt? AddMeeting(IStoreTransaction tx, Meeting meeting, IReadOnlyList<Passage> passages, DateTimeOffset now)
    {
        if (HeldMeeting(tx, meeting) is not null)
        {
            return null;
        }

        var input = MeetingInput.Write(meeting.Subject, settings.InUserZone(meeting.Start), meeting.Attendees, passages);
        var excerpt = new Excerpt(
            ExcerptId.New(), MeetingSource.Of(meeting.Id), SourceKind.Transcript, settings.InUserZone(meeting.End ?? meeting.Start),
            MeetingContext(meeting), input, ExcerptText.ContentHash(input), ExcerptStatus.Pending, null, now, null);
        tx.Meetings.Insert(meeting, passages);
        tx.Excerpts.Insert(excerpt);
        return excerpt;
    }

    internal string AlreadyHeld(Meeting held) =>
        $"loom already holds this meeting, {held.Id} (\"{held.Subject}\", {FlyoutBuilder.When(held.Start, settings)}). "
        + "Delete it with delete_meeting to give it again.";

    // What a meeting's excerpt says it is, sent to the extraction as its context and shown as the source line of the candidate
    // made from it: the meeting's subject and start, as the cards write a time.
    private string MeetingContext(Meeting meeting) => $"meeting \"{meeting.Subject}\", {FlyoutBuilder.When(meeting.Start, settings)}";
}
