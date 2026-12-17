using Loom.Core.Images;
using Loom.Core.Plans;

namespace Loom.Core.Tests.Images;

/// <summary>
/// When the file of an image kept with a step is deleted: <c>Capture:ImageDaysKept</c>
/// whole days, 1 to 30, 2 by default, after the step is done or dropped, counted from its latest done or drop, so that a step
/// answered again (an undo, a drop taken back) starts the count again from its next done or drop. A pure function of the
/// clock: a changed setting applies at the next call.
/// </summary>
public sealed class ImageRetentionTests
{
    private static readonly PlanId Plan = PlanId.New();
    private static readonly StepId Written = StepId.New();
    private static readonly StepId Other = StepId.New();

    /// <summary>Wednesday 4 November 2026, 09:30 UTC: when the line was written down.</summary>
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private static Step StepIn(StepState state) =>
        new(Written, StepAction.Remind, "Comprare il latte", [], [], state);

    private static PlanEvent Event(PlanEventKind kind, DateTimeOffset at, StepId? step = null) =>
        new(Plan, at, kind, null, null, step);

    private static readonly PlanEvent Added = Event(PlanEventKind.PrivateItemAdded, T0);

    [Fact]
    public void By_default_an_image_is_kept_two_days_and_a_user_may_set_one_to_thirty()
    {
        Assert.Equal(
            (2, 1, 30),
            (ImageRetention.DefaultDaysKept, ImageRetention.LeastDaysKept, ImageRetention.MostDaysKept));
    }

    [Theory]
    [InlineData(StepState.Pending)]
    [InlineData(StepState.Due)]
    public void The_image_of_a_step_neither_done_nor_dropped_is_kept_however_long_ago_it_was_written(StepState state)
    {
        Assert.False(ImageRetention.Expired(StepIn(state), [Added], ImageRetention.DefaultDaysKept, T0.AddYears(1)));
    }

    [Theory]
    [InlineData(PlanEventKind.StepDone, StepState.Done)]
    [InlineData(PlanEventKind.StepDropped, StepState.Dropped)]
    public void The_image_of_a_step_done_or_dropped_is_kept_for_the_days_set_and_deleted_once_it_has_been_so_for_longer(
        PlanEventKind closed, StepState state)
    {
        var at = T0.AddHours(3);
        IReadOnlyList<PlanEvent> history = [Added, Event(closed, at, Written)];
        var step = StepIn(state);

        Assert.False(ImageRetention.Expired(step, history, 2, at));
        Assert.False(ImageRetention.Expired(step, history, 2, at.AddDays(2).AddMinutes(-1)));
        Assert.False(ImageRetention.Expired(step, history, 2, at.AddDays(2)));
        Assert.True(ImageRetention.Expired(step, history, 2, at.AddDays(2).AddTicks(1)));
    }

    [Fact]
    public void A_step_done_then_undone_keeps_its_image_while_it_is_back_to_answer()
    {
        IReadOnlyList<PlanEvent> history =
        [
            Added,
            Event(PlanEventKind.StepDone, T0.AddHours(1), Written),
            Event(PlanEventKind.AnswerUndone, T0.AddHours(2)),
        ];

        Assert.False(ImageRetention.Expired(StepIn(StepState.Due), history, 2, T0.AddDays(10)));
    }

    [Fact]
    public void A_step_answered_again_after_an_undo_starts_the_count_again_from_its_next_done_or_drop()
    {
        var first = T0.AddHours(1);
        var again = T0.AddDays(1);
        IReadOnlyList<PlanEvent> history =
        [
            Added,
            Event(PlanEventKind.StepDone, first, Written),
            Event(PlanEventKind.AnswerUndone, first.AddMinutes(10)),
            Event(PlanEventKind.StepDropped, again, Written),
        ];
        var step = StepIn(StepState.Dropped);

        Assert.False(ImageRetention.Expired(step, history, 2, first.AddDays(2).AddHours(1)));
        Assert.False(ImageRetention.Expired(step, history, 2, again.AddDays(2)));
        Assert.True(ImageRetention.Expired(step, history, 2, again.AddDays(2).AddMinutes(1)));
    }

    [Fact]
    public void The_events_of_another_step_of_the_plan_do_not_move_the_count()
    {
        var done = T0.AddHours(1);
        IReadOnlyList<PlanEvent> history =
        [
            Added,
            Event(PlanEventKind.StepDone, done, Written),
            Event(PlanEventKind.StepDropped, done.AddDays(1), Other),
        ];

        Assert.True(ImageRetention.Expired(StepIn(StepState.Done), history, 2, done.AddDays(2).AddMinutes(1)));
    }

    [Fact]
    public void A_changed_setting_applies_to_the_same_history_at_the_next_call()
    {
        var done = T0.AddHours(1);
        IReadOnlyList<PlanEvent> history = [Added, Event(PlanEventKind.StepDone, done, Written)];
        var step = StepIn(StepState.Done);
        var threeDaysLater = done.AddDays(3);

        Assert.True(ImageRetention.Expired(step, history, 1, threeDaysLater));
        Assert.True(ImageRetention.Expired(step, history, 2, threeDaysLater));
        Assert.False(ImageRetention.Expired(step, history, 5, threeDaysLater));
        Assert.False(ImageRetention.Expired(step, history, 30, done.AddDays(30)));
        Assert.True(ImageRetention.Expired(step, history, 30, done.AddDays(30).AddMinutes(1)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(31)]
    public void Days_kept_outside_one_to_thirty_are_refused(int daysKept)
    {
        IReadOnlyList<PlanEvent> history = [Added, Event(PlanEventKind.StepDone, T0, Written)];

        Assert.Throws<ArgumentOutOfRangeException>(() => ImageRetention.Expired(StepIn(StepState.Done), history, daysKept, T0.AddDays(40)));
    }
}
