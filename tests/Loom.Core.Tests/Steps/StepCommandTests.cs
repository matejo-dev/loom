using Loom.Core.Application;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// The user changes a confirmed plan midway: edits or drops a step, marks one done. Every change is kept in the
/// plan's history with its step, and no step is ever removed.
/// </summary>
public sealed class StepCommandTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task A_dropped_step_is_never_due_and_never_asked_about_even_after_its_time()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday), Extracted.OnDate("Book the retro", Thursday));

        var after = await _h.App.DropStepAsync(plan.Steps[0].Id, Ct);
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddDays(1));
        _h.Restart();
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddDays(4));

        Assert.Equal([StepState.Dropped, StepState.Pending], after.Steps.Select(s => s.State));
        Assert.Equal([StepState.Dropped, StepState.Due], (await _h.PlanAsync(plan.Id)).Steps.Select(s => s.State));
        Assert.Empty(await _h.DecisionsAboutAsync(plan.Steps[0].Id));
    }

    [Fact]
    public async Task A_step_waiting_on_a_dropped_step_waits_on_what_the_dropped_step_still_waited_on()
    {
        // As when a step is removed from a candidate: the wait is handed on, not cleared.
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Book the room", Thursday), Extracted.AfterPrevious("Send the invite"));
        var (book, invite) = (plan.Steps[0].Id, plan.Steps[1].Id);
        var thursday = CoreHarness.StartOfDay(Thursday);

        var dropped = await _h.App.DropStepAsync(book, Ct);
        await _h.PollAtAsync(thursday.AddMinutes(-1));

        Assert.Equal(StepState.Pending, dropped.Steps[1].State);
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, invite)).State);
        Assert.Empty(await _h.DecisionsAboutAsync(invite));

        await _h.PollAtAsync(thursday);

        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, invite)).State);
        var decision = Assert.Single(await _h.DecisionsAboutAsync(invite));
        Assert.Equal(thursday, Assert.IsType<TimeTrigger>(decision.Trigger).At);
    }

    [Fact]
    public async Task A_step_waiting_on_a_dropped_step_that_was_due_is_due_at_once()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Book the room", Thursday), Extracted.AfterPrevious("Send the invite"));
        var (book, invite) = (plan.Steps[0].Id, plan.Steps[1].Id);
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday));

        var dropped = await _h.App.DropStepAsync(book, Ct);

        Assert.Equal([StepState.Dropped, StepState.Due], dropped.Steps.Select(s => s.State));
        Assert.Single(await _h.DecisionsAboutAsync(invite));
    }

    [Fact]
    public async Task An_edited_step_shows_its_new_description_and_is_due_at_its_new_time_not_the_old_one()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        var step = plan.Steps[0].Id;
        var later = CoreHarness.StartOfDay(Thursday).AddDays(2);

        var edited = await _h.App.EditStepAsync(step, new StepEdit("Send the minutes to the board", later), Ct);

        Assert.Equal("Send the minutes to the board", edited.Steps[0].Description);
        Assert.Equal([new TimeTrigger(later)], edited.Steps[0].Triggers);
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddHours(1));
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, step)).State);
        await _h.PollAtAsync(later);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step)).State);
    }

    [Fact]
    public async Task A_due_step_can_be_dropped_and_its_decision_is_withdrawn()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        var step = plan.Steps[0].Id;
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday));
        Assert.Single(await _h.DecisionsAboutAsync(step));

        await _h.App.DropStepAsync(step, Ct);

        Assert.Equal(StepState.Dropped, (await _h.StepAsync(plan.Id, step)).State);
        Assert.Empty(await _h.DecisionsAboutAsync(step));
    }

    [Fact]
    public async Task A_step_done_or_dropped_cannot_be_edited_dropped_or_marked_done_again_and_nothing_changes()
    {
        var plan = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"), Extracted.Manual("Book the room"));
        var (done, dropped) = (plan.Steps[0].Id, plan.Steps[1].Id);
        await _h.App.MarkStepDoneAsync(done, Ct);
        await _h.App.DropStepAsync(dropped, Ct);
        var before = await _h.PlanAsync(plan.Id);

        foreach (var step in new[] { done, dropped })
        {
            await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.EditStepAsync(step, new StepEdit("changed"), Ct));
            await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.DropStepAsync(step, Ct));
            await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.MarkStepDoneAsync(step, Ct));
        }

        Assert.Equal(before, await _h.PlanAsync(plan.Id));
    }

    [Fact]
    public async Task Step_commands_refuse_a_step_of_a_candidate_or_one_loom_does_not_hold()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        var step = candidate.Steps[0].Id;

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.EditStepAsync(step, new StepEdit("changed"), Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.DropStepAsync(step, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.MarkStepDoneAsync(StepId.New(), Ct));

        Assert.Equal(candidate, await _h.PlanAsync(candidate.Id));
    }

    [Fact]
    public async Task A_confirmed_plan_is_complete_once_every_step_is_done_or_dropped_and_stays_listed()
    {
        var plan = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"), Extracted.OnDate("Book the room", Thursday));
        Assert.False(plan.Complete);

        await _h.App.MarkStepDoneAsync(plan.Steps[0].Id, Ct);
        Assert.False((await _h.PlanAsync(plan.Id)).Complete);
        await _h.App.DropStepAsync(plan.Steps[1].Id, Ct);

        Assert.True((await _h.PlanAsync(plan.Id)).Complete);
        Assert.True(Assert.Single(await _h.App.ListPlansAsync(Ct)).Complete);
    }

    [Fact]
    public async Task A_candidate_and_a_rejected_plan_are_never_complete_and_a_plan_confirmed_as_already_done_is()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        var rejected = await _h.App.RejectCandidateAsync(
            (await _h.CandidateAsync(Extracted.Manual("Book the room"))).Id, RejectionReason.NotACommitment, null, Ct);
        var alreadyDone = await _h.App.ConfirmCandidateAsync(
            (await _h.CandidateAsync(Extracted.Manual("Send it"))).Id, null, alreadyDone: true, note: null, Ct);

        Assert.False(candidate.Complete);
        Assert.False(rejected.Complete);
        Assert.True(alreadyDone.Complete);
    }

    [Fact]
    public async Task The_history_of_a_plan_lists_each_step_change_with_its_step()
    {
        var plan = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"), Extracted.AfterPrevious("Share it"), Extracted.OnDate("Book the room", Thursday));
        var (write, share, book) = (plan.Steps[0].Id, plan.Steps[1].Id, plan.Steps[2].Id);

        await _h.App.EditStepAsync(book, new StepEdit("Book the big room"), Ct);
        await _h.App.MarkStepDoneAsync(write, Ct);
        await _h.App.DropStepAsync(book, Ct);

        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History;
        Assert.Equal(
            [
                (PlanEventKind.Proposed, (StepId?)null),
                (PlanEventKind.Confirmed, null),
                (PlanEventKind.StepDue, write),
                (PlanEventKind.StepEdited, book),
                (PlanEventKind.StepDone, write),
                (PlanEventKind.StepDue, share),
                (PlanEventKind.StepDropped, book),
            ],
            history.Select(e => (e.Kind, e.Step)));
    }
}
