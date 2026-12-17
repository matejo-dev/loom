using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Presenting;

namespace Loom.Core.Calendar;

/// <summary>
/// The user's calendar as an adapter reads it: read on its own schedule, never at every poll,
/// and asked for a cheap probe instead of a read while it is not available.
/// </summary>
public interface ICalendarSource
{
    /// <summary>The key of the calendar's own source record, which holds its failures and its notice.</summary>
    SourceKey Name { get; }

    /// <summary>The calendar in plain words, for its notice.</summary>
    string DisplayName { get; }

    /// <summary>
    /// The events that start at or after <paramref name="from"/> and end at or before <paramref name="until"/>, every page
    /// of them, or why they could not be read. <see cref="SourceFailureKind.NotAvailable"/> says the connector is not there,
    /// and then the core asks for <see cref="ProbeAsync"/> until it is.
    /// </summary>
    Task<CalendarRead> ReadAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken);

    /// <summary>
    /// The events with <paramref name="attendee"/> that start at or after <paramref name="from"/> and before
    /// <paramref name="until"/>, oldest first, one page: the background read for a person, through
    /// the connector's <c>attendee</c> filter, which takes an address whole or in part. A failure as for
    /// <see cref="ReadAsync"/>.
    /// </summary>
    Task<CalendarRead> ReadWithAsync(string attendee, DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken);

    /// <summary>Whether the calendar could be read now, at the least cost: an answer with no event, or the failure.</summary>
    Task<CalendarRead> ProbeAsync(CancellationToken cancellationToken);
}

/// <summary>What a read or a probe of the calendar answered.</summary>
/// <param name="Events">The events read; empty for a probe and for a failure.</param>
/// <param name="Failure">Why the calendar could not be read; null when it could.</param>
/// <param name="Calls">
/// The provider calls the answer cost, recorded as <see cref="LlmOperation.ReadCalendar"/>; a call stopped before
/// the model answered reports none.
/// </param>
public sealed record CalendarRead(IReadOnlyList<CalendarEvent> Events, SourceFailure? Failure, IReadOnlyList<ProviderCall> Calls)
{
    /// <summary>The calendar answered.</summary>
    public static CalendarRead Ok(IReadOnlyList<CalendarEvent> events, params ProviderCall[] calls) => new(events, null, calls);

    /// <summary>The calendar could not be read.</summary>
    public static CalendarRead Failed(SourceFailureKind kind, string detail, params ProviderCall[] calls) =>
        new([], new SourceFailure(kind, detail), calls);
}

/// <summary>
/// One event as loom keeps it. Never its body summary nor its location, which hold the meeting's join
/// link and passcode.
/// </summary>
/// <param name="Id">The calendar's id of the event.</param>
/// <param name="Subject">Its subject.</param>
/// <param name="Start">When it starts, as an instant.</param>
/// <param name="End">When it ends, as an instant.</param>
/// <param name="Organizer">Who organises it.</param>
/// <param name="Attendees">The attendees the calendar names, in its order.</param>
/// <param name="ShowAs">How it shows the user: <c>busy</c>, <c>tentative</c>, <c>oof</c>, <c>free</c>, … as the calendar writes it.</param>
/// <param name="IsAllDay">An all-day event.</param>
/// <param name="IsCancelled">A cancelled event.</param>
/// <param name="WebLink">Its page in Outlook, or null.</param>
public sealed record CalendarEvent(
    string Id,
    string Subject,
    DateTimeOffset Start,
    DateTimeOffset End,
    CalendarPerson Organizer,
    IReadOnlyList<CalendarPerson> Attendees,
    string ShowAs,
    bool IsAllDay,
    bool IsCancelled,
    string? WebLink)
{
    /// <summary>
    /// The thread of the event's Teams meeting chat, <c>19:meeting_…@thread.v2</c>, as its join link carries it decoded; null
    /// for an event with no Teams join link. Only the thread is kept, never the link nor its passcode:
    /// it names a meeting's chat by the meeting's subject.
    /// </summary>
    public string? ChatThread { get; init; }

    /// <summary>
    /// Whether the event holds flyouts: not cancelled, not all day, and shown as
    /// <c>busy</c> or <c>tentative</c>, compared ignoring case.
    /// </summary>
    public bool Holds =>
        !IsCancelled && !IsAllDay
        && (string.Equals(ShowAs, "busy", StringComparison.OrdinalIgnoreCase) || string.Equals(ShowAs, "tentative", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A person an event names: as the calendar writes the name ("Surname, Name") and the e-mail address.</summary>
public sealed record CalendarPerson(string Name, string Address);

/// <summary>The last read of the calendar: when it was read, the window it covered and the events in it.</summary>
/// <param name="ReadAt">When the read was committed.</param>
/// <param name="From">The window's start.</param>
/// <param name="Until">The window's end.</param>
/// <param name="Events">The events, ordered by start.</param>
public sealed record CalendarSnapshot(DateTimeOffset ReadAt, DateTimeOffset From, DateTimeOffset Until, IReadOnlyList<CalendarEvent> Events);

/// <summary>The meeting hold's rules over what the store keeps.</summary>
public static class MeetingHold
{
    /// <summary>
    /// The window a read covers at <paramref name="now"/>: today, in the user's zone. It
    /// starts at the day's start rather than at now because the tool returns the events that start after its
    /// <c>afterDateTime</c>, and a meeting under way must hold too.
    /// </summary>
    public static (DateTimeOffset From, DateTimeOffset Until) Window(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        return (Midnight(today, zone), Midnight(today.AddDays(1), zone));
    }

    /// <summary>
    /// When the next read of the calendar is due: at once when none was made
    /// since start; <see cref="LoomSettings.CalendarReadEvery"/> after the last when it failed, or when an event of the last
    /// read ends after <paramref name="now"/>; otherwise at the first start of day after the last, so that nothing is read in
    /// the evening or at night.
    /// </summary>
    /// <param name="lastAttempt">When the last read or probe since start began; null before the first.</param>
    /// <param name="lastFailed">Whether it failed.</param>
    /// <param name="last">The last read the store holds, or null.</param>
    /// <param name="now">Now.</param>
    /// <param name="settings">The interval, the start of day and the user's zone.</param>
    public static DateTimeOffset NextRead(DateTimeOffset? lastAttempt, bool lastFailed, CalendarSnapshot? last, DateTimeOffset now, LoomSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (lastAttempt is not { } attempt)
        {
            return now;
        }

        return lastFailed || last is null || last.Events.Any(e => e.End > now)
            ? attempt + settings.CalendarReadEvery
            : settings.NextStartOfDay(attempt);
    }

    /// <summary>
    /// The calendar as present sees it: unavailable before the first read and while the calendar's last failure says the
    /// connector is gone, <see cref="SourceFailureKind.NotAvailable"/> or <see cref="SourceFailureKind.NotReadOnly"/>;
    /// otherwise the events of the last read that hold
    /// flyouts, as busy intervals. Another failure (a timeout, a plan limit) keeps the last read: its window still covers
    /// the days ahead.
    /// </summary>
    public static CalendarView View(CalendarSnapshot? last, SourceFailure? failure) =>
        last is null || failure is { } failed && failed.Kind.IsConnectorGone()
            ? CalendarView.Unavailable
            : new CalendarView(true, [.. last.Events.Where(e => e.Holds).Select(e => new BusyInterval(e.Start, e.End))]);

    // The start of a day in the user's zone as an instant.
    private static DateTimeOffset Midnight(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}
