using FsCheck.Xunit;
using Loom.Core.Calendar;
using Loom.Core.Intake;
using Loom.Core.Presenting;
using Loom.Testing;
using static Loom.Core.Tests.Presenting.PresentWorld;

namespace Loom.Core.Tests.Calendar;

/// <summary>
/// Which events hold flyouts, the calendar present sees, the window a read
/// covers, and the hold as a property over real events rather than given intervals.
/// </summary>
public sealed class MeetingHoldTests
{
    private static readonly DateTimeOffset Nine = new(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("busy", true)]
    [InlineData("tentative", true)]
    [InlineData("Busy", true)]
    [InlineData("oof", false)]
    [InlineData("free", false)]
    [InlineData("workingElsewhere", false)]
    [InlineData("unknown", false)]
    public void Busy_and_tentative_hold_flyouts_and_nothing_else_does(string showAs, bool holds)
    {
        Assert.Equal(holds, FakeCalendar.Event("Billing sync", Nine, TimeSpan.FromHours(1), showAs).Holds);
    }

    [Fact]
    public void An_all_day_or_cancelled_event_never_holds_whatever_it_shows()
    {
        Assert.False(FakeCalendar.Event("Company holiday", Nine, TimeSpan.FromDays(1), "busy", allDay: true).Holds);
        Assert.False(FakeCalendar.Event("Billing retro", Nine, TimeSpan.FromHours(1), "busy", cancelled: true).Holds);
    }

    [Fact]
    public void Before_the_first_read_the_calendar_is_unavailable()
    {
        Assert.Equal(CalendarView.Unavailable, MeetingHold.View(null, null));
    }

    // A read stopped for a write tool offered makes the calendar not available too.
    [Theory]
    [InlineData(SourceFailureKind.NotAvailable)]
    [InlineData(SourceFailureKind.NotReadOnly)]
    public void While_the_calendar_is_not_available_the_hold_is_inactive_whatever_the_last_read_held(SourceFailureKind kind)
    {
        var last = Snapshot(FakeCalendar.Event("Billing sync", Nine, TimeSpan.FromHours(1)));

        Assert.False(MeetingHold.View(last, new SourceFailure(kind, "gone")).Available);
    }

    [Fact]
    public void Another_failure_keeps_the_last_read_whose_window_still_covers_the_days_ahead()
    {
        var sync = FakeCalendar.Event("Billing sync", Nine, TimeSpan.FromHours(1));
        var last = Snapshot(sync, FakeCalendar.Event("Dentist", Nine.AddHours(4), TimeSpan.FromHours(1), "oof"));

        var view = MeetingHold.View(last, new SourceFailure(SourceFailureKind.Unreachable, "timeout"));

        Assert.True(view.Available);
        Assert.Equal([new BusyInterval(sync.Start, sync.End)], view.Busy);
    }

    [Fact]
    public void A_read_covers_today_in_the_users_zone_from_its_start_so_that_a_meeting_under_way_is_read_too()
    {
        var (from, until) = MeetingHold.Window(new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero), CoreHarness.Zone);

        Assert.Equal(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.FromHours(1)), from);
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 0, 0, 0, TimeSpan.FromHours(1)), until);
    }

    [Fact]
    public void The_first_read_since_start_is_due_at_once()
    {
        Assert.Equal(Nine, MeetingHold.NextRead(null, false, null, Nine, CoreHarness.Settings));
    }

    [Fact]
    public void While_an_event_of_today_is_still_to_end_the_calendar_is_read_every_interval()
    {
        var last = Snapshot(FakeCalendar.Event("Billing sync", Nine.AddHours(2), TimeSpan.FromHours(1), "free"));

        Assert.Equal(Nine.AddMinutes(30), MeetingHold.NextRead(Nine, false, last, Nine.AddMinutes(5), CoreHarness.Settings));
        Assert.Equal(Nine.AddMinutes(20), MeetingHold.NextRead(Nine, false, last, Nine.AddMinutes(5), CoreHarness.Settings with { CalendarReadEvery = TimeSpan.FromMinutes(20) }));
    }

    [Fact]
    public void Once_no_event_of_today_is_still_to_end_the_next_read_is_at_the_next_start_of_day()
    {
        // 18:00 in the test zone (+01:00); the last meeting ended at 17:00.
        var evening = new DateTimeOffset(2026, 11, 25, 17, 0, 0, TimeSpan.Zero);
        var last = Snapshot(FakeCalendar.Event("Billing sync", evening.AddHours(-2), TimeSpan.FromHours(1)));

        Assert.Equal(
            new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.FromHours(1)),
            MeetingHold.NextRead(evening, false, last, evening.AddMinutes(30), CoreHarness.Settings));
        Assert.Equal(
            new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.FromHours(1)),
            MeetingHold.NextRead(evening, false, Snapshot(), evening.AddMinutes(30), CoreHarness.Settings));
    }

    [Fact]
    public void After_a_failed_read_or_probe_the_next_is_due_after_the_interval()
    {
        var evening = new DateTimeOffset(2026, 11, 25, 17, 0, 0, TimeSpan.Zero);

        Assert.Equal(evening.AddMinutes(30), MeetingHold.NextRead(evening, true, Snapshot(), evening.AddMinutes(1), CoreHarness.Settings));
        Assert.Equal(evening.AddMinutes(30), MeetingHold.NextRead(evening, true, null, evening.AddMinutes(1), CoreHarness.Settings));
    }

    /// <summary>
    /// The hold on real events: each byte of <paramref name="kinds"/> is one event of the calendar, one hour long from its
    /// own start, shown as busy, tentative, out of office or free, all day or cancelled. Inside an event that holds, no
    /// flyout; inside only events that do not hold, the same flyout as with no meeting at all.
    /// </summary>
    [Property(MaxTest = 300)]
    public void No_flyout_is_raised_inside_an_event_that_holds_and_the_others_change_nothing(byte[] kinds, byte[] script, byte at)
    {
        var events = kinds.Select((kind, i) => Kind(kind, Thursday9.AddMinutes(i * 37), i)).ToList();
        var now = Thursday9.AddMinutes(at * 2);
        var world = Decode(script, now);
        var calendar = MeetingHold.View(Snapshot([.. events]), null);

        var presented = Present.Flyout(Input(now, world.Decisions, world.Items, calendar, world.LastShown, world.LastDigest));

        if (events.Any(e => e.Holds && e.Start <= now && now < e.End))
        {
            Assert.Null(presented);
        }
        else
        {
            var withoutMeetings = Present.Flyout(Input(now, world.Decisions, world.Items, CalendarView.With(), world.LastShown, world.LastDigest));
            Assert.Equal(withoutMeetings?.Decisions, presented?.Decisions);
            Assert.Equal(withoutMeetings?.Digest is null, presented?.Digest is null);
        }
    }

    private static CalendarEvent Kind(byte kind, DateTimeOffset start, int i) => (kind % 6) switch
    {
        0 => FakeCalendar.Event($"busy {i}", start, TimeSpan.FromHours(1)),
        1 => FakeCalendar.Event($"tentative {i}", start, TimeSpan.FromHours(1), "tentative"),
        2 => FakeCalendar.Event($"oof {i}", start, TimeSpan.FromHours(1), "oof"),
        3 => FakeCalendar.Event($"free {i}", start, TimeSpan.FromHours(1), "free"),
        4 => FakeCalendar.Event($"all day {i}", start, TimeSpan.FromHours(1), "busy", allDay: true),
        _ => FakeCalendar.Event($"cancelled {i}", start, TimeSpan.FromHours(1), "busy", cancelled: true),
    };

    private static CalendarSnapshot Snapshot(params CalendarEvent[] events) =>
        new(Nine, Nine.AddDays(-1), Nine.AddDays(8), events);
}
