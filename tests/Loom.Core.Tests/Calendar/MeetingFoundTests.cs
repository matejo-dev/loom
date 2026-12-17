using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Calendar;

/// <summary>
/// Through the application: the background read for a person and its card in the digest. A line that waits on a meeting with someone not found among
/// today's events keeps its condition; the poll after it was saved reads the calendar for that person, with the connector's
/// <c>attendee</c> filter, from then to seven days ahead, once; the meetings found are offered in the digest, "Is it
/// "&lt;subject&gt;", &lt;day&gt; &lt;start&gt;–&lt;end&gt;?", with the next two as buttons and "No, keep the condition".
/// The line is written at 10:30 in the user's zone (+01:00) on Wednesday 4 November 2026, when today's read held nothing.
/// </summary>
public sealed class MeetingFoundTests : IDisposable
{
    private const string Line = "Mandare il verbale dopo la riunione con Sara";
    private const string Clause = "dopo la riunione con Sara";

    private static readonly DateTimeOffset Wednesday = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    // Each from 11:00 to 12:00 in the user's zone.
    private static readonly CalendarEvent Budget = Meeting("evt-budget", "Budget review", 1);
    private static readonly CalendarEvent Roadmap = Meeting("evt-roadmap", "Roadmap", 2);
    private static readonly CalendarEvent Retro = Meeting("evt-retro", "Retro", 5);
    private static readonly CalendarEvent Planning = Meeting("evt-planning", "Planning", 6);

    private static readonly ProviderCall HaikuCall = new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 12, 21400, 9800, 96, 0.031);

    private readonly FakeCalendar _calendar = new();
    private readonly CoreHarness _h;

    public MeetingFoundTests() => _h = new CoreHarness(calendar: _calendar);

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static CalendarEvent Meeting(string id, string subject, int daysAhead) =>
        FakeCalendar.Meeting(id, subject, Wednesday.AddDays(daysAhead).AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);

    private static MeetingChoice Choice(CalendarEvent meeting) => new(meeting.Id, meeting.Subject, meeting.Start, meeting.End, FakeCalendar.Sara);

    private static MeetingTrigger BoundTo(CalendarEvent meeting) =>
        new(meeting.Id, meeting.Subject, meeting.Start, meeting.End, FakeCalendar.Sara) { Condition = Clause };

    // Today's read holds nothing with Sara; the line is written; every later read for a person finds the four meetings.
    private async Task<(PlanId Plan, StepId Step)> WrittenAsync(string line = Line)
    {
        _calendar.ThenRead(CalendarRead.Ok([]));
        await _h.App.ReadCalendarAsync(Ct);
        _calendar.Holding(Budget, Roadmap, Retro, Planning);
        var captured = await _h.App.CaptureAsync(line, null, false, null, null, Ct);
        return (captured.Plan.Id, captured.Step);
    }

    // The poll after the line was saved, a quarter of an hour later.
    private Task PollAsync() => _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));

    private async Task<Decision> FoundAsync(StepId step) =>
        Assert.Single(await _h.DecisionsAboutAsync(step), d => d.Kind == DecisionKind.MeetingFound);

    [Fact]
    public async Task The_poll_after_the_line_was_saved_reads_the_next_seven_days_for_the_name_typed_and_the_request_did_not()
    {
        var (plan, step) = await WrittenAsync();
        Assert.Empty(_calendar.AttendeeReads);
        Assert.Equal(Clause, Assert.IsType<UserAssertedTrigger>(Assert.Single((await _h.StepAsync(plan, step)).Triggers)).Text);

        await PollAsync();

        var at = _h.Time.GetUtcNow();
        Assert.Equal([("sara", at, at.AddDays(7))], _calendar.AttendeeReads);
        Assert.Equal(DecisionDisposition.Deferred, (await FoundAsync(step)).Disposition);
    }

    [Fact]
    public async Task For_a_name_that_is_an_alias_the_read_filters_on_the_persons_address()
    {
        await _h.App.AddPersonAsync("Capo", "Marco Bianchi", FakeCalendar.Marco.Address, Ct);
        await WrittenAsync("Chiamare Luca dopo la call con Capo");

        await PollAsync();

        Assert.Equal(FakeCalendar.Marco.Address, Assert.Single(_calendar.AttendeeReads).Attendee);
    }

    [Fact]
    public async Task The_read_for_a_line_is_made_once_and_a_restart_in_between_does_not_lose_it()
    {
        await WrittenAsync();
        _h.Restart();

        await PollAsync();
        await PollAsync();

        Assert.Single(_calendar.AttendeeReads);
    }

    [Fact]
    public async Task The_read_for_a_person_is_one_calendar_read_with_its_cost()
    {
        await WrittenAsync();
        _calendar.ThenReadWith(CalendarRead.Ok([Budget], HaikuCall));

        await PollAsync();

        var totals = Assert.Single((await _h.App.GetStatusAsync(Ct)).ProviderCalls.Last7Days);
        Assert.Equal(("claude-haiku-5-5", 1, 0.031), (totals.Model, totals.Calls, totals.CostUsd));
    }

    [Fact]
    public async Task The_meetings_found_are_one_card_in_the_digest_asking_for_the_first_with_the_next_two_as_buttons_and_no()
    {
        var (_, step) = await WrittenAsync();

        await PollAsync();

        var found = await FoundAsync(step);
        Assert.Equal([step], found.Steps);
        Assert.Equal([Choice(Budget), Choice(Roadmap), Choice(Retro)], found.Meetings);
        Assert.Equal(
            [
                new DecisionOption(step, DecisionOptionKind.Yes),
                new DecisionOption(step, DecisionOptionKind.OtherMeeting) { Meeting = "evt-roadmap" },
                new DecisionOption(step, DecisionOptionKind.OtherMeeting) { Meeting = "evt-retro" },
                new DecisionOption(step, DecisionOptionKind.No),
            ],
            found.Options);
        Assert.Null(await _h.FlyoutAsync());

        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        var card = Assert.Single(digest.Decisions, d => d.Kind == DecisionKind.MeetingFound);
        Assert.Equal("Is it \"Budget review\", Thu 5 Nov, 11:00–12:00?", card.Title);
        Assert.Equal(
            [
                (DecisionOptionKind.Yes, "Yes", (string?)null),
                (DecisionOptionKind.OtherMeeting, "\"Roadmap\", Fri 6 Nov, 11:00–12:00", "evt-roadmap"),
                (DecisionOptionKind.OtherMeeting, "\"Retro\", Mon 9 Nov, 11:00–12:00", "evt-retro"),
                (DecisionOptionKind.No, "No, keep the condition", null),
            ],
            Assert.Single(card.Steps).Options.Select(o => (o.Kind, o.Label, o.Meeting)));
    }

    [Fact]
    public async Task Yes_binds_the_meeting_trigger_on_the_first_the_condition_is_no_longer_asked_and_the_step_is_due_at_its_end()
    {
        var (plan, step) = await WrittenAsync();
        await PollAsync();

        await _h.App.AnswerDecisionAsync((await FoundAsync(step)).Id, [new StepAnswer(step, DecisionOptionKind.Yes)], Ct);

        Assert.Equal([BoundTo(Budget)], (await _h.StepAsync(plan, step)).Triggers);
        Assert.Empty(await _h.DecisionsAboutAsync(step));
        await _h.PollAtAsync(Budget.End);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan, step)).State);
    }

    [Fact]
    public async Task Another_meeting_of_the_card_binds_that_one()
    {
        var (plan, step) = await WrittenAsync();
        await PollAsync();

        await _h.App.AnswerDecisionAsync((await FoundAsync(step)).Id, [new StepAnswer(step, DecisionOptionKind.OtherMeeting, Meeting: "evt-retro")], Ct);

        Assert.Equal([BoundTo(Retro)], (await _h.StepAsync(plan, step)).Triggers);
        Assert.Empty(await _h.DecisionsAboutAsync(step));
    }

    // Undoing an answer compares the card as it is now with the card the answer left; the
    // card's meetings are a list, read back from the store as a new one each time, and must be compared by their content.
    [Fact]
    public async Task Undoing_yes_on_an_is_it_this_meeting_card_puts_the_condition_and_the_card_back()
    {
        var (plan, step) = await WrittenAsync();
        await PollAsync();
        var found = await FoundAsync(step);
        await _h.App.AnswerDecisionAsync(found.Id, [new StepAnswer(step, DecisionOptionKind.Yes)], Ct);
        var answer = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        _h.Time.Advance(TimeSpan.FromMinutes(1));

        await _h.App.UndoAnswerAsync(answer.Id, Ct);

        Assert.Equal(Clause, Assert.IsType<UserAssertedTrigger>(Assert.Single((await _h.StepAsync(plan, step)).Triggers)).Text);
        var back = await FoundAsync(step);
        Assert.Equal((found.Id, found.Disposition), (back.Id, back.Disposition));
        Assert.Equal(found.Meetings, back.Meetings);
    }

    [Fact]
    public async Task A_meeting_the_card_does_not_offer_is_refused_and_nothing_changes()
    {
        var (plan, step) = await WrittenAsync();
        await PollAsync();
        var found = await FoundAsync(step);

        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.AnswerDecisionAsync(found.Id, [new StepAnswer(step, DecisionOptionKind.OtherMeeting, Meeting: "evt-planning")], Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.AnswerDecisionAsync(found.Id, [new StepAnswer(step, DecisionOptionKind.OtherMeeting)], Ct));

        Assert.Equal(Clause, Assert.IsType<UserAssertedTrigger>(Assert.Single((await _h.StepAsync(plan, step)).Triggers)).Text);
        Assert.Equal(DecisionDisposition.Deferred, (await FoundAsync(step)).Disposition);
    }

    [Fact]
    public async Task No_keeps_the_condition_asked_in_the_digest_and_the_calendar_is_not_read_again_for_it()
    {
        var (plan, step) = await WrittenAsync();
        await PollAsync();

        await _h.App.AnswerDecisionAsync((await FoundAsync(step)).Id, [new StepAnswer(step, DecisionOptionKind.No)], Ct);
        await PollAsync();

        Assert.Equal(Clause, Assert.IsType<UserAssertedTrigger>(Assert.Single((await _h.StepAsync(plan, step)).Triggers)).Text);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal((DecisionKind.ConditionHappened, DecisionDisposition.Deferred), (asked.Kind, asked.Disposition));
        Assert.Single(_calendar.AttendeeReads);
    }

    [Fact]
    public async Task No_meeting_found_makes_no_card_and_the_condition_stays_asked_in_the_digest()
    {
        var (_, step) = await WrittenAsync();
        _calendar.ThenReadWith(CalendarRead.Ok([]));

        await PollAsync();
        await PollAsync();

        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(await _h.DecisionsAboutAsync(step)).Kind);
        Assert.Single(_calendar.AttendeeReads);
    }

    // A read for a person that fails is the calendar's failure and is made again
    // at the next poll; while the calendar is not available it waits; it is dropped once nothing waits on it.
    [Fact]
    public async Task A_read_for_a_person_that_fails_is_the_calendars_failure_and_is_made_again_at_the_next_poll()
    {
        var (_, step) = await WrittenAsync();
        _calendar.ThenReadWith(CalendarRead.Failed(SourceFailureKind.Unreachable, "timeout"));

        await PollAsync();

        Assert.Single(_calendar.AttendeeReads);
        Assert.DoesNotContain(await _h.DecisionsAboutAsync(step), d => d.Kind == DecisionKind.MeetingFound);
        var failing = Assert.Single((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal(("m365-calendar", SourceFailureKind.Unreachable), (failing.Source.Value, failing.Kind));

        await PollAsync();

        Assert.Equal(2, _calendar.AttendeeReads.Count);
        Assert.Equal(DecisionDisposition.Deferred, (await FoundAsync(step)).Disposition);
    }

    [Fact]
    public async Task A_read_for_a_person_waits_while_the_calendar_is_not_available_and_is_made_at_the_first_poll_once_it_answers()
    {
        _calendar.ThenRead(FakeCalendar.NotAvailable);
        await _h.App.ReadCalendarAsync(Ct);
        var captured = await _h.App.CaptureAsync(Line, null, false, null, null, Ct);
        await PollAsync();
        Assert.Empty(_calendar.AttendeeReads);

        _calendar.Holding(Budget, Roadmap, Retro, Planning);
        _h.Time.Advance(TimeSpan.FromMinutes(30));
        await _h.App.ReadCalendarAsync(Ct);
        await PollAsync();

        Assert.Single(_calendar.AttendeeReads);
        Assert.Equal(DecisionDisposition.Deferred, (await FoundAsync(captured.Step)).Disposition);
    }

    [Fact]
    public async Task A_read_for_a_person_still_to_make_is_dropped_when_its_step_is_dropped()
    {
        var (_, step) = await WrittenAsync();
        _calendar.ThenReadWith(CalendarRead.Failed(SourceFailureKind.Unreachable, "timeout"));
        await PollAsync();

        await _h.App.DropStepAsync(step, Ct);
        await PollAsync();

        Assert.Single(_calendar.AttendeeReads);
    }

    [Fact]
    public async Task A_read_for_a_person_still_to_make_is_dropped_when_its_condition_is_answered_it_happened()
    {
        var (_, step) = await WrittenAsync();
        _calendar.ThenReadWith(CalendarRead.Failed(SourceFailureKind.Unreachable, "timeout"));
        await PollAsync();
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step), d => d.Kind == DecisionKind.ConditionHappened);

        await _h.App.AnswerDecisionAsync(asked.Id, [new StepAnswer(step, DecisionOptionKind.ItHappened)], Ct);
        await PollAsync();

        Assert.Single(_calendar.AttendeeReads);
    }

    [Fact]
    public async Task An_alias_whose_address_has_no_plain_shape_makes_no_read_and_no_failure_and_the_step_keeps_its_condition()
    {
        await _h.App.AddPersonAsync("Obi", "Marco Bianchi", "m'bianchi@example.com", Ct);
        var (plan, step) = await WrittenAsync("Chiamare Luca dopo la call con Obi");

        await PollAsync();

        Assert.Empty(_calendar.AttendeeReads);
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal("dopo la call con Obi", Assert.IsType<UserAssertedTrigger>(Assert.Single((await _h.StepAsync(plan, step)).Triggers)).Text);
        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(await _h.DecisionsAboutAsync(step)).Kind);
    }

    [Fact]
    public async Task With_the_calendar_not_available_no_read_is_made_and_the_step_keeps_its_condition()
    {
        _calendar.ThenRead(FakeCalendar.NotAvailable);
        await _h.App.ReadCalendarAsync(Ct);
        var captured = await _h.App.CaptureAsync(Line, null, false, null, null, Ct);

        await PollAsync();

        Assert.Empty(_calendar.AttendeeReads);
        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(await _h.DecisionsAboutAsync(captured.Step)).Kind);
        Assert.Equal(Clause, Assert.IsType<UserAssertedTrigger>(Assert.Single(Assert.Single(captured.Plan.Steps).Triggers)).Text);
    }

    [Fact]
    public async Task With_no_calendar_the_line_is_a_condition_as_before_and_says_nothing_of_a_meeting()
    {
        using var none = new CoreHarness();

        var captured = await none.App.CaptureAsync(Line, null, false, null, null, Ct);
        await none.PollAtAsync(none.Time.GetUtcNow().AddMinutes(15));

        Assert.Equal("condition: dopo la riunione con Sara, asked in the digest", captured.Reading);
        Assert.Null(captured.Remember);
        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(await none.DecisionsAboutAsync(captured.Step)).Kind);
    }
}
