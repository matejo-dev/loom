using Loom.Core.Calendar;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// The transcript watch's rules over what the store keeps: which meetings of the calendar's last read are watched, which watches a poll tries, how a calendar read moves or ends
/// a watch, what a try's answer makes of it, and the meeting a transcript found becomes. A watch has two
/// sources: it opens on the primary one and, past its grace period, the order the user
/// set moves it to the other source or makes it missing; one watch, whichever source it is trying. A missing watch is
/// skipped by the poll once the days the user set have passed since its meeting's end.
/// </summary>
public static class TranscriptWatches
{
    /// <summary>
    /// The meetings of <paramref name="last"/> a poll at <paramref name="now"/> starts watching: those that hold flyouts (not
    /// cancelled, not all day, busy or tentative) whose end has passed and is after <paramref name="firstStart"/>,
    /// the first poll that had the transcripts, and that are not watched yet, whatever the state of their watch.
    /// </summary>
    public static IEnumerable<CalendarEvent> ToOpen(
        CalendarSnapshot? last, DateTimeOffset firstStart, DateTimeOffset now, Func<string, bool> watched)
    {
        ArgumentNullException.ThrowIfNull(watched);
        return last is null
            ? []
            : last.Events.Where(e => e.Holds && e.End > firstStart && e.End <= now && !watched(e.Id));
    }

    /// <summary>
    /// A watch of <paramref name="meeting"/> opened at <paramref name="now"/> on <paramref name="source"/>, waiting and not
    /// tried yet, with the meeting chat's thread the calendar read gave. The source is the
    /// primary one when the watch opens, and stays the watch's own whatever the setting says later.
    /// </summary>
    public static TranscriptWatch Opened(CalendarEvent meeting, TranscriptService source, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        return new TranscriptWatch(
            meeting.Id, meeting.Subject, meeting.Start, meeting.End, People(meeting), TranscriptWatchState.Waiting, 0, null, null, null, now, null)
        {
            ChatThread = meeting.ChatThread,
            Source = source,
        };
    }

    /// <summary>The source that is not <paramref name="source"/>.</summary>
    public static TranscriptService OtherThan(TranscriptService source) =>
        source == TranscriptService.Teams ? TranscriptService.Fireflies : TranscriptService.Teams;

    /// <summary>
    /// The source <paramref name="watch"/> has not tried: the other one while it is on its first source, none once it moved.
    /// Derived from the watch alone, never from the primary setting in use.
    /// </summary>
    public static TranscriptService? Untried(TranscriptWatch watch)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return watch.MovedAt is null ? OtherThan(watch.Source) : null;
    }

    /// <summary>The meeting of <paramref name="watch"/> as a source is asked for it.</summary>
    public static WatchedMeeting Watched(TranscriptWatch watch)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return new WatchedMeeting(watch.Event, watch.Subject, watch.Start, watch.End, watch.ChatThread);
    }

    /// <summary>Whether a poll at <paramref name="now"/> tries the watch: it is waiting and its meeting's end has passed.</summary>
    public static bool Due(TranscriptWatch watch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return watch.State == TranscriptWatchState.Waiting && watch.End <= now;
    }

    /// <summary>
    /// What a read of <paramref name="events"/>, covering <paramref name="from"/> to <paramref name="until"/>, makes of a
    /// watch: a waiting watch takes the event's subject, times and people, so that the grace
    /// period runs from the new end, and is returned as it was when none of them changed; it ends as cancelled, with no
    /// notice, when the read gives its event cancelled or covers its start and no longer has it. Any other watch, a missing
    /// one included, is left as it is.
    /// </summary>
    public static TranscriptWatch Follow(
        TranscriptWatch watch, IReadOnlyList<CalendarEvent> events, DateTimeOffset from, DateTimeOffset until, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(watch);
        ArgumentNullException.ThrowIfNull(events);
        if (watch.State != TranscriptWatchState.Waiting)
        {
            return watch;
        }

        if (events.FirstOrDefault(e => string.Equals(e.Id, watch.Event, StringComparison.Ordinal)) is { } read)
        {
            if (read.IsCancelled)
            {
                return Closed(watch, TranscriptWatchState.Cancelled, now);
            }

            var people = People(read);
            // The chat thread follows too: a watch stored before schema 27, or an event given its Teams
            // link after the watch opened, otherwise keeps no thread and Fireflies falls back to the title.
            return read.Subject == watch.Subject && read.Start == watch.Start && read.End == watch.End && people.SequenceEqual(watch.Attendees)
                && string.Equals(read.ChatThread, watch.ChatThread, StringComparison.Ordinal)
                ? watch
                : watch with { Subject = read.Subject, Start = read.Start, End = read.End, Attendees = people, ChatThread = read.ChatThread };
        }

        return watch.Start >= from && watch.Start < until ? Closed(watch, TranscriptWatchState.Cancelled, now) : watch;
    }

    /// <summary>The watch ended in <paramref name="state"/> at <paramref name="now"/>.</summary>
    public static TranscriptWatch Closed(TranscriptWatch watch, TranscriptWatchState state, DateTimeOffset now, MeetingId? meeting = null)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return watch with { State = state, Meeting = meeting ?? watch.Meeting, ClosedAt = now };
    }

    /// <summary>
    /// A try counted on the watch: when it was made and what it found. On its first source, "not yet", or a failed try, at or
    /// after the end plus <paramref name="grace"/> passes the watch on to <paramref name="whenMissing"/> (failed tries as well, so that a read that keeps failing is not paid for at
    /// every poll). On the other source, its one look: "not yet" makes the watch missing
    /// at once with no source left, and a failed look is tried again until the move plus <paramref name="grace"/>. "Not
    /// online" ends the watch on either source. A try that found the connector gone never comes here.
    /// </summary>
    /// <param name="watch">The watch tried.</param>
    /// <param name="outcome">What the try found.</param>
    /// <param name="now">When it was made.</param>
    /// <param name="grace">The grace period, <c>Transcripts:GraceMinutes</c>.</param>
    /// <param name="whenMissing">What the user set for a first source with nothing, <c>Transcripts:WhenMissing</c>.</param>
    /// <param name="otherOpen">Whether the watch's other source is registered and its connector not known to be gone.</param>
    public static TranscriptWatch Tried(
        TranscriptWatch watch, TranscriptReadOutcome outcome, DateTimeOffset now, TimeSpan grace, TranscriptWhenMissing whenMissing, bool otherOpen)
    {
        ArgumentNullException.ThrowIfNull(watch);
        var tried = watch with { Tries = watch.Tries + 1, LastTryAt = now, LastOutcome = outcome };
        return outcome switch
        {
            TranscriptReadOutcome.NotOnline => Closed(tried, TranscriptWatchState.NotOnline, now),
            TranscriptReadOutcome.NotYet when watch.MovedAt is not null => NoneLeft(tried),
            TranscriptReadOutcome.NotYet or TranscriptReadOutcome.Failed when now >= GraceEnd(watch, grace) =>
                Exhausted(tried, now, whenMissing, otherOpen),
            _ => tried,
        };
    }

    /// <summary>
    /// What a try that found the source's connector gone makes of the watch, with no try counted, for a source other than the calendar's connector, whose absence pauses the watches instead: on its
    /// first source the watch waits on while its grace period runs, then the order moves on as if the source had none; on the
    /// other source it is missing at once, with no source left.
    /// </summary>
    public static TranscriptWatch Absent(
        TranscriptWatch watch, DateTimeOffset now, TimeSpan grace, TranscriptWhenMissing whenMissing, bool otherOpen)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return watch.MovedAt is not null ? NoneLeft(watch)
            : now >= GraceEnd(watch, grace) ? Exhausted(watch, now, whenMissing, otherOpen)
            : watch;
    }

    /// <summary>
    /// Whether the watch, waiting in <paramref name="before"/>, went missing on its first source under <c>ask</c> in
    /// <paramref name="after"/>: its other source is then asked whether it holds the meeting.
    /// </summary>
    public static bool ToCheck(TranscriptWatch before, TranscriptWatch after, TranscriptWhenMissing whenMissing)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return whenMissing == TranscriptWhenMissing.Ask
            && before.State == TranscriptWatchState.Waiting && after.State == TranscriptWatchState.Missing && after.MovedAt is null;
    }

    /// <summary>
    /// Whether the other source of a missing watch is asked again after a check that failed, at <paramref name="now"/>: until
    /// the meeting's end plus twice <paramref name="grace"/>, while the watch is
    /// missing on its first source and the answer is still unknown.
    /// </summary>
    public static bool CheckAgain(TranscriptWatch watch, DateTimeOffset now, TimeSpan grace)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return watch is { State: TranscriptWatchState.Missing, MovedAt: null, OtherAnswer: OtherSourceAnswer.Unknown }
            && now < watch.End + grace + grace;
    }

    /// <summary>The days a missing transcript is listed when the user sets none, <c>Transcripts:MissingDaysKept</c>.</summary>
    public const int DefaultMissingDaysKept = 7;

    /// <summary>The fewest days a user may set.</summary>
    public const int LeastMissingDaysKept = 1;

    /// <summary>The most days a user may set.</summary>
    public const int MostMissingDaysKept = 30;

    /// <summary>
    /// True when a poll at <paramref name="now"/> skips the watch, as "Skip" would: it is missing, and
    /// <paramref name="daysKept"/> whole days have passed since its meeting's end. A waiting watch is never skipped so.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="daysKept"/> is outside 1 to 30.</exception>
    public static bool Expired(TranscriptWatch watch, int daysKept, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(watch);
        ArgumentOutOfRangeException.ThrowIfLessThan(daysKept, LeastMissingDaysKept);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(daysKept, MostMissingDaysKept);
        return watch.State == TranscriptWatchState.Missing && now >= watch.End + TimeSpan.FromDays(daysKept);
    }

    /// <summary>
    /// The watch moved to the source it has not tried at <paramref name="now"/>, waiting there for its one look; the other source's answer is kept.
    /// </summary>
    public static TranscriptWatch Moved(TranscriptWatch watch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return watch with { State = TranscriptWatchState.Waiting, Source = OtherThan(watch.Source), MovedAt = now };
    }

    // Until when the source a watch is on is tried: its grace period from the meeting's end on its first source, from the
    // move on the other.
    private static DateTimeOffset GraceEnd(TranscriptWatch watch, TimeSpan grace) => (watch.MovedAt ?? watch.End) + grace;

    // The source tried had nothing within its grace period: on the other source the watch is missing with none left; on its
    // first, the user's order decides: "other" moves it when the other source is open, and
    // anything else makes it missing.
    private static TranscriptWatch Exhausted(TranscriptWatch watch, DateTimeOffset now, TranscriptWhenMissing whenMissing, bool otherOpen) =>
        watch.MovedAt is not null ? NoneLeft(watch)
        : whenMissing == TranscriptWhenMissing.Other && otherOpen ? Moved(watch, now)
        : watch with { State = TranscriptWatchState.Missing };

    // Missing with no source left to offer: both were tried.
    private static TranscriptWatch NoneLeft(TranscriptWatch watch) =>
        watch with { State = TranscriptWatchState.Missing, OtherAnswer = OtherSourceAnswer.None };

    /// <summary>
    /// The passages of a meeting's transcripts joined into one meeting: in their creation order, numbered
    /// from 1 across them, each keeping the offset its own transcript gives.
    /// </summary>
    public static IReadOnlyList<Passage> Passages(IReadOnlyList<TeamsTranscript> transcripts)
    {
        ArgumentNullException.ThrowIfNull(transcripts);
        var passages = new List<Passage>();
        foreach (var transcript in transcripts.OrderBy(t => t.CreatedAt))
        {
            var before = passages.Count;
            passages.AddRange([.. TranscriptPassages.Read(transcript.Content).Select(p => p with { Number = before + p.Number })]);
        }

        return passages;
    }

    /// <summary>
    /// The meeting a transcript found becomes: its subject, times and people the calendar's, its origin the
    /// source the watch read it from.
    /// </summary>
    public static Meeting Meeting(TranscriptWatch watch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(watch);
        var origin = watch.Source == TranscriptService.Fireflies ? MeetingOrigin.Fireflies : MeetingOrigin.Teams;
        return new Meeting(MeetingId.New(), watch.Subject, watch.Start, watch.End, Names(watch), origin, watch.Event, now)
        {
            AttendeeAddresses = [.. watch.Attendees.Select(p => p.Address)],
        };
    }

    /// <summary>
    /// The watch as <c>list_meetings</c> lists it, its people by name, with its source and, for a missing one, what the other
    /// source answered: a waiting watch offers nothing, whatever answer it keeps.
    /// </summary>
    public static TranscriptWatchSummary Summary(TranscriptWatch watch)
    {
        ArgumentNullException.ThrowIfNull(watch);
        return new TranscriptWatchSummary(watch.Event, watch.Subject, watch.Start, watch.End, Names(watch), watch.State, watch.Tries)
        {
            Source = watch.Source,
            OtherAnswer = watch.State == TranscriptWatchState.Missing ? watch.OtherAnswer : OtherSourceAnswer.Unknown,
        };
    }

    // The people "Given Family" as a speaker is written, so that a passage's speaker and an attendee are
    // the same words.
    private static string[] Names(TranscriptWatch watch) => [.. watch.Attendees.Select(p => TranscriptPassages.SpeakerName(p.Name))];

    // The organizer then the attendees, in the calendar's order, each once: by address, or by
    // name for a person the calendar gives no address.
    private static CalendarPerson[] People(CalendarEvent meeting) =>
        [.. meeting.Attendees.Prepend(meeting.Organizer).DistinctBy(p => p.Address.Length > 0 ? p.Address : p.Name, StringComparer.OrdinalIgnoreCase)];
}
