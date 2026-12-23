using Loom.Core.Application;
using Loom.Core.Intake;
using Loom.Core.Storage;

namespace Loom.Core.Calendar;

/// <summary>
/// Tracks calendar read attempts and records when another reader finds the Microsoft 365 connector gone.
/// Shared by the readers and without a lock of its own: call it only inside the <see cref="OneAtATimeSection"/>.
/// </summary>
internal sealed class CalendarReadState(LoomSettings settings, SourceFailures sourceFailures)
{
    // When the last read or probe of the calendar since the application was opened began, and whether it failed: with the
    // last read the store holds, they say when the next read is due. In memory, so that a daemon
    // started again reads at once.
    private DateTimeOffset? _lastCalendarAttempt;
    private bool _lastCalendarFailed;

    internal DateTimeOffset NextRead(IStoreTransaction tx, DateTimeOffset now) =>
        MeetingHold.NextRead(_lastCalendarAttempt, _lastCalendarFailed, tx.Calendar.Last(), now, settings);

    internal void Started(DateTimeOffset now) => _lastCalendarAttempt = now;

    internal void Finished(CalendarRead read) => _lastCalendarFailed = read.Failure is not null;

    internal void ConnectorFoundGone(IStoreTransaction tx, ICalendarSource calendar, SourceFailure failure, DateTimeOffset now)
    {
        _lastCalendarFailed = true;
        sourceFailures.RecordFailure(tx, calendar.Name, calendar.Name, failure, now, noticeAfter: 1);
    }
}
