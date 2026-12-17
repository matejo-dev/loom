using Loom.Core.Application;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>A candidate becomes a plan only when the user confirms it; it can be edited or rejected first.</summary>
public sealed class CandidateLifecycleTests : IDisposable
{
    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task Confirming_without_edits_is_one_command_and_keeps_the_steps_as_proposed()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"), Extracted.AfterPrevious("Share it"));

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);

        Assert.Equal(PlanStatus.Confirmed, plan.Status);
        Assert.False(plan.Edited);
        // The manual step waits on nothing, so confirming makes it due; nothing else changes.
        Assert.Equal([candidate.Steps[0] with { State = StepState.Due }, candidate.Steps[1]], plan.Steps);
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        Assert.Equal([candidate.Id], (await _h.App.ListPlansAsync(Ct)).Select(p => p.Id));
    }

    [Fact]
    public async Task Until_confirmed_no_step_of_a_candidate_becomes_due()
    {
        // A manual step waits on nothing: once confirmed it would be due at once.
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"), Extracted.OnDate("Send it", new DateOnly(2026, 11, 5)));

        _h.Time.Advance(TimeSpan.FromDays(3));
        await _h.App.RunPollAsync(Ct);

        var plan = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(candidate.Id, Ct)).Plan;
        Assert.Equal(PlanStatus.Candidate, plan.Status);
        Assert.All(plan.Steps, s => Assert.Equal(StepState.Pending, s.State));
    }

    [Fact]
    public async Task Editing_changes_the_step_and_leaves_a_candidate_marked_as_edited()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR", references: "PR 1234"));
        var step = candidate.Steps[0].Id;

        var edited = await _h.App.EditCandidateAsync(
            candidate.Id,
            new CandidateEdit([new StepChange(step, Description: "Write the retention ADR", Action: StepAction.CreateWorkItem, References: ["PR 1235"])], []),
            Ct);

        Assert.Equal(PlanStatus.Candidate, edited.Status);
        Assert.True(edited.Edited);
        var changed = Assert.Single(edited.Steps);
        Assert.Equal(("Write the retention ADR", StepAction.CreateWorkItem), (changed.Description, changed.Action));
        Assert.Equal([new StepReference("PR 1235")], changed.References);
    }

    [Fact]
    public async Task Setting_a_due_time_replaces_the_steps_own_triggers_but_keeps_its_wait_on_other_steps()
    {
        var candidate = await _h.CandidateAsync(
            Extracted.Manual("Draft the plan"),
            Extracted.AfterPrevious("Send it"));
        var due = new DateTimeOffset(2026, 11, 9, 14, 0, 0, TimeSpan.FromHours(1));

        var edited = await _h.App.EditCandidateAsync(
            candidate.Id, new CandidateEdit([new StepChange(candidate.Steps[1].Id, DueAt: due)], []), Ct);

        var triggers = edited.Steps[1].Triggers;
        Assert.Equal(2, triggers.Count);
        Assert.Contains(new AfterStepTrigger(candidate.Steps[0].Id), triggers);
        Assert.Contains(new TimeTrigger(due), triggers);
    }

    [Fact]
    public async Task Setting_a_due_time_on_a_conditional_step_replaces_its_conditions()
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions("Review the streams", "the ADR PR is merged"));
        var due = new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.FromHours(1));

        var edited = await _h.App.EditCandidateAsync(
            candidate.Id, new CandidateEdit([new StepChange(candidate.Steps[0].Id, DueAt: due)], []), Ct);

        Assert.Equal([new TimeTrigger(due)], edited.Steps[0].Triggers);
    }

    [Fact]
    public async Task Removing_a_step_in_a_chain_makes_the_next_step_wait_on_the_one_before()
    {
        var candidate = await _h.CandidateAsync(
            Extracted.Manual("Draft"), Extracted.AfterPrevious("Review"), Extracted.AfterPrevious("Publish"));
        var (draft, review, publish) = (candidate.Steps[0].Id, candidate.Steps[1].Id, candidate.Steps[2].Id);

        var edited = await _h.App.EditCandidateAsync(candidate.Id, new CandidateEdit([], [review]), Ct);

        Assert.Equal([draft, publish], edited.Steps.Select(s => s.Id));
        Assert.Equal([new AfterStepTrigger(draft)], edited.Steps[1].Triggers);
    }

    [Fact]
    public async Task Removing_a_step_leaves_the_steps_that_did_not_wait_on_it_as_they_were()
    {
        var candidate = await _h.CandidateAsync(
            Extracted.OnDate("Draft", new DateOnly(2026, 11, 6)), Extracted.AfterPrevious("Review"), Extracted.Manual("Book the room"));

        var edited = await _h.App.EditCandidateAsync(candidate.Id, new CandidateEdit([], [candidate.Steps[1].Id]), Ct);

        Assert.Equal([candidate.Steps[0], candidate.Steps[2]], edited.Steps);
    }

    [Fact]
    public async Task An_edit_that_changes_nothing_leaves_the_candidate_unedited_and_its_history_as_it_was()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));

        var after = await _h.App.EditCandidateAsync(candidate.Id, new CandidateEdit([], []), Ct);

        Assert.False(after.Edited);
        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(candidate.Id, Ct)).History;
        Assert.Equal([PlanEventKind.Proposed], history.Select(e => e.Kind));
    }

    [Fact]
    public async Task Removing_a_step_of_another_plan_is_refused_and_changes_nothing()
    {
        var first = await _h.CandidateAsync(Extracted.Manual("Write the ADR"), Extracted.Manual("Share it"));
        var second = await _h.CandidateAsync(Extracted.Manual("Book the room"));

        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.EditCandidateAsync(first.Id, new CandidateEdit([], [second.Steps[0].Id]), Ct));

        Assert.Equal(2, Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(first.Id, Ct)).Plan.Steps.Count);
    }

    [Fact]
    public async Task A_refused_command_says_what_it_refused()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var analysed = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);
        var candidate = await _h.CandidateAsync(Extracted.Manual("Book the room"), Extracted.Manual("Send the invite"));
        var confirmed = await _h.CandidateAsync(Extracted.Manual("Share it"));
        await _h.App.ConfirmCandidateAsync(confirmed.Id, null, Ct);
        var unknownExcerpt = ExcerptId.New();
        var foreignStep = StepId.New();

        async Task<string> MessageAsync(Func<Task> command) => (await Assert.ThrowsAsync<LoomCommandException>(command)).Message;

        Assert.False(string.IsNullOrWhiteSpace(await MessageAsync(() => _h.App.AddSourceTextAsync("  ", Ct))));
        Assert.Contains(unknownExcerpt.ToString(), await MessageAsync(() => _h.App.RetryExcerptAsync(unknownExcerpt, Ct)), StringComparison.Ordinal);
        Assert.Contains(analysed.Excerpt.ToString(), await MessageAsync(() => _h.App.RetryExcerptAsync(analysed.Excerpt, Ct)), StringComparison.Ordinal);
        Assert.Contains(confirmed.Id.ToString(), await MessageAsync(() => _h.App.RejectCandidateAsync(confirmed.Id, RejectionReason.Other, null, Ct)), StringComparison.Ordinal);
        Assert.Contains(foreignStep.ToString(), await MessageAsync(() =>
            _h.App.EditCandidateAsync(candidate.Id, new CandidateEdit([new StepChange(foreignStep, Description: "x")], []), Ct)), StringComparison.Ordinal);
        Assert.Contains(candidate.Id.ToString(), await MessageAsync(() =>
            _h.App.EditCandidateAsync(candidate.Id, new CandidateEdit([], [.. candidate.Steps.Select(s => s.Id)]), Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Removing_every_step_is_refused_and_changes_nothing()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));

        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.EditCandidateAsync(candidate.Id, new CandidateEdit([], [candidate.Steps[0].Id]), Ct));

        var plan = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(candidate.Id, Ct)).Plan;
        Assert.Single(plan.Steps);
        Assert.False(plan.Edited);
    }

    [Fact]
    public async Task An_edit_naming_a_step_of_another_plan_is_refused_and_changes_nothing()
    {
        var first = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        var second = await _h.CandidateAsync(Extracted.Manual("Book the room"));

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.EditCandidateAsync(
            first.Id, new CandidateEdit([new StepChange(second.Steps[0].Id, Description: "changed")], []), Ct));

        var plan = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(first.Id, Ct)).Plan;
        Assert.Equal("Write the ADR", plan.Steps[0].Description);
    }

    [Fact]
    public async Task Confirming_with_edits_applies_them_and_counts_as_edited()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));

        var plan = await _h.App.ConfirmCandidateAsync(
            candidate.Id, new CandidateEdit([new StepChange(candidate.Steps[0].Id, Description: "Write the retention ADR")], []), Ct);

        Assert.Equal(PlanStatus.Confirmed, plan.Status);
        Assert.True(plan.Edited);
        Assert.Equal("Write the retention ADR", plan.Steps[0].Description);
    }

    [Fact]
    public async Task Confirming_as_already_done_keeps_a_confirmed_plan_with_every_step_done()
    {
        var candidate = await _h.CandidateAsync(
            Extracted.Manual("Write the ADR"),
            Extracted.AfterPrevious("Share it"),
            Extracted.OnConditions("Review the streams", "the ADR PR is merged"));

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, null, alreadyDone: true, note: null, Ct);

        Assert.Equal(PlanStatus.Confirmed, plan.Status);
        Assert.False(plan.Edited);
        Assert.Equal(candidate.Steps.Select(s => s with { State = StepState.Done }), plan.Steps);
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        Assert.Equal(plan.Steps, Assert.Single(await _h.App.ListPlansAsync(Ct)).Steps);
        Assert.Equal(plan.Steps, Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(candidate.Id, Ct)).Plan.Steps);
    }

    [Fact]
    public async Task Confirming_as_already_done_shows_in_the_plans_history_with_its_reason_and_note()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        _h.Time.Advance(TimeSpan.FromHours(3));

        await _h.App.ConfirmCandidateAsync(candidate.Id, null, alreadyDone: true, note: "committed at 09:21", Ct);

        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(candidate.Id, Ct)).History;
        Assert.Equal([PlanEventKind.Proposed, PlanEventKind.Confirmed], history.Select(e => e.Kind));
        Assert.Equal(
            (RejectionReason.AlreadyDone, "committed at 09:21", _h.Time.GetUtcNow()),
            (history[1].Reason, history[1].Note, history[1].At));
    }

    [Fact]
    public async Task A_plain_confirmation_carries_no_reason_even_with_a_note()
    {
        // Only a confirmation as already done carries a reason; a note is kept on any confirmation.
        var withoutNote = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        var withNote = await _h.CandidateAsync(Extracted.Manual("Book the room"));

        await _h.App.ConfirmCandidateAsync(withoutNote.Id, null, Ct);
        await _h.App.ConfirmCandidateAsync(withNote.Id, null, alreadyDone: false, note: "room 3", Ct);

        // A step_due event follows the confirmation of a manual step, so the confirmation is looked up by kind.
        var first = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(withoutNote.Id, Ct)).History.Single(e => e.Kind == PlanEventKind.Confirmed);
        var second = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(withNote.Id, Ct)).History.Single(e => e.Kind == PlanEventKind.Confirmed);
        Assert.Equal((PlanEventKind.Confirmed, null, null), (first.Kind, first.Reason, first.Note));
        Assert.Equal((PlanEventKind.Confirmed, null, "room 3"), (second.Kind, second.Reason, second.Note));
    }

    [Fact]
    public async Task Edits_given_with_an_answer_of_already_done_are_applied_and_every_remaining_step_is_done()
    {
        var candidate = await _h.CandidateAsync(
            Extracted.Manual("Draft"), Extracted.AfterPrevious("Review"), Extracted.AfterPrevious("Publish"));
        var (draft, review, publish) = (candidate.Steps[0].Id, candidate.Steps[1].Id, candidate.Steps[2].Id);

        var plan = await _h.App.ConfirmCandidateAsync(
            candidate.Id,
            new CandidateEdit([new StepChange(draft, Description: "Draft the retention ADR")], [review]),
            alreadyDone: true,
            note: null,
            Ct);

        Assert.True(plan.Edited);
        Assert.Equal([(draft, "Draft the retention ADR"), (publish, "Publish")], plan.Steps.Select(s => (s.Id, s.Description)));
        Assert.Equal([new AfterStepTrigger(draft)], plan.Steps[1].Triggers);
        Assert.All(plan.Steps, s => Assert.Equal(StepState.Done, s.State));
    }

    [Fact]
    public async Task A_rejected_candidate_is_not_shown_and_the_same_text_never_yields_it_again()
    {
        const string text = "I will write the ADR by Friday.";
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var first = await _h.App.AddSourceTextAsync(text, Ct);
        var id = Assert.IsType<PlanId>(first.Candidate);

        var rejected = await _h.App.RejectCandidateAsync(id, RejectionReason.AlreadyDone, "done yesterday", Ct);
        var again = await _h.App.AddSourceTextAsync(text, Ct);

        Assert.Equal(PlanStatus.Rejected, rejected.Status);
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        Assert.True(again.AlreadySeen);
        Assert.Single(_h.Extraction.Requests);
    }

    [Fact]
    public async Task The_same_text_pasted_again_is_not_analysed_again_and_points_to_the_same_candidate()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var first = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        var again = await _h.App.AddSourceTextAsync("I will write the ADR.\r\n", Ct);

        Assert.True(again.AlreadySeen);
        Assert.Equal((first.Excerpt, first.Candidate), (again.Excerpt, again.Candidate));
        Assert.Single(_h.Extraction.Requests);
        Assert.Single(await _h.App.ListCandidatesAsync(Ct));
    }

    [Fact]
    public async Task Only_candidates_can_be_confirmed_edited_or_rejected()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);
        var noChange = new CandidateEdit([], []);

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.ConfirmCandidateAsync(candidate.Id, null, alreadyDone: true, note: null, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.EditCandidateAsync(candidate.Id, noChange, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.RejectCandidateAsync(candidate.Id, RejectionReason.Other, null, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.ConfirmCandidateAsync(PlanId.New(), null, Ct));
    }

    [Fact]
    public async Task An_empty_text_is_refused_without_calling_the_extraction()
    {
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AddSourceTextAsync(" \n\t ", Ct));

        Assert.Empty(_h.Extraction.Requests);
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
    }

    [Fact]
    public async Task A_plans_history_lists_its_transitions_in_order_with_the_rejection_reason()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        await _h.App.EditCandidateAsync(candidate.Id, new CandidateEdit([new StepChange(candidate.Steps[0].Id, Description: "x")], []), Ct);
        _h.Time.Advance(TimeSpan.FromHours(1));
        await _h.App.RejectCandidateAsync(candidate.Id, RejectionReason.Duplicate, "same as the other one", Ct);

        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(candidate.Id, Ct)).History;

        Assert.Equal([PlanEventKind.Proposed, PlanEventKind.Edited, PlanEventKind.Rejected], history.Select(e => e.Kind));
        Assert.Equal((RejectionReason.Duplicate, "same as the other one"), (history[2].Reason, history[2].Note));
        Assert.Equal(_h.Time.GetUtcNow(), history[2].At);
    }
}
