using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// Decisions about due steps: one per plan and firing trigger, at most one open per step, answered
/// once by compare-and-set, with the options of the step's action.
/// </summary>
public sealed class DecisionTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset Due => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task Steps_of_one_plan_due_on_the_same_trigger_share_one_decision_and_a_step_due_on_another_gets_its_own()
    {
        var plan = await _h.ConfirmedAsync(
            Extracted.OnDate("Review stream A", Thursday),
            Extracted.OnDate("Review stream B", Thursday),
            Extracted.OnDate("Book the retro", Thursday.AddDays(1)));
        var other = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));

        await _h.PollAtAsync(Due.AddDays(1));

        var decisions = await _h.App.ListDecisionsAsync(Ct);
        Assert.Equal(3, decisions.Count);
        Assert.Contains(decisions, d => d.Plan == plan.Id && d.Steps.SequenceEqual([plan.Steps[0].Id, plan.Steps[1].Id]));
        Assert.Contains(decisions, d => d.Plan == plan.Id && d.Steps.SequenceEqual([plan.Steps[2].Id]));
        Assert.Contains(decisions, d => d.Plan == other.Id && d.Steps.SequenceEqual([other.Steps[0].Id]));
    }

    [Fact]
    public async Task Steps_due_at_confirmation_get_one_decision_already_deferred_and_answerable()
    {
        var now = _h.Time.GetUtcNow();

        var plan = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"), Extracted.Manual("Book the room"), Extracted.OnDate("Send it", Thursday));

        Assert.Equal([StepState.Due, StepState.Due, StepState.Pending], plan.Steps.Select(s => s.State));
        var decision = Assert.Single(await _h.App.ListDecisionsAsync(Ct));
        Assert.Equal((DecisionKind.StepsDue, DecisionDisposition.Deferred), (decision.Kind, decision.Disposition));
        Assert.Equal((now, (DateTimeOffset?)now), (decision.OpenedAt, decision.DeferredAt));
        Assert.Null(decision.Trigger);
        Assert.Equal([plan.Steps[0].Id, plan.Steps[1].Id], decision.Steps);

        await _h.App.AnswerDecisionAsync(
            decision.Id,
            [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done), new StepAnswer(plan.Steps[1].Id, DecisionOptionKind.Drop)],
            Ct);

        Assert.Equal([StepState.Done, StepState.Dropped, StepState.Pending], (await _h.PlanAsync(plan.Id)).Steps.Select(s => s.State));
    }

    [Theory]
    [InlineData(ExtractedAction.Remind)]
    [InlineData(ExtractedAction.SendMessage)]
    [InlineData(ExtractedAction.ReviewPullRequest)]
    [InlineData(ExtractedAction.PrepareMeeting)]
    public async Task A_due_reminder_and_a_meeting_to_prepare_are_answered_done_snoozed_or_dropped(ExtractedAction action)
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Follow up", Thursday, action));
        var step = plan.Steps[0].Id;

        await _h.PollAtAsync(Due);

        Assert.Equal(
            [
                new DecisionOption(step, DecisionOptionKind.Done),
                new DecisionOption(step, DecisionOptionKind.Drop),
                new DecisionOption(step, DecisionOptionKind.SnoozeOneHour),
                new DecisionOption(step, DecisionOptionKind.SnoozeUntilStartOfDay),
                new DecisionOption(step, DecisionOptionKind.Postpone),
            ],
            Assert.Single(await _h.DecisionsAboutAsync(step)).Options);
    }

    [Theory]
    [InlineData(ExtractedAction.CreateWorkItem)]
    [InlineData(ExtractedAction.UpdateWorkItem)]
    public async Task A_due_work_item_step_is_a_reminder_offering_the_reminders_options_only_and_done_closes_it_in_one_answer(ExtractedAction action)
    {
        // Neither "you do it" nor "loom does it": loom writes to no work tracker,
        // so the user does the work item and the step is a reminder from the start.
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Open the cleanup item", Thursday, action));
        var step = plan.Steps[0].Id;

        await _h.PollAtAsync(Due);

        var decision = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal(
            [
                (step, DecisionOptionKind.Done),
                (step, DecisionOptionKind.Drop),
                (step, DecisionOptionKind.SnoozeOneHour),
                (step, DecisionOptionKind.SnoozeUntilStartOfDay),
                (step, DecisionOptionKind.Postpone),
            ],
            decision.Options.Select(o => (o.Step, o.Kind)));

        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(step, DecisionOptionKind.Done)], Ct);

        var after = await _h.StepAsync(plan.Id, step);
        Assert.Equal((StepState.Done, plan.Steps[0].Action), (after.State, after.Action));
        Assert.Empty(await _h.DecisionsAboutAsync(step));
    }

    [Fact]
    public async Task A_decision_is_answered_once_and_a_second_answer_is_refused_as_already_answered()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Follow up", Thursday));
        var step = plan.Steps[0].Id;
        await _h.PollAtAsync(Due);
        var decision = Assert.Single(await _h.DecisionsAboutAsync(step));
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(step, DecisionOptionKind.SnoozeOneHour)], Ct);

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(step, DecisionOptionKind.Drop)], Ct));

        Assert.Contains("already answered", refused.Message, StringComparison.Ordinal);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step)).State);
    }

    [Fact]
    public async Task An_answer_that_leaves_out_a_due_step_of_the_decision_or_names_a_step_it_does_not_ask_about_is_refused()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Review stream A", Thursday), Extracted.OnDate("Review stream B", Thursday));
        await _h.PollAtAsync(Due);
        var decision = Assert.Single(await _h.App.ListDecisionsAsync(Ct));

        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done)], Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AnswerDecisionAsync(
            decision.Id,
            [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done), new StepAnswer(plan.Steps[1].Id, DecisionOptionKind.Done), new StepAnswer(StepId.New(), DecisionOptionKind.Done)],
            Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AnswerDecisionAsync(DecisionId.New(), [], Ct));

        Assert.Equal(DecisionDisposition.Open, Assert.Single(await _h.App.ListDecisionsAsync(Ct)).Disposition);
        Assert.All((await _h.PlanAsync(plan.Id)).Steps, s => Assert.Equal(StepState.Due, s.State));
    }

    [Fact]
    public async Task A_step_marked_done_by_command_is_no_longer_asked_about_and_the_other_steps_of_its_decision_still_are()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Review stream A", Thursday), Extracted.OnDate("Review stream B", Thursday));
        await _h.PollAtAsync(Due);
        var decision = Assert.Single(await _h.App.ListDecisionsAsync(Ct));

        await _h.App.MarkStepDoneAsync(plan.Steps[0].Id, Ct);
        Assert.Equal(decision.Id, Assert.Single(await _h.App.ListDecisionsAsync(Ct)).Id);

        // Only the step still due is answered.
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[1].Id, DecisionOptionKind.Done)], Ct);
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));

        var single = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday.AddDays(1)));
        await _h.PollAtAsync(Due.AddDays(1));
        Assert.Single(await _h.DecisionsAboutAsync(single.Steps[0].Id));
        await _h.App.DropStepAsync(single.Steps[0].Id, Ct);
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task Later_defers_a_decision_and_resurfacing_puts_it_back_among_the_open_ones()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Follow up", Thursday));
        await _h.PollAtAsync(Due);
        var decision = Assert.Single(await _h.App.ListDecisionsAsync(Ct));
        _h.Time.Advance(TimeSpan.FromMinutes(5));

        var deferred = await _h.App.DeferDecisionAsync(decision.Id, Ct);

        Assert.Equal((DecisionDisposition.Deferred, (DateTimeOffset?)_h.Time.GetUtcNow()), (deferred.Disposition, deferred.DeferredAt));
        Assert.Equal(DecisionDisposition.Deferred, Assert.Single(await _h.App.ListDecisionsAsync(Ct)).Disposition);

        var resurfaced = await _h.App.ResurfaceDecisionAsync(decision.Id, Ct);

        Assert.Equal(DecisionDisposition.Open, resurfaced.Disposition);
        Assert.Equal(decision.Id, Assert.Single(await _h.App.ListDecisionsAsync(Ct)).Id);
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.ResurfaceDecisionAsync(decision.Id, Ct));
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.DeferDecisionAsync(decision.Id, Ct));
    }

    [Fact]
    public async Task Decisions_and_the_steps_they_made_due_survive_a_restart()
    {
        var plan = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"), Extracted.OnDate("Send it", Thursday));
        await _h.PollAtAsync(Due.AddHours(2));
        var before = await _h.App.ListDecisionsAsync(Ct);
        var planBefore = await _h.PlanAsync(plan.Id);

        _h.Restart();

        var after = await _h.App.ListDecisionsAsync(Ct);
        Assert.Equal(before.Select(d => (d.Id, d.Kind, d.Plan, d.Disposition, d.OpenedAt, d.DeferredAt)), after.Select(d => (d.Id, d.Kind, d.Plan, d.Disposition, d.OpenedAt, d.DeferredAt)));
        Assert.Equal(before.Select(d => d.Steps.ToList()), after.Select(d => d.Steps.ToList()));
        Assert.Equal(before.Select(d => d.Options.ToList()), after.Select(d => d.Options.ToList()));
        Assert.Equal(before.Select(d => d.Trigger), after.Select(d => d.Trigger));
        Assert.Equal(planBefore, await _h.PlanAsync(plan.Id));
        Assert.Equal(2, after.Count);
    }
}
