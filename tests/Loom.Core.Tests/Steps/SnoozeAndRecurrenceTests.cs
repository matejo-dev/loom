using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// Snooze and recurrence set the step's next prompt time: when it passes and the step has no open
/// or presented decision, a new one opens; while one is open, nothing is added.
/// </summary>
public sealed class SnoozeAndRecurrenceTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    // The plan of the step DueStepAsync made due.
    private PlanId _plan;

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset Due => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task A_reminder_snoozed_for_an_hour_is_not_asked_about_before_the_hour_ends_and_is_asked_again_then()
    {
        var step = await DueStepAsync();
        var first = Assert.Single(await _h.DecisionsAboutAsync(step.Id));

        await _h.App.AnswerDecisionAsync(first.Id, [new StepAnswer(step.Id, DecisionOptionKind.SnoozeOneHour)], Ct);

        var snoozed = await _h.StepAsync(_plan, step.Id);
        Assert.Equal((StepState.Due, (DateTimeOffset?)Due.AddHours(1)), (snoozed.State, snoozed.NextPromptAt));
        await _h.PollAtAsync(Due.AddMinutes(59));
        Assert.Empty(await _h.DecisionsAboutAsync(step.Id));

        await _h.PollAtAsync(Due.AddHours(1));

        var again = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        Assert.NotEqual(first.Id, again.Id);
        Assert.Equal((DecisionDisposition.Open, Due.AddHours(1)), (again.Disposition, again.OpenedAt));
    }

    [Fact]
    public async Task A_reminder_snoozed_until_the_next_start_of_day_is_asked_again_at_that_time_and_not_before()
    {
        var step = await DueStepAsync(answeredAt: Due.AddHours(5));
        var first = Assert.Single(await _h.DecisionsAboutAsync(step.Id));

        await _h.App.AnswerDecisionAsync(first.Id, [new StepAnswer(step.Id, DecisionOptionKind.SnoozeUntilStartOfDay)], Ct);

        var tomorrow = CoreHarness.StartOfDay(Thursday.AddDays(1));
        Assert.Equal(tomorrow, (await _h.StepAsync(_plan, step.Id)).NextPromptAt);
        await _h.PollAtAsync(tomorrow.AddMinutes(-1));
        Assert.Empty(await _h.DecisionsAboutAsync(step.Id));
        await _h.PollAtAsync(tomorrow);
        Assert.Single(await _h.DecisionsAboutAsync(step.Id));
    }

    [Fact]
    public async Task A_snooze_survives_a_restart()
    {
        var step = await DueStepAsync();
        var first = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        await _h.App.AnswerDecisionAsync(first.Id, [new StepAnswer(step.Id, DecisionOptionKind.SnoozeOneHour)], Ct);

        _h.Restart();
        await _h.PollAtAsync(Due.AddMinutes(30));
        Assert.Empty(await _h.DecisionsAboutAsync(step.Id));
        _h.Restart();
        await _h.PollAtAsync(Due.AddHours(1));

        Assert.Single(await _h.DecisionsAboutAsync(step.Id));
    }

    [Fact]
    public async Task A_recurring_reminder_is_asked_again_at_each_interval_while_its_decision_is_not_open_until_it_is_done()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday));
        _plan = plan.Id;
        var step = plan.Steps[0].Id;
        var edited = await _h.App.EditStepAsync(step, new StepEdit(Recurrence: TimeSpan.FromHours(4)), Ct);
        Assert.Equal(TimeSpan.FromHours(4), edited.Steps[0].Recurrence);

        await _h.PollAtAsync(Due);
        var first = Assert.Single(await _h.DecisionsAboutAsync(step));

        // Still open four hours later: nothing is added.
        await _h.PollAtAsync(Due.AddHours(4));
        Assert.Equal(first.Id, Assert.Single(await _h.DecisionsAboutAsync(step)).Id);

        // Deferred ("later"): the next interval asks again with a decision of its own.
        await _h.App.DeferDecisionAsync(first.Id, Ct);
        await _h.PollAtAsync(Due.AddHours(8));
        var again = (await _h.DecisionsAboutAsync(step)).Single(d => d.Disposition == DecisionDisposition.Open);
        Assert.NotEqual(first.Id, again.Id);

        await _h.App.AnswerDecisionAsync(again.Id, [new StepAnswer(step, DecisionOptionKind.Done)], Ct);
        await _h.PollAtAsync(Due.AddHours(12));
        await _h.PollAtAsync(Due.AddDays(3));

        Assert.Equal(StepState.Done, (await _h.StepAsync(plan.Id, step)).State);
        Assert.DoesNotContain(await _h.DecisionsAboutAsync(step), d => d.Disposition == DecisionDisposition.Open);
    }

    [Fact]
    public async Task A_recurring_reminder_snoozed_is_asked_again_when_the_snooze_ends_and_then_at_its_interval()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday));
        var step = plan.Steps[0].Id;
        await _h.App.EditStepAsync(step, new StepEdit(Recurrence: TimeSpan.FromHours(4)), Ct);
        await _h.PollAtAsync(Due);
        var first = Assert.Single(await _h.DecisionsAboutAsync(step));

        await _h.App.AnswerDecisionAsync(first.Id, [new StepAnswer(step, DecisionOptionKind.SnoozeOneHour)], Ct);
        await _h.PollAtAsync(Due.AddHours(1));
        var second = Assert.Single(await _h.DecisionsAboutAsync(step));
        await _h.App.DeferDecisionAsync(second.Id, Ct);

        await _h.PollAtAsync(Due.AddHours(5).AddMinutes(-1));
        Assert.DoesNotContain(await _h.DecisionsAboutAsync(step), d => d.Disposition == DecisionDisposition.Open);
        await _h.PollAtAsync(Due.AddHours(5));
        Assert.Contains(await _h.DecisionsAboutAsync(step), d => d.Disposition == DecisionDisposition.Open);
    }

    // A recurring reminder deferred has two cards once its interval passes, the deferred
    // one and the one the recurrence opened. Snoozing it on the older card snoozes the reminder: no card about it raises a
    // flyout before the snooze ends, and one asks again when it ends.
    [Fact]
    public async Task A_recurring_reminder_snoozed_on_its_older_deferred_card_is_not_asked_about_on_its_newer_card_before_the_snooze_ends()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday));
        var step = plan.Steps[0].Id;
        await _h.App.EditStepAsync(step, new StepEdit(Recurrence: TimeSpan.FromHours(4)), Ct);
        await _h.PollAtAsync(Due);
        var first = Assert.Single(await _h.DecisionsAboutAsync(step));
        await _h.App.DeferDecisionAsync(first.Id, Ct);
        await _h.PollAtAsync(Due.AddHours(4));
        var newer = (await _h.DecisionsAboutAsync(step)).Single(d => d.Disposition == DecisionDisposition.Open);

        await _h.App.AnswerDecisionAsync(first.Id, [new StepAnswer(step, DecisionOptionKind.SnoozeOneHour)], Ct);

        Assert.DoesNotContain(await _h.DecisionsAboutAsync(step), d => d.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented);
        Assert.DoesNotContain(newer.Id, (await _h.FlyoutAsync())?.Decisions.Select(d => d.Id) ?? []);
        await _h.PollAtAsync(Due.AddHours(5).AddMinutes(-1));
        Assert.DoesNotContain(await _h.DecisionsAboutAsync(step), d => d.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented);

        await _h.PollAtAsync(Due.AddHours(5));

        Assert.Single(await _h.DecisionsAboutAsync(step), d => d.Disposition == DecisionDisposition.Open);
    }

    // The card that also asks about other steps: due steps of one
    // plan whose prompt times pass at the same poll share a card. Snoozing one of them on its older card takes it out of
    // the shared card, which stays for the other step with that step's options only.
    [Fact]
    public async Task A_reminder_snoozed_on_its_older_card_leaves_a_newer_card_shared_with_another_step_asking_only_about_that_step()
    {
        var plan = await _h.ConfirmedAsync(
            Extracted.OnDate("Chase Luca for the load test", Thursday), Extracted.OnConditions("Send the release notes", "the release is out"));
        var (chase, notes) = (plan.Steps[0].Id, plan.Steps[1].Id);
        await _h.App.EditStepAsync(chase, new StepEdit(Recurrence: TimeSpan.FromHours(4)), Ct);
        await _h.App.EditStepAsync(notes, new StepEdit(Recurrence: TimeSpan.FromHours(4)), Ct);
        await _h.PollAtAsync(Due);
        var older = Assert.Single(await _h.DecisionsAboutAsync(chase));
        await _h.App.DeferDecisionAsync(older.Id, Ct);
        var happened = Assert.Single(await _h.DecisionsAboutAsync(notes), d => d.Kind == DecisionKind.ConditionHappened);
        await _h.App.AnswerDecisionAsync(happened.Id, [new StepAnswer(notes, DecisionOptionKind.ItHappened)], Ct);
        await _h.App.DeferDecisionAsync(Assert.Single(await _h.DecisionsAboutAsync(notes), d => d.Kind == DecisionKind.StepsDue).Id, Ct);
        await _h.PollAtAsync(Due.AddHours(4));
        var shared = (await _h.DecisionsAboutAsync(chase)).Single(d => d.Disposition == DecisionDisposition.Open);
        Assert.Equal([chase, notes], shared.Steps);

        await _h.App.AnswerDecisionAsync(older.Id, [new StepAnswer(chase, DecisionOptionKind.SnoozeOneHour)], Ct);

        var stays = Assert.Single(await _h.App.ListDecisionsAsync(Ct), d => d.Id == shared.Id);
        Assert.Equal(DecisionDisposition.Open, stays.Disposition);
        Assert.Equal([notes], stays.Steps);
        Assert.All(stays.Options, o => Assert.Equal(notes, o.Step));
        Assert.DoesNotContain(await _h.DecisionsAboutAsync(chase), d => d.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented);
        Assert.DoesNotContain(chase, (await _h.FlyoutAsync())?.Decisions.SelectMany(d => d.Steps).Select(s => s.Id) ?? []);
        await _h.PollAtAsync(Due.AddHours(5).AddMinutes(-1));
        Assert.DoesNotContain(await _h.DecisionsAboutAsync(chase), d => d.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented);

        await _h.PollAtAsync(Due.AddHours(5));

        Assert.Single(await _h.DecisionsAboutAsync(chase), d => d.Disposition == DecisionDisposition.Open);
    }

    [Fact]
    public async Task A_recurring_reminder_dropped_is_never_asked_about_again()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday));
        var step = plan.Steps[0].Id;
        await _h.App.EditStepAsync(step, new StepEdit(Recurrence: TimeSpan.FromHours(4)), Ct);
        await _h.PollAtAsync(Due);
        var first = Assert.Single(await _h.DecisionsAboutAsync(step));

        await _h.App.AnswerDecisionAsync(first.Id, [new StepAnswer(step, DecisionOptionKind.Drop)], Ct);
        for (var hours = 4; hours <= 48; hours += 4)
        {
            await _h.PollAtAsync(Due.AddHours(hours));
        }

        Assert.Equal(StepState.Dropped, (await _h.StepAsync(plan.Id, step)).State);
        Assert.Empty(await _h.DecisionsAboutAsync(step));
    }

    [Fact]
    public async Task A_recurrence_of_zero_removes_it_and_a_negative_one_is_refused()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday));
        var step = plan.Steps[0].Id;
        await _h.App.EditStepAsync(step, new StepEdit(Recurrence: TimeSpan.FromHours(4)), Ct);

        var removed = await _h.App.EditStepAsync(step, new StepEdit(Recurrence: TimeSpan.Zero), Ct);

        Assert.Null(removed.Steps[0].Recurrence);
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.EditStepAsync(step, new StepEdit(Recurrence: TimeSpan.FromHours(-1)), Ct));
    }

    [Fact]
    public async Task The_extraction_never_sets_a_recurrence()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Check the dashboard every Monday", Thursday), Extracted.Manual("Write the ADR"));

        Assert.All(plan.Steps, s => Assert.Null(s.Recurrence));
    }

    // A reminder due on Thursday, made due by a poll at its time; the clock is then at answeredAt, by default at that time.
    private async Task<Step> DueStepAsync(DateTimeOffset? answeredAt = null)
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday));
        _plan = plan.Id;
        await _h.PollAtAsync(Due);
        _h.Time.SetUtcNow(answeredAt ?? Due);
        return await _h.StepAsync(plan.Id, plan.Steps[0].Id);
    }
}
