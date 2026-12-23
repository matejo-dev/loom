using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Intake;
using Loom.Core.Storage;

namespace Loom.Core.MeetingMemory;

/// <summary>Tracks ended meetings and reads their transcripts from the configured sources.</summary>
internal sealed class TranscriptReader(
    ICalendarSource? calendarSource,
    // The Teams transcripts of the calendar's meetings, or null for none.
    ITranscriptSource? teamsSource,
    // The Fireflies transcripts of the calendar's meetings, the watch's second source, or null for none.
    ITranscriptSource? firefliesSource,
    IOwnerStore store,
    TimeProvider time,
    LoomSettings settings,
    OneAtATimeSection oneAtATime,
    SourceFailures sourceFailures,
    CalendarReadState calendarReadState,
    MeetingIntake meetingIntake)
{
    // The missing watches whose other source's check failed for another reason than the connector gone, made again at the
    // next polls until the meeting's end plus twice the grace period. Changed only
    // inside the one-at-a-time section; in memory, so that a daemon started again offers no other source for them.
    // NOTE: the checks of the other source, the first one included, live only in this poll and in this set, not in the
    // store. A restart or a cancellation between the poll that makes a watch missing and its check,
    // or the other connector found gone earlier in the same poll, leaves the answer `unknown` for good: no option and no
    // "has none" on that row. The structural fix derives "to check" from the store (missing, first
    // source, answer unknown, within the end plus twice the grace period); it changes the rule that a check answered
    // "not available" is not made again, so it is not made yet.
    private readonly HashSet<string> _checksAgain = new(StringComparer.Ordinal);

    // The transcript watches of one poll: the meetings of the
    // calendar's last read whose end has passed are watched, then each waiting watch whose end has passed is tried once on the
    // source it holds, one read at a time, outside the one-at-a-time section as a feed's read is, and its answer committed at
    // once; then the other source of each watch that went missing under "ask" is checked, and the checks that failed at an
    // earlier poll are made again. A source that answers its connector gone is not asked again in this poll: the calendar's
    // connector pauses the Teams watches until the calendar's probe brings them back; another source's absence lets their
    // grace period run, and its adapter is asked again at the next poll.
    internal async Task WatchTranscriptsAsync(DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        if (calendarSource is not { } calendar || teamsSource is not { } transcripts)
        {
            return;
        }

        var (due, again, calendarGone) = await oneAtATime.RunAsync(() => OpenWatches(calendar, transcripts, startedAt), cancellationToken);
        var poll = new TranscriptPoll(calendarGone ? [TranscriptService.Teams] : []);
        foreach (var watch in due)
        {
            if (poll.Gone.Contains(watch.Source) || TranscriptSource(watch.Source) is not { } source)
            {
                await oneAtATime.RunAsync(() => CommitAbsent(watch.Event, poll), CancellationToken.None);
                continue;
            }

            var read = await source.ReadAsync(TranscriptWatches.Watched(watch), cancellationToken);

            // The read is paid for: it is recorded even if the caller cancels while waiting for the section.
            await oneAtATime.RunAsync(() => CommitTry(calendar, watch.Source, source, watch.Event, read, poll), CancellationToken.None);
        }

        foreach (var watch in poll.ToCheck.Concat(again.Where(w => !poll.ToCheck.Any(c => c.Event == w.Event))))
        {
            if (TranscriptWatches.Untried(watch) is not { } other || poll.Gone.Contains(other) || TranscriptSource(other) is not { } source)
            {
                continue;
            }

            var check = await source.CheckAsync(TranscriptWatches.Watched(watch), cancellationToken);
            await oneAtATime.RunAsync(() => CommitCheck(calendar, other, source, watch.Event, check, poll), CancellationToken.None);
        }
    }

    // What one poll of the watches learns as it goes: the sources whose connector answered gone, not asked again until the
    // next poll, and the watches that went missing under "ask", whose other source is checked once the tries are done.
    private sealed record TranscriptPoll(HashSet<TranscriptService> Gone)
    {
        public List<TranscriptWatch> ToCheck { get; } = [];
    }

    // The source registered for a service, or null: Teams with the calendar, Fireflies when the host registers it.
    internal ITranscriptSource? TranscriptSource(TranscriptService service) =>
        service == TranscriptService.Fireflies ? firefliesSource : teamsSource;

    // The source a watch opens on: the primary one, Teams when the primary one is not registered.
    private TranscriptService OpeningSource =>
        TranscriptSource(settings.TranscriptPrimary) is null ? TranscriptService.Teams : settings.TranscriptPrimary;

    // The operation a source's calls are recorded under.
    private static LlmOperation ReadOperation(TranscriptService service) =>
        service == TranscriptService.Fireflies ? LlmOperation.ReadFireflies : LlmOperation.ReadTranscript;

    // Whether a watch's other source can be moved to or checked in this poll: registered, and its connector not known to be
    // gone, the calendar's for Teams.
    private bool OtherOpen(TranscriptWatch watch, TranscriptPoll poll) =>
        TranscriptWatches.Untried(watch) is { } other && TranscriptSource(other) is not null && !poll.Gone.Contains(other);

    // Opens the watches of the meetings ended since the transcripts' first start and not watched yet, and gives the watches to
    // try now, the earliest end first, the missing ones whose failed check is made again, and whether the calendar's
    // connector is gone, which keeps the Teams watches from being tried. The first start is the first poll that has the
    // transcripts, kept as the baseline of their own record: a store polled before the transcripts existed fetches none of
    // the meetings ended before it.
    private (List<TranscriptWatch> Due, List<TranscriptWatch> Again, bool CalendarGone) OpenWatches(
        ICalendarSource calendar, ITranscriptSource transcripts, DateTimeOffset startedAt)
    {
        using var tx = store.Begin();
        var record = tx.Sources.Get(transcripts.Name);
        if (record?.BaselinedAt is not { } firstStart)
        {
            firstStart = startedAt;
            tx.Sources.Save((record ?? new SourceRecord(transcripts.Name, transcripts.Name, null, null, 0, null)) with { BaselinedAt = firstStart });
        }

        OpenEndedWatches(tx, firstStart, startedAt, time.GetUtcNow());
        var calendarGone = SourceFailures.ConnectorGone(tx, calendar.Name);
        var watches = tx.TranscriptWatches.List();
        List<TranscriptWatch> due =
        [
            .. watches.Where(w => TranscriptWatches.Due(w, startedAt) && !(calendarGone && OnCalendarsConnector(w.Source))).OrderBy(w => w.End),
        ];
        List<TranscriptWatch> again =
        [
            .. watches.Where(w => _checksAgain.Contains(w.Event) && TranscriptWatches.CheckAgain(w, startedAt, settings.TranscriptGrace)),
        ];
        _checksAgain.IntersectWith(again.Select(w => w.Event));
        tx.Commit();
        return (due, again, calendarGone);
    }

    // The last read is the only place its meetings that ended after the last poll are known (the computer asleep or
    // off before the next poll, and a new read of a new day): their watches open now, as that poll would have opened
    // them, before the calendar's reader replaces that read, and FollowWatches then has them follow the new one. Both run in
    // the caller's transaction, inside the one-at-a-time section.
    internal void OpenWatchesBeforeReplacingCalendar(IStoreTransaction tx, DateTimeOffset now)
    {
        if (teamsSource is { } transcripts && tx.Sources.Get(transcripts.Name)?.BaselinedAt is { } firstStart)
        {
            OpenEndedWatches(tx, firstStart, now, now);
        }
    }

    // Opens, at now, the watches of the calendar's last read whose meetings hold, ended by endedBy and after the transcripts'
    // first start, and are not watched yet: at a poll, and at a read about to replace it.
    // Each opens on the primary source of the moment.
    private void OpenEndedWatches(IStoreTransaction tx, DateTimeOffset firstStart, DateTimeOffset endedBy, DateTimeOffset now)
    {
        foreach (var meeting in TranscriptWatches.ToOpen(tx.Calendar.Last(), firstStart, endedBy, e => tx.TranscriptWatches.Get(e) is not null))
        {
            tx.TranscriptWatches.Insert(TranscriptWatches.Opened(meeting, OpeningSource, now));
        }
    }

    // One try's answer: its calls
    // recorded under the source's operation; the connector gone recorded where its source's absence is kept and the watch
    // left to that rule; any other failure counted on the source's own record and as a try of the watch; a transcript found
    // put in meeting memory, pending its extraction, unless loom holds the same meeting. A watch answered by the user while it
    // was read takes nothing from the try.
    private bool CommitTry(
        ICalendarSource calendar, TranscriptService service, ITranscriptSource source, string eventId, TranscriptRead read, TranscriptPoll poll)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        foreach (var call in read.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, ReadOperation(service), call));
        }

        var watch = tx.TranscriptWatches.Get(eventId) is { State: TranscriptWatchState.Waiting } waiting && waiting.Source == service ? waiting : null;
        if (read.Failure is { } gone && Absence(service, gone.Kind))
        {
            SourceGone(tx, calendar, service, source, gone, asOther: watch?.MovedAt is not null, now);
            poll.Gone.Add(service);
            if (watch is not null && !OnCalendarsConnector(service))
            {
                Update(tx, watch, TranscriptWatches.Absent(watch, now, settings.TranscriptGrace, settings.WhenTranscriptMissing, OtherOpen(watch, poll)), poll);
            }

            tx.Commit();
            return true;
        }

        if (read.Failure is { } failed)
        {
            sourceFailures.RecordFailure(tx, source.Name, source.Name, failed, now, noticeAfter: failed.Kind == SourceFailureKind.NotReadOnly ? 1 : null);
        }
        else
        {
            SourceFailures.Recovered(tx, tx.Sources.Get(source.Name) ?? new SourceRecord(source.Name, source.Name, null, null, 0, null), now);
        }

        if (watch is not null)
        {
            Update(tx, watch, Answered(tx, watch, read, now, OtherOpen(watch, poll)), poll);
        }

        tx.Commit();
        return false;
    }

    // A watch whose source is known gone in this poll, or not registered:
    // the calendar's connector pauses it, as it was; any other source's absence is applied with no call and no try counted.
    private bool CommitAbsent(string eventId, TranscriptPoll poll)
    {
        using var tx = store.Begin();
        if (tx.TranscriptWatches.Get(eventId) is { State: TranscriptWatchState.Waiting } watch && !OnCalendarsConnector(watch.Source))
        {
            var now = time.GetUtcNow();
            Update(tx, watch, TranscriptWatches.Absent(watch, now, settings.TranscriptGrace, settings.WhenTranscriptMissing, OtherOpen(watch, poll)), poll);
        }

        tx.Commit();
        return true;
    }

    // Whether a source reads through the calendar's connector, Microsoft 365, whose absence is the calendar's: Teams. Fireflies has its own connector and record.
    internal static bool OnCalendarsConnector(TranscriptService service) => service == TranscriptService.Teams;

    // Whether a try's failure says its source is absent rather than that the try failed. On the calendar's connector both
    // kinds of "connector gone" pause the watches. On another connector only "not available" does: a
    // call stopped because the connector offered a write tool is the guard refusing that call, whose deny list is read
    // again at the next one, so the try counts as failed and is retried, noticed at once, instead of ending the watch as if
    // the source had none.
    private static bool Absence(TranscriptService service, SourceFailureKind kind) =>
        OnCalendarsConnector(service) ? kind.IsConnectorGone() : kind == SourceFailureKind.NotAvailable;

    // A watch's new state stored, and queued for its other source's check when it just went missing under "ask".
    private void Update(IStoreTransaction tx, TranscriptWatch before, TranscriptWatch after, TranscriptPoll poll)
    {
        if (after == before)
        {
            return;
        }

        tx.TranscriptWatches.Update(after);
        if (TranscriptWatches.ToCheck(before, after, settings.WhenTranscriptMissing) && OtherOpen(after, poll))
        {
            poll.ToCheck.Add(after);
        }
    }

    // One check's answer: its calls recorded under the source's
    // operation; the answer kept on the watch while it is still missing on its first source; a failure other than the
    // connector gone counted on the source's own record and the check made again at the next polls; the connector gone
    // recorded where its source's absence is kept, and not asked again.
    private bool CommitCheck(
        ICalendarSource calendar, TranscriptService service, ITranscriptSource source, string eventId, TranscriptCheck check, TranscriptPoll poll)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        foreach (var call in check.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, ReadOperation(service), call));
        }

        _checksAgain.Remove(eventId);
        if (check.Failure is { } gone && gone.Kind.IsConnectorGone())
        {
            SourceGone(tx, calendar, service, source, gone, asOther: true, now);
            poll.Gone.Add(service);
        }
        else if (check.Failure is { } failed)
        {
            sourceFailures.RecordFailure(tx, source.Name, source.Name, failed, now);
            _checksAgain.Add(eventId);
        }
        else
        {
            SourceFailures.Recovered(tx, tx.Sources.Get(source.Name) ?? new SourceRecord(source.Name, source.Name, null, null, 0, null), now);
            if (tx.TranscriptWatches.Get(eventId) is { State: TranscriptWatchState.Missing, MovedAt: null } watch && watch.OtherAnswer != check.Answer)
            {
                tx.TranscriptWatches.Update(watch with { OtherAnswer = check.Answer });
            }
        }

        tx.Commit();
        return true;
    }

    // A source's connector gone: the Microsoft 365
    // connector's is the calendar's, recorded on its record with its notice at once, the calendar's probe bringing it back;
    // another source's is recorded on its own record with its notice at once, except "not available" while it is the other
    // source, which is no failure. The stop of the read-only guard is noticed in either role.
    private void SourceGone(
        IStoreTransaction tx, ICalendarSource calendar, TranscriptService service, ITranscriptSource source, SourceFailure gone, bool asOther, DateTimeOffset now)
    {
        if (OnCalendarsConnector(service))
        {
            calendarReadState.ConnectorFoundGone(tx, calendar, gone, now);
        }
        else if (!(asOther && gone.Kind == SourceFailureKind.NotAvailable))
        {
            sourceFailures.RecordFailure(tx, source.Name, source.Name, gone, now, noticeAfter: 1);
        }
    }

    // What a try's answer makes of a waiting watch. A transcript whose text holds no one speaking is taken as none yet.
    private TranscriptWatch Answered(IStoreTransaction tx, TranscriptWatch watch, TranscriptRead read, DateTimeOffset now, bool otherOpen)
    {
        var passages = read.Outcome == TranscriptReadOutcome.Found ? TranscriptWatches.Passages(read.Transcripts) : [];
        if (read.Outcome != TranscriptReadOutcome.Found || passages.Count == 0)
        {
            var outcome = read.Outcome == TranscriptReadOutcome.Found ? TranscriptReadOutcome.NotYet : read.Outcome;
            return TranscriptWatches.Tried(watch, outcome, now, settings.TranscriptGrace, settings.WhenTranscriptMissing, otherOpen);
        }

        var tried = TranscriptWatches.Tried(watch, TranscriptReadOutcome.Found, now, settings.TranscriptGrace, settings.WhenTranscriptMissing, otherOpen);
        var meeting = TranscriptWatches.Meeting(watch, now);
        var kept = meetingIntake.AddMeeting(tx, meeting, passages, now) is null ? MeetingIntake.HeldMeeting(tx, meeting)!.Id : meeting.Id;
        return TranscriptWatches.Closed(tried, TranscriptWatchState.Found, now, kept);
    }

    // Every waiting watch follows what a read of the calendar says of its meeting: moved, it waits for the new end; cancelled, or gone from a read covering its start, it ends with no notice.
    internal static void FollowWatches(IStoreTransaction tx, IReadOnlyList<CalendarEvent> events, (DateTimeOffset From, DateTimeOffset Until) window, DateTimeOffset now)
    {
        foreach (var watch in tx.TranscriptWatches.List().Where(w => w.State == TranscriptWatchState.Waiting))
        {
            var followed = TranscriptWatches.Follow(watch, events, window.From, window.Until, now);
            if (!ReferenceEquals(followed, watch))
            {
                tx.TranscriptWatches.Update(followed);
            }
        }
    }
}
