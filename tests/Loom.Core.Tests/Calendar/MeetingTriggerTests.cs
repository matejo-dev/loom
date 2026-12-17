using Loom.Core.Calendar;
using Loom.Core.Decisions;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Calendar;

/// <summary>
/// Through the application: a meeting trigger follows its meeting. Each read of today's calendar moves it with its meeting; a read that
/// finds the meeting cancelled, or no longer has it, turns it back into the condition, with the meeting's subject in its
/// text, asked in the digest; with the connector gone it is kept and latches by its stored end. The
/// line was written at 10:30 in the user's zone (+01:00) on Wednesday 4 November 2026, bound to a meeting with Sara from
/// 14:00 to 15:00.
/// </summary>
public sealed class MeetingTriggerTests : IDisposable
{
    private const string Line = "Mandare il verbale dopo la riunione con Sara";
    private const string Clause = "dopo la riunione con Sara";

    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private static readonly CalendarEvent Budget = FakeCalendar.Meeting("evt-budget", "Budget review", Today.AddHours(13), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Design = FakeCalendar.Meeting("evt-design", "Design sync", Today.AddHours(16), TimeSpan.FromMinutes(30), [FakeCalendar.Elena]);

    private readonly FakeCalendar _calendar = new FakeCalendar().Holding(Budget, Design);
    private readonly CoreHarness _h;

    public MeetingTriggerTests() => _h = new CoreHarness(calendar: _calendar);

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static MeetingTrigger Bound => new(Budget.Id, Budget.Subject, Budget.Start, Budget.End, FakeCalendar.Sara) { Condition = Clause };

    // Today's calendar read, the line written and bound to the budget review.
    private async Task<(PlanId Plan, StepId Step)> BoundAsync()
    {
        await _h.App.ReadCalendarAsync(Ct);
        var captured = await _h.App.CaptureAsync(Line, null, false, null, null, Ct);
        Assert.Equal([Bound], Assert.Single(captured.Plan.Steps).Triggers);
        return (captured.Plan.Id, captured.Step);
    }

    // The next read of today's calendar, half an hour later, when its schedule lets it run.
    private Task ReadLaterAsync()
    {
        _h.Time.Advance(TimeSpan.FromMinutes(30));
        return _h.App.ReadCalendarAsync(Ct);
    }

    [Fact]
    public async Task A_meeting_moved_later_moves_its_trigger_and_the_step_is_due_at_the_new_end()
    {
        var (plan, step) = await BoundAsync();
        var moved = Budget with { Start = Today.AddHours(15), End = Today.AddHours(16).AddMinutes(30) };
        _calendar.Holding(moved, Design);

        await ReadLaterAsync();

        Assert.Equal([Bound with { Start = moved.Start, End = moved.End }], (await _h.StepAsync(plan, step)).Triggers);
        await _h.PollAtAsync(Budget.End);
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan, step)).State);
        await _h.PollAtAsync(moved.End);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan, step)).State);
    }

    [Fact]
    public async Task A_meeting_read_as_cancelled_turns_the_trigger_back_into_the_condition_with_its_subject_asked_in_the_digest()
    {
        var (plan, step) = await BoundAsync();
        _calendar.Holding(Budget with { IsCancelled = true }, Design);

        await ReadLaterAsync();

        const string Text = "dopo la riunione con Sara: \"Budget review\" was cancelled";
        Assert.Equal([new UserAssertedTrigger(Text)], (await _h.StepAsync(plan, step)).Triggers);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal((DecisionKind.ConditionHappened, DecisionDisposition.Deferred), (asked.Kind, asked.Disposition));

        await _h.PollAtAsync(Budget.End);
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan, step)).State);
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        Assert.Equal("Did it happen? " + Text, Assert.Single(digest.Decisions).Title);
    }

    [Fact]
    public async Task A_meeting_gone_from_a_read_of_its_day_turns_the_trigger_back_into_the_condition()
    {
        var (plan, step) = await BoundAsync();
        _calendar.Holding(Design);

        await ReadLaterAsync();

        Assert.Equal(
            [new UserAssertedTrigger("dopo la riunione con Sara: \"Budget review\" is no longer in the calendar")],
            (await _h.StepAsync(plan, step)).Triggers);
        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(await _h.DecisionsAboutAsync(step)).Kind);
    }

    [Fact]
    public async Task With_the_connector_gone_the_trigger_is_kept_and_latches_by_its_stored_end()
    {
        var (plan, step) = await BoundAsync();
        _calendar.Calendar = FakeCalendar.NotAvailable;
        _calendar.ThenProbe(FakeCalendar.NotAvailable);

        await ReadLaterAsync();
        await ReadLaterAsync();

        Assert.False((await _h.App.GetStatusAsync(Ct)).MeetingHoldActive);
        Assert.Equal([Bound], (await _h.StepAsync(plan, step)).Triggers);
        await _h.PollAtAsync(Budget.End);
        var due = await _h.StepAsync(plan, step);
        Assert.Equal(StepState.Due, due.State);
        Assert.Equal(Budget.End, Assert.IsType<MeetingTrigger>(Assert.Single(due.Triggers)).LatchedAt);
    }

    [Fact]
    public async Task A_latched_trigger_stays_latched_and_the_step_due_when_a_later_read_no_longer_has_the_meeting()
    {
        var (plan, step) = await BoundAsync();
        await _h.PollAtAsync(Budget.End);
        _calendar.Holding(Design);

        await _h.App.ReadCalendarAsync(Ct);

        var due = await _h.StepAsync(plan, step);
        Assert.Equal(StepState.Due, due.State);
        Assert.Equal([Bound with { LatchedAt = Budget.End }], due.Triggers);
    }
}
