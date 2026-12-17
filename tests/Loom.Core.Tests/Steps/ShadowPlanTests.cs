using Loom.Core.Application;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// Plans confirmed in shadow mode are never evaluated until the user
/// confirms them again. Only the migration marks a plan so, so
/// these tests write the mark straight into the store, as that migration leaves it.
/// </summary>
public sealed class ShadowPlanTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task A_plan_confirmed_in_shadow_mode_is_never_evaluated_its_steps_stay_pending_and_nothing_is_asked()
    {
        var plan = await ShadowPlanAsync(
            Extracted.Manual("Write the ADR"), Extracted.OnDate("Send it", Thursday), Extracted.OnConditions("Review it", "Anna is back"));

        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddDays(3));
        _h.Restart();
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddDays(4));

        var after = await _h.PlanAsync(plan.Id);
        Assert.True(after.ConfirmedInShadowMode);
        Assert.All(after.Steps, s => Assert.Equal(StepState.Pending, s.State));
        Assert.All(after.Steps.SelectMany(s => s.Triggers), t => Assert.Null(t.LatchedAt));
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task A_plan_confirmed_in_shadow_mode_is_listed_with_the_candidates_with_its_mark()
    {
        var plan = await ShadowPlanAsync(Extracted.OnDate("Send it", Thursday));
        var candidate = await _h.CandidateAsync(Extracted.Manual("Book the room"));

        var listed = await _h.App.ListCandidatesAsync(Ct);

        Assert.Equal([plan.Id, candidate.Id], listed.Select(p => p.Id));
        Assert.Equal((PlanStatus.Confirmed, true), (listed[0].Status, listed[0].ConfirmedInShadowMode));
        Assert.False(listed[1].ConfirmedInShadowMode);
    }

    [Fact]
    public async Task Confirming_a_shadow_plan_again_clears_the_mark_and_its_steps_go_live_as_at_any_confirmation()
    {
        var plan = await ShadowPlanAsync(Extracted.Manual("Write the ADR"), Extracted.OnDate("Send it", Thursday));

        var live = await _h.App.ConfirmCandidateAsync(plan.Id, null, Ct);

        Assert.False(live.ConfirmedInShadowMode);
        Assert.Equal([StepState.Due, StepState.Pending], live.Steps.Select(s => s.State));
        Assert.Equal(Loom.Core.Decisions.DecisionDisposition.Deferred, Assert.Single(await _h.DecisionsAboutAsync(live.Steps[0].Id)).Disposition);
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday));
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, live.Steps[1].Id)).State);
    }

    [Fact]
    public async Task A_shadow_plan_is_confirmed_again_with_edits_and_bindings_of_its_conditions()
    {
        var plan = await ShadowPlanAsync(Extracted.OnConditions("Review the streams", "PR 7101 is merged"), Extracted.Manual("Tell Luca"));
        var at = CoreHarness.StartOfDay(Thursday);

        var live = await _h.App.ConfirmCandidateAsync(
            plan.Id,
            new CandidateEdit(
                [new StepChange(plan.Steps[0].Id, Description: "Review the ADR streams")],
                [plan.Steps[1].Id],
                [new ConditionBinding(plan.Steps[0].Id, "PR 7101 is merged", at)]),
            Ct);

        // The plan was confirmed, so a step removed now is dropped, not deleted.
        Assert.Equal([StepState.Pending, StepState.Dropped], live.Steps.Select(s => s.State));
        var step = live.Steps[0];
        Assert.Equal("Review the ADR streams", step.Description);
        Assert.Equal([new TimeTrigger(at) { Condition = "PR 7101 is merged" }], step.Triggers);
        Assert.False(live.ConfirmedInShadowMode);
        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History;
        Assert.Equal(
            [(PlanEventKind.Reconfirmed, (StepId?)null), (PlanEventKind.StepDropped, plan.Steps[1].Id)],
            history.TakeLast(2).Select(e => (e.Kind, e.Step)));
    }

    [Fact]
    public async Task A_shadow_plan_confirmed_again_as_already_done_has_every_step_done_and_asks_nothing()
    {
        var plan = await ShadowPlanAsync(Extracted.Manual("Write the ADR"), Extracted.OnDate("Send it", Thursday));

        var done = await _h.App.ConfirmCandidateAsync(plan.Id, null, alreadyDone: true, note: "done last week", Ct);

        Assert.False(done.ConfirmedInShadowMode);
        Assert.All(done.Steps, s => Assert.Equal(StepState.Done, s.State));
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
    }

    [Fact]
    public async Task Dropping_every_pending_step_of_a_shadow_plan_closes_it_and_it_is_no_longer_listed()
    {
        var plan = await ShadowPlanAsync(Extracted.Manual("Write the ADR"), Extracted.OnDate("Send it", Thursday));

        await _h.App.DropStepAsync(plan.Steps[0].Id, Ct);
        Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        await _h.App.DropStepAsync(plan.Steps[1].Id, Ct);

        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        Assert.True((await _h.PlanAsync(plan.Id)).Complete);
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirming_a_shadow_plan_again_is_recorded_as_a_reconfirmation_and_leaves_the_noise_counts_unchanged(bool alreadyDone)
    {
        var plan = await ShadowPlanAsync(Extracted.Manual("Write the ADR"), Extracted.OnDate("Send it", Thursday));
        var before = (await _h.App.GetStatusAsync(Ct)).Noise;

        await _h.App.ConfirmCandidateAsync(plan.Id, null, alreadyDone, note: null, Ct);

        Assert.Equal(before, (await _h.App.GetStatusAsync(Ct)).Noise);
        var history = (await _h.App.GetPlanAsync(plan.Id, Ct))!.History;
        Assert.Single(history, e => e.Kind == PlanEventKind.Confirmed);
        var again = Assert.Single(history, e => e.Kind == PlanEventKind.Reconfirmed);
        Assert.Equal(alreadyDone ? RejectionReason.AlreadyDone : null, again.Reason);
    }

    // A candidate confirmed the old way and marked as the migration marks it: confirmed,
    // every step pending with no trigger latched, nothing asked.
    private async Task<Plan> ShadowPlanAsync(params Loom.Core.Extraction.ExtractedStep[] steps)
    {
        var candidate = await _h.CandidateAsync(steps);
        var shadow = candidate with { Status = PlanStatus.Confirmed, ConfirmedInShadowMode = true };
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Plans.Update(shadow, new PlanEvent(candidate.Id, _h.Time.GetUtcNow(), PlanEventKind.Confirmed, null, null));
            tx.Commit();
        }

        return shadow;
    }
}
