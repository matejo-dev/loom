using Loom.Core.Calendar;
using Loom.Core.People;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Calendar;

/// <summary>
/// The meeting match,
/// pure functions of the events read, the user's people and the time: which meetings are with the person a line names, the
/// filter of the background read for that person, and what a read makes of a meeting trigger. It is Wednesday 4 November
/// 2026, 09:30 UTC.
/// </summary>
public sealed class MeetingsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DayStart = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static readonly Person Capo = new(PersonId.New(), "Capo", "Marco Bianchi", FakeCalendar.Marco.Address);

    private static readonly MeetingTrigger Bound =
        new("evt-budget", "Budget review", DayStart.AddHours(13), DayStart.AddHours(14), FakeCalendar.Sara) { Condition = "dopo la riunione con Sara" };

    private static CalendarEvent At(string id, int hourUtc, params CalendarPerson[] with) =>
        FakeCalendar.Meeting(id, "Meeting " + id, DayStart.AddHours(hourUtc), Hour, with);

    private static MeetingChoice Choice(CalendarEvent meeting, CalendarPerson with) => new(meeting.Id, meeting.Subject, meeting.Start, meeting.End, with);

    private static CalendarEvent Budget(int startHour, int endHour, bool cancelled = false) =>
        FakeCalendar.Meeting("evt-budget", "Budget review", DayStart.AddHours(startHour), TimeSpan.FromHours(endHour - startHour), [FakeCalendar.Sara], cancelled);

    [Theory]
    [InlineData("Ele")]
    [InlineData("ele")]
    [InlineData("ELENA")]
    public void A_name_that_is_no_alias_matches_an_attendee_whose_given_name_starts_with_it_ignoring_case(string name)
    {
        var sara = At("evt-sara", 13, FakeCalendar.Sara);
        var elena = At("evt-elena", 15, FakeCalendar.Elena);

        Assert.Equal([Choice(elena, FakeCalendar.Elena)], Meetings.With(name, [], [sara, elena], Now));
    }

    // The start of the surname matches too.
    [Theory]
    [InlineData("Gal", "evt-sara")]
    [InlineData("galli", "evt-sara")]
    [InlineData("Ros", "evt-elena")]
    [InlineData("ROSSI", "evt-elena")]
    public void A_name_that_is_no_alias_matches_an_attendee_whose_surname_starts_with_it_ignoring_case(string name, string meeting)
    {
        var sara = At("evt-sara", 13, FakeCalendar.Sara);
        var elena = At("evt-elena", 15, FakeCalendar.Elena);

        var found = Assert.Single(Meetings.With(name, [], [sara, elena], Now));

        Assert.Equal(meeting, found.Id);
        Assert.Equal(meeting == "evt-sara" ? FakeCalendar.Sara : FakeCalendar.Elena, found.With);
    }

    [Theory]
    [InlineData("lena")]
    [InlineData("alli")]
    [InlineData("ossi")]
    [InlineData("ara")]
    public void The_middle_of_a_given_name_or_of_a_surname_matches_nobody(string name)
    {
        Assert.Empty(Meetings.With(name, [], [At("evt-sara", 13, FakeCalendar.Sara), At("evt-elena", 15, FakeCalendar.Elena)], Now));
    }

    [Theory]
    [InlineData("Capo")]
    [InlineData("capo")]
    public void An_alias_is_matched_by_its_persons_address_whatever_the_name_in_the_calendar(string name)
    {
        var marco = At("evt-marco", 13, FakeCalendar.Marco);

        Assert.Equal([Choice(marco, FakeCalendar.Marco)], Meetings.With(name, [Capo], [marco, At("evt-sara", 14, FakeCalendar.Sara)], Now));
    }

    [Fact]
    public void A_name_that_is_an_alias_is_not_also_matched_as_the_start_of_a_given_name_or_surname()
    {
        // The user's Ele has another address than the Elena of the calendar.
        Person ele = new(PersonId.New(), "Ele", "Elena Rossi", "e.rossi@example.com");

        Assert.Empty(Meetings.With("Ele", [ele], [At("evt-elena", 13, FakeCalendar.Elena)], Now));
    }

    [Fact]
    public void The_organizer_is_a_person_of_the_meeting_too()
    {
        var meeting = At("evt-sara", 13, FakeCalendar.Sara);

        Assert.Equal([Choice(meeting, FakeCalendar.Paolo)], Meetings.With("Paolo", [], [meeting], Now));
    }

    [Fact]
    public void The_best_guess_is_the_next_meeting_not_yet_ended_a_meeting_under_way_included_then_the_next_two_by_start()
    {
        var ended = At("evt-ended", 7, FakeCalendar.Sara);
        var underWay = At("evt-under-way", 9, FakeCalendar.Sara);
        var afternoon = At("evt-afternoon", 13, FakeCalendar.Sara);
        var later = At("evt-later", 15, FakeCalendar.Sara);
        var last = At("evt-last", 17, FakeCalendar.Sara);

        var found = Meetings.With("Sara", [], [last, later, ended, afternoon, underWay], Now);

        Assert.Equal([Choice(underWay, FakeCalendar.Sara), Choice(afternoon, FakeCalendar.Sara), Choice(later, FakeCalendar.Sara)], found);
    }

    [Fact]
    public void A_cancelled_or_all_day_event_is_never_a_meeting_to_wait_on_whatever_else_it_shows()
    {
        var cancelled = FakeCalendar.Meeting("evt-cancelled", "Budget review", Now.AddHours(2), Hour, [FakeCalendar.Sara], cancelled: true);
        var allDay = FakeCalendar.Meeting("evt-offsite", "Offsite", DayStart, TimeSpan.FromDays(1), [FakeCalendar.Sara], allDay: true);
        var free = FakeCalendar.Meeting("evt-free", "Coffee", Now.AddHours(3), Hour, [FakeCalendar.Sara], showAs: "free");

        Assert.Equal([Choice(free, FakeCalendar.Sara)], Meetings.With("Sara", [], [cancelled, allDay, free], Now));
    }

    // What goes into the read's prompt is restricted. A typed name only of 2 to 40
    // letters, an alias's address only of a plain shape; anything else makes no read for a person.
    [Theory]
    [InlineData("Ele\"")]
    [InlineData("Ele Rossi")]
    [InlineData("Ele;")]
    [InlineData("D'Ele")]
    [InlineData("E")]
    [InlineData("Ele2")]
    [InlineData("Ele'or'1")]
    [InlineData("Abcdefghijabcdefghijabcdefghijabcdefghijk")]
    public void A_typed_name_that_is_not_2_to_40_letters_gives_no_filter(string name)
    {
        Assert.Null(Meetings.Filter(name, []));
    }

    [Theory]
    [InlineData("Ludovica", "ludovica")]
    [InlineData("Niccolò", "niccolò")]
    [InlineData("Ab", "ab")]
    [InlineData("Abcdefghijabcdefghijabcdefghijabcdefghij", "abcdefghijabcdefghijabcdefghijabcdefghij")]
    public void A_typed_name_of_2_to_40_letters_is_the_filter_in_lower_case(string name, string filter)
    {
        Assert.Equal(filter, Meetings.Filter(name, []));
    }

    [Theory]
    [InlineData("m.bianchi+loom@example.com", "m.bianchi+loom@example.com")]
    [InlineData("m_bianchi%2@mail.example.com", "m_bianchi%2@mail.example.com")]
    [InlineData("o'bianchi@example.com", null)]
    [InlineData("m.bianchi@example.com' or attendee '*", null)]
    [InlineData("m;bianchi@example.com", null)]
    [InlineData("m.bianchi@@example.com", null)]
    public void An_aliass_address_is_the_filter_only_when_it_has_a_plain_address_shape(string address, string? filter)
    {
        Assert.Equal(filter, Meetings.Filter("Capo", [Capo with { Address = address }]));
    }

    [Fact]
    public void The_read_for_a_person_filters_on_the_address_of_the_alias_or_else_on_the_name_typed_lower_case()
    {
        Assert.Equal(FakeCalendar.Marco.Address, Meetings.Filter("Capo", [Capo]));
        Assert.Equal(FakeCalendar.Marco.Address, Meetings.Filter("capo", [Capo]));
        Assert.Equal("ele", Meetings.Filter("Ele", [Capo]));
        Assert.Equal("sara", Meetings.Filter("SARA", []));
    }

    // ---- What a read makes of a meeting trigger ----

    [Fact]
    public void A_read_that_finds_the_meeting_moved_moves_the_trigger_to_its_new_times()
    {
        var followed = Meetings.Follow(Bound, [Budget(15, 17)], DayStart, DayStart.AddDays(1));

        Assert.Equal(Bound with { Start = DayStart.AddHours(15), End = DayStart.AddHours(17) }, followed);
    }

    [Fact]
    public void A_read_that_finds_the_meeting_where_it_was_leaves_the_trigger_as_it_is()
    {
        Assert.Equal(Bound, Meetings.Follow(Bound, [Budget(13, 14), At("evt-other", 15, FakeCalendar.Elena)], DayStart, DayStart.AddDays(1)));
    }

    [Fact]
    public void A_read_that_finds_the_meeting_cancelled_turns_the_trigger_back_into_the_condition_with_the_meetings_subject()
    {
        var followed = Meetings.Follow(Bound, [Budget(13, 14, cancelled: true)], DayStart, DayStart.AddDays(1));

        Assert.Equal(new UserAssertedTrigger("dopo la riunione con Sara: \"Budget review\" was cancelled"), followed);
    }

    [Fact]
    public void A_read_that_covers_the_meetings_day_and_no_longer_has_it_turns_the_trigger_back_into_the_condition()
    {
        var followed = Meetings.Follow(Bound, [At("evt-other", 15, FakeCalendar.Sara)], DayStart, DayStart.AddDays(1));

        Assert.Equal(new UserAssertedTrigger("dopo la riunione con Sara: \"Budget review\" is no longer in the calendar"), followed);
    }

    // The calendar port promises the events that start
    // and end within the window read, so a meeting's absence counts only when it starts and ends within it. A meeting from
    // 23:30 to 00:30 is never in its day's read, and stays bound.
    [Fact]
    public void A_meeting_crossing_midnight_absent_from_its_days_read_stays_bound()
    {
        var overnight = Bound with { Start = DayStart.AddHours(23).AddMinutes(30), End = DayStart.AddDays(1).AddMinutes(30) };

        Assert.Equal(overnight, Meetings.Follow(overnight, [At("evt-other", 15, FakeCalendar.Sara)], DayStart, DayStart.AddDays(1)));
    }

    // Guard: a meeting that ends exactly where the window ends is within it, and its absence counts.
    [Fact]
    public void A_meeting_ending_where_the_read_ends_and_absent_from_it_is_no_longer_in_the_calendar()
    {
        var late = Bound with { Start = DayStart.AddHours(23), End = DayStart.AddDays(1) };

        Assert.Equal(
            new UserAssertedTrigger("dopo la riunione con Sara: \"Budget review\" is no longer in the calendar"),
            Meetings.Follow(late, [], DayStart, DayStart.AddDays(1)));
    }

    [Fact]
    public void A_read_of_another_day_says_nothing_of_a_meeting_it_does_not_cover()
    {
        Assert.Equal(Bound, Meetings.Follow(Bound, [], DayStart.AddDays(1), DayStart.AddDays(2)));
    }

    [Fact]
    public void A_latched_trigger_stays_latched_whatever_the_read_says()
    {
        var latched = Bound with { LatchedAt = DayStart.AddHours(14) };

        Assert.Equal(latched, Meetings.Follow(latched, [Budget(13, 14, cancelled: true)], DayStart, DayStart.AddDays(1)));
        Assert.Equal(latched, Meetings.Follow(latched, [], DayStart, DayStart.AddDays(1)));
    }
}
