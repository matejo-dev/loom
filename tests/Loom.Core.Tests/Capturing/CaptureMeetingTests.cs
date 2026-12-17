using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Capturing;

/// <summary>
/// Through the application: a line that waits on a meeting with someone, written down when that meeting is among the
/// events of today already read. The preview offers the meetings with that person, best guess first, and Tab picks another; saving
/// binds a meeting trigger on the one picked, due at its end, and offers to remember a name that is no alias yet. No
/// calendar is read in the request. It is Wednesday 4 November 2026, 10:30 in the user's zone (+01:00), and the calendar of
/// today was read at that time.
/// </summary>
public sealed class CaptureMeetingTests : IDisposable
{
    private const string Line = "Mandare il verbale dopo la riunione con Sara";
    private const string Clause = "dopo la riunione con Sara";

    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);

    // 14:00–15:00 and 16:00–17:00 in the user's zone, both with Sara.
    private static readonly CalendarEvent Budget = FakeCalendar.Meeting("evt-budget", "Budget review", Today.AddHours(13), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Roadmap = FakeCalendar.Meeting("evt-roadmap", "Roadmap", Today.AddHours(15), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Design = FakeCalendar.Meeting("evt-design", "Design sync", Today.AddHours(16), TimeSpan.FromMinutes(30), [FakeCalendar.Elena]);
    private static readonly CalendarEvent OneToOne = FakeCalendar.Meeting("evt-one-to-one", "One to one", Today.AddHours(11), TimeSpan.FromMinutes(30), [FakeCalendar.Marco]);

    private readonly FakeCalendar _calendar = new FakeCalendar().Holding(Budget, Roadmap, Design, OneToOne);
    private readonly CoreHarness _h;

    public CaptureMeetingTests() => _h = new CoreHarness(calendar: _calendar);

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static CaptureMeeting Offered(CalendarEvent meeting, CalendarPerson with, string when) =>
        new(meeting.Id, meeting.Subject, meeting.Start, meeting.End, with, when);

    private static MeetingTrigger BoundTo(CalendarEvent meeting, CalendarPerson with, string clause = Clause) =>
        new(meeting.Id, meeting.Subject, meeting.Start, meeting.End, with) { Condition = clause };

    private async Task ReadTodayAsync() => await _h.App.ReadCalendarAsync(Ct);

    [Fact]
    public async Task The_preview_offers_the_meetings_with_the_person_of_today_best_guess_first_and_reads_no_calendar()
    {
        await ReadTodayAsync();

        var preview = await _h.App.PreviewCaptureAsync(Line, null, false, null, Ct);

        Assert.Equal("→ \"Budget review\", Wed 4 Nov, 14:00–15:00: reminds you at 15:00", preview.Reading);
        Assert.Equal(
            [Offered(Budget, FakeCalendar.Sara, "Wed 4 Nov, 14:00–15:00"), Offered(Roadmap, FakeCalendar.Sara, "Wed 4 Nov, 16:00–17:00")],
            preview.Meetings);
        Assert.Equal("evt-budget", preview.Meeting);
        Assert.True(preview.Saveable);
        Assert.Single(_calendar.Reads);
        Assert.Empty(_calendar.AttendeeReads);
        Assert.Empty(await _h.App.ListPlansAsync(Ct));
    }

    [Fact]
    public async Task Tab_picks_the_next_meeting_and_the_preview_reads_that_one()
    {
        await ReadTodayAsync();

        var preview = await _h.App.PreviewCaptureAsync(Line, null, false, "evt-roadmap", Ct);

        Assert.Equal("→ \"Roadmap\", Wed 4 Nov, 16:00–17:00: reminds you at 17:00", preview.Reading);
        Assert.Equal("evt-roadmap", preview.Meeting);
        Assert.Equal(["evt-budget", "evt-roadmap"], preview.Meetings.Select(m => m.Id));
    }

    [Fact]
    public async Task Saving_binds_a_meeting_trigger_on_the_best_guess_due_at_its_end_and_nothing_is_asked_in_the_digest()
    {
        await ReadTodayAsync();
        var preview = await _h.App.PreviewCaptureAsync(Line, null, false, null, Ct);

        var captured = await _h.App.CaptureAsync(Line, null, false, null, null, Ct);

        Assert.Equal(preview.Reading, captured.Reading);
        var step = Assert.Single(captured.Plan.Steps);
        Assert.Equal((Line, StepState.Pending), (step.Description, step.State));
        Assert.Equal([BoundTo(Budget, FakeCalendar.Sara)], step.Triggers);
        Assert.Empty(await _h.DecisionsAboutAsync(step.Id));

        await _h.PollAtAsync(Budget.End.AddMinutes(-1));
        Assert.Equal(StepState.Pending, (await _h.StepAsync(captured.Plan.Id, step.Id)).State);

        await _h.PollAtAsync(Budget.End);
        Assert.Equal(StepState.Due, (await _h.StepAsync(captured.Plan.Id, step.Id)).State);
        _h.Time.SetUtcNow(Budget.End.AddMinutes(1));
        var card = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal((DecisionKind.StepsDue, "Ended: \"Budget review\""), (card.Kind, card.Title));
    }

    [Fact]
    public async Task Saving_with_the_meeting_picked_with_tab_binds_that_one()
    {
        await ReadTodayAsync();

        var captured = await _h.App.CaptureAsync(Line, null, false, null, "evt-roadmap", Ct);

        Assert.Equal("→ \"Roadmap\", Wed 4 Nov, 16:00–17:00: reminds you at 17:00", captured.Reading);
        Assert.Equal([BoundTo(Roadmap, FakeCalendar.Sara)], Assert.Single(captured.Plan.Steps).Triggers);
    }

    [Fact]
    public async Task A_meeting_picked_that_loom_did_not_find_for_the_line_is_refused_and_nothing_is_saved()
    {
        await ReadTodayAsync();

        var preview = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.PreviewCaptureAsync(Line, null, false, "evt-design", Ct));
        var save = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.CaptureAsync(Line, null, false, null, "evt-design", Ct));

        Assert.Equal("That meeting is not one loom found with Sara today. Nothing was saved.", preview.Message);
        Assert.Equal(preview.Message, save.Message);
        Assert.Empty(await _h.App.ListPlansAsync(Ct));
    }

    [Fact]
    public async Task A_meeting_already_ended_is_not_offered()
    {
        _h.Time.SetUtcNow(Budget.End.AddMinutes(30));
        await ReadTodayAsync();

        var preview = await _h.App.PreviewCaptureAsync(Line, null, false, null, Ct);

        Assert.Equal(["evt-roadmap"], preview.Meetings.Select(m => m.Id));
        Assert.Equal("evt-roadmap", preview.Meeting);
    }

    [Fact]
    public async Task A_meeting_found_for_a_name_that_is_no_alias_offers_once_to_remember_it_given_name_first()
    {
        await ReadTodayAsync();

        var captured = await _h.App.CaptureAsync("Mandare il verbale dopo la call con Ele", null, false, null, null, Ct);

        Assert.Equal([BoundTo(Design, FakeCalendar.Elena, "dopo la call con Ele")], Assert.Single(captured.Plan.Steps).Triggers);
        Assert.Equal(new CaptureRemember("Ele", "Elena Rossi", "elena.rossi@example.com", "Remember Ele = Elena Rossi?"), captured.Remember);
    }

    [Fact]
    public async Task A_name_that_is_an_alias_is_matched_by_its_address_and_nothing_is_offered_to_remember()
    {
        await _h.App.AddPersonAsync("Capo", "Marco Bianchi", FakeCalendar.Marco.Address, Ct);
        await ReadTodayAsync();

        var captured = await _h.App.CaptureAsync("Chiamare Luca dopo la call con Capo", null, false, null, null, Ct);

        Assert.Equal([BoundTo(OneToOne, FakeCalendar.Marco, "dopo la call con Capo")], Assert.Single(captured.Plan.Steps).Triggers);
        Assert.Null(captured.Remember);
    }

    [Fact]
    public async Task With_no_meeting_today_with_the_person_the_line_keeps_its_condition_and_says_loom_looks_for_it_with_no_read_in_the_request()
    {
        const string Luca = "Mandare il verbale dopo la riunione con Luca";
        await ReadTodayAsync();

        var preview = await _h.App.PreviewCaptureAsync(Luca, null, false, null, Ct);
        var captured = await _h.App.CaptureAsync(Luca, null, false, null, null, Ct);

        const string Reading = "condition: dopo la riunione con Luca, asked in the digest; loom looks for the meeting with Luca in the next 7 days";
        Assert.Equal((Reading, (string?)null), (preview.Reading, preview.Meeting));
        Assert.Empty(preview.Meetings);
        Assert.Equal(Reading, captured.Reading);
        Assert.Null(captured.Remember);
        var condition = Assert.IsType<UserAssertedTrigger>(Assert.Single(Assert.Single(captured.Plan.Steps).Triggers));
        Assert.Equal("dopo la riunione con Luca", condition.Text);
        Assert.Empty(_calendar.AttendeeReads);
    }
}
