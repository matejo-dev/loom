using Loom.Core.Answering;
using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Answering;

/// <summary>
/// Answering without waiting: an answer on a card is taken at once and listed among
/// the answered, and "Undo" is a reversal in the daemon. The rows the answer changed are put back as they were, by
/// compare-and-set on the state it left; a row another answer changed since refuses the undo, naming that answer, and
/// nothing changes (no cascade). A merge is undone the same way. Nothing is deleted: the plan's history keeps the answer
/// and its undoing. An answer can be undone until the next digest time.
/// </summary>
public sealed class UndoTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>Thursday at the start of day, 09:00 in the test zone: a digest time.</summary>
    private static DateTimeOffset Nine => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task An_answer_is_taken_at_once_and_listed_among_the_answered_with_what_the_card_was_about_and_the_option_taken()
    {
        var (plan, decision) = await ReminderDueAsync("Send the retention ADR");
        _h.Time.SetUtcNow(Nine.AddMinutes(5));

        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done)], Ct);

        Assert.Equal(StepState.Done, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
        var answered = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        Assert.Equal(
            (AnswerCardKind.Decision, decision.Id.ToString(), "Send the retention ADR", "Done", Nine.AddMinutes(5)),
            (answered.Card, answered.CardId, answered.Title, answered.Taken, answered.At));
    }

    [Fact]
    public async Task The_option_taken_reads_as_its_button_with_a_postponement_s_number_and_unit_and_each_step_s_on_a_card_of_several()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday), Extracted.OnDate("Book the retro", Thursday));
        var other = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca", Thursday));
        await _h.PollAtAsync(Nine);
        var several = Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[0].Id));
        var one = Assert.Single(await _h.DecisionsAboutAsync(other.Steps[0].Id));

        await _h.App.AnswerDecisionAsync(
            several.Id,
            [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done), new StepAnswer(plan.Steps[1].Id, DecisionOptionKind.SnoozeOneHour)],
            Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.AnswerDecisionAsync(
            one.Id, [new StepAnswer(other.Steps[0].Id, DecisionOptionKind.Postpone, Postpone: new Postponement(3, PostponeUnit.Days))], Ct);

        var answered = (await _h.App.GetPanelAsync(Ct)).Answered;
        Assert.Equal(
            [("Chase Luca", "Postpone 3 days"), ("Send the minutes", "Done · In an hour")],
            answered.Select(a => (a.Title, a.Taken)));
    }

    [Fact]
    public async Task Undoing_an_answer_puts_the_step_and_the_decision_back_as_they_were_and_the_history_keeps_both()
    {
        var (plan, decision) = await ReminderDueAsync("Send the retention ADR");
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(flyout), Ct);
        var (stepBefore, decisionBefore) = (await _h.StepAsync(plan.Id, plan.Steps[0].Id), StoredDecision(decision.Id));
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        var answer = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        _h.Time.Advance(TimeSpan.FromMinutes(2));

        var undone = await _h.App.UndoAnswerAsync(answer.Id, Ct);

        Assert.Equal(
            (answer.Id, AnswerCardKind.Decision, decision.Id.ToString(), "done", (DateTimeOffset?)_h.Time.GetUtcNow()),
            (undone.Id, undone.Card, undone.CardId, undone.Option, undone.UndoneAt));
        Assert.Equal(stepBefore, await _h.StepAsync(plan.Id, plan.Steps[0].Id));
        var stored = StoredDecision(decision.Id);
        Assert.Equal(
            (DecisionDisposition.Presented, decisionBefore.PresentedAt, (DateTimeOffset?)null),
            (stored.Disposition, stored.PresentedAt, stored.AnsweredAt));
        Assert.Empty(stored.Answer);
        Assert.Contains(decision.Id, Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions.Select(d => d.Id));
        Assert.Empty((await _h.App.GetPanelAsync(Ct)).Answered);
        var history = (await _h.App.GetPlanAsync(plan.Id, Ct))!.History;
        Assert.Equal([PlanEventKind.StepDone, PlanEventKind.AnswerUndone], history.TakeLast(2).Select(e => e.Kind));
    }

    [Fact]
    public async Task Undoing_a_candidate_confirmed_from_its_card_makes_it_a_candidate_again_and_withdraws_the_decision_its_confirmation_opened()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        await _h.App.AnswerCandidateAsync(candidate.Id, CandidateOptionKind.Confirm, Ct);
        var opened = Assert.Single(await _h.DecisionsAboutAsync(candidate.Steps[0].Id));
        var answer = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        Assert.Equal((AnswerCardKind.Candidate, candidate.Id.ToString(), "Write the ADR", "Confirm"), (answer.Card, answer.CardId, answer.Title, answer.Taken));

        await _h.App.UndoAnswerAsync(answer.Id, Ct);

        Assert.Equal(candidate, await _h.PlanAsync(candidate.Id));
        Assert.Contains(candidate.Id, (await _h.App.ListCandidatesAsync(Ct)).Select(p => p.Id));
        var withdrawn = StoredDecision(opened.Id);
        Assert.Equal((DecisionDisposition.Withdrawn, (DateTimeOffset?)_h.Time.GetUtcNow()), (withdrawn.Disposition, withdrawn.WithdrawnAt));
        Assert.Empty(await _h.DecisionsAboutAsync(candidate.Steps[0].Id));
        var history = (await _h.App.GetPlanAsync(candidate.Id, Ct))!.History;
        // Confirming a step due at once also writes StepDue, and the history is never cut back.
        Assert.Equal([PlanEventKind.Confirmed, PlanEventKind.StepDue, PlanEventKind.AnswerUndone], history.Where(e => e.Kind != PlanEventKind.Proposed).Select(e => e.Kind));
    }

    [Fact]
    public async Task Undoing_a_merge_takes_the_copied_steps_off_the_plan_that_stayed_and_makes_the_merged_plans_candidates_again()
    {
        var first = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var second = await _h.CandidateAsync(Extracted.OnDate("Send it to Anna", Thursday), Extracted.AfterPrevious("Ask Anna to review it"));
        await _h.App.MergeCandidatesAsync([second.Id, first.Id], Ct);
        var answer = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        Assert.Equal((AnswerCardKind.Merge, first.Id.ToString(), "Write the ADR", "Merged"), (answer.Card, answer.CardId, answer.Title, answer.Taken));

        var undone = await _h.App.UndoAnswerAsync(answer.Id, Ct);

        Assert.Equal("merge", undone.Option);
        Assert.Equal(first, await _h.PlanAsync(first.Id));
        Assert.Equal(second, await _h.PlanAsync(second.Id));
        Assert.Equal([first.Id, second.Id], (await _h.App.ListCandidatesAsync(Ct)).Select(p => p.Id));
        foreach (var id in new[] { first.Id, second.Id })
        {
            Assert.Equal(PlanEventKind.AnswerUndone, (await _h.App.GetPlanAsync(id, Ct))!.History[^1].Kind);
        }
    }

    [Fact]
    public async Task An_undo_another_answer_built_on_is_refused_naming_that_answer_and_changes_nothing_until_that_one_is_undone()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        await _h.App.AnswerCandidateAsync(candidate.Id, CandidateOptionKind.Confirm, Ct);
        var opened = Assert.Single(await _h.DecisionsAboutAsync(candidate.Steps[0].Id));
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.AnswerDecisionAsync(opened.Id, [new StepAnswer(candidate.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        var answered = (await _h.App.GetPanelAsync(Ct)).Answered;
        Assert.Equal([AnswerCardKind.Decision, AnswerCardKind.Candidate], answered.Select(a => a.Card));
        var (later, confirmed) = (answered[0], answered[1]);
        var before = await _h.PlanAsync(candidate.Id);

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.UndoAnswerAsync(confirmed.Id, Ct));

        Assert.Contains("\"Write the ADR\"", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Done", refused.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, await _h.PlanAsync(candidate.Id));
        Assert.Equal(DecisionDisposition.Answered, StoredDecision(opened.Id).Disposition);
        Assert.Equal(2, (await _h.App.GetPanelAsync(Ct)).Answered.Count);

        await _h.App.UndoAnswerAsync(later.Id, Ct);
        await _h.App.UndoAnswerAsync(confirmed.Id, Ct);

        Assert.Equal(candidate, await _h.PlanAsync(candidate.Id));
        Assert.Equal(DecisionDisposition.Withdrawn, StoredDecision(opened.Id).Disposition);
    }

    [Fact]
    public async Task An_undo_is_refused_when_something_other_than_an_answer_changed_its_rows_since()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday), Extracted.OnDate("Book the retro", Thursday));
        await _h.PollAtAsync(Nine);
        var decision = Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[0].Id));
        await _h.App.AnswerDecisionAsync(
            decision.Id,
            [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done), new StepAnswer(plan.Steps[1].Id, DecisionOptionKind.SnoozeOneHour)],
            Ct);
        var answer = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        await _h.App.EditStepAsync(plan.Steps[1].Id, new StepEdit("Book the retro room"), Ct);
        var before = await _h.PlanAsync(plan.Id);

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.UndoAnswerAsync(answer.Id, Ct));

        Assert.Contains("changed since", refused.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, await _h.PlanAsync(plan.Id));
    }

    [Fact]
    public async Task An_answer_can_be_undone_until_the_next_digest_time_when_it_leaves_the_answered()
    {
        var (plan, decision) = await ReminderDueAsync("Send the retention ADR");
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        var answer = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);

        // The default digest times are the start of day and 14:00.
        var afternoon = new DateTimeOffset(Thursday.ToDateTime(new TimeOnly(14, 0)), CoreHarness.Zone.BaseUtcOffset);
        _h.Time.SetUtcNow(afternoon.AddMinutes(-1));
        Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        _h.Time.SetUtcNow(afternoon);

        Assert.Empty((await _h.App.GetPanelAsync(Ct)).Answered);
        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.UndoAnswerAsync(answer.Id, Ct));
        Assert.Contains("digest", refused.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(StepState.Done, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Fact]
    public async Task An_answer_is_undone_once_and_an_unknown_answer_is_refused()
    {
        var (plan, decision) = await ReminderDueAsync("Send the retention ADR");
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Drop)], Ct);
        var answer = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        await _h.App.UndoAnswerAsync(answer.Id, Ct);
        var after = await _h.PlanAsync(plan.Id);

        var again = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.UndoAnswerAsync(answer.Id, Ct));
        var unknown = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.UndoAnswerAsync(AnswerId.New(), Ct));

        Assert.Contains("already undone", again.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", again.Message, StringComparison.Ordinal);
        Assert.Contains("no answer", unknown.Message, StringComparison.Ordinal);
        Assert.Equal(after, await _h.PlanAsync(plan.Id));
        Assert.Equal(StepState.Due, after.Steps[0].State);
    }

    [Fact]
    public async Task Another_owner_cannot_undo_an_answer_nor_see_it_among_the_answered()
    {
        var (plan, decision) = await ReminderDueAsync("Send the retention ADR");
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        var answer = Assert.Single((await _h.App.GetPanelAsync(Ct)).Answered);
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(_h.Store, _h.Extraction, _h.Time), CoreHarness.Settings);

        Assert.Empty((await anna.GetPanelAsync(Ct)).Answered);
        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => anna.UndoAnswerAsync(answer.Id, Ct));

        Assert.Contains("no answer", refused.Message, StringComparison.Ordinal);
        Assert.Equal(StepState.Done, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Fact]
    public async Task A_step_of_your_list_answered_done_is_an_answer_and_its_undo_puts_it_back_on_the_list()
    {
        var captured = await _h.App.CaptureAsync("Comprare il latte", null, noReminder: true, Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));

        await _h.App.AnswerStepAsync(captured.Step, DecisionOptionKind.Done, Ct);

        var panel = await _h.App.GetPanelAsync(Ct);
        Assert.Empty(panel.List);
        var answer = Assert.Single(panel.Answered);
        Assert.Equal(
            (AnswerCardKind.Step, captured.Step.ToString(), "Comprare il latte", "Done", _h.Time.GetUtcNow()),
            (answer.Card, answer.CardId, answer.Title, answer.Taken, answer.At));

        var undone = await _h.App.UndoAnswerAsync(answer.Id, Ct);

        Assert.Equal((AnswerCardKind.Step, "done"), (undone.Card, undone.Option));
        Assert.Equal(captured.Step, Assert.Single((await _h.App.GetPanelAsync(Ct)).List).Id);
        Assert.Equal(StepState.Pending, (await _h.StepAsync(captured.Plan.Id, captured.Step)).State);
        var history = (await _h.App.GetPlanAsync(captured.Plan.Id, Ct))!.History;
        Assert.Equal([PlanEventKind.StepDone, PlanEventKind.AnswerUndone], history.TakeLast(2).Select(e => e.Kind));
    }

    [Fact]
    public async Task A_step_of_your_list_dropped_can_be_undone_until_the_next_digest_time_and_only_done_or_drop_answer_it()
    {
        var captured = await _h.App.CaptureAsync("Comprare il latte", null, noReminder: true, Ct);
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AnswerStepAsync(captured.Step, DecisionOptionKind.SnoozeOneHour, Ct));
        await _h.App.AnswerStepAsync(captured.Step, DecisionOptionKind.Drop, Ct);
        var answer = Assert.Single(await _h.App.ListAnswersAsync(Ct));
        Assert.Equal((AnswerCardKind.Step, "Drop"), (answer.Card, answer.Taken));

        // Wednesday 14:00 in the test zone, the day's second digest time.
        _h.Time.SetUtcNow(new DateTimeOffset(Thursday.AddDays(-1).ToDateTime(new TimeOnly(14, 0)), CoreHarness.Zone.BaseUtcOffset));

        Assert.Empty(await _h.App.ListAnswersAsync(Ct));
        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.UndoAnswerAsync(answer.Id, Ct));
        Assert.Contains("digest", refused.Message, StringComparison.Ordinal);
        Assert.Equal(StepState.Dropped, (await _h.StepAsync(captured.Plan.Id, captured.Step)).State);
    }

    [Fact]
    public async Task The_answers_listed_are_the_panels_answered_section_newest_first_without_the_undone_ones()
    {
        var (plan, decision) = await ReminderDueAsync("Send the retention ADR");
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.AnswerCandidateAsync(candidate.Id, CandidateOptionKind.NotACommitment, Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var captured = await _h.App.CaptureAsync("Comprare il latte", null, noReminder: true, Ct);
        await _h.App.AnswerStepAsync(captured.Step, DecisionOptionKind.Done, Ct);
        var all = await _h.App.ListAnswersAsync(Ct);
        Assert.Equal([AnswerCardKind.Step, AnswerCardKind.Candidate, AnswerCardKind.Decision], all.Select(a => a.Card));

        await _h.App.UndoAnswerAsync(all[1].Id, Ct);

        var listed = await _h.App.ListAnswersAsync(Ct);
        Assert.Equal([all[0], all[2]], listed);
        Assert.Equal(listed, (await _h.App.GetPanelAsync(Ct)).Answered);
    }

    // A reminder due Thursday at the start of day, confirmed, and its decision opened by the poll then.
    private async Task<(Plan Plan, Decision Decision)> ReminderDueAsync(string description)
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate(description, Thursday));
        await _h.PollAtAsync(Nine);
        return (plan, Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[0].Id)));
    }

    // A decision as the store holds it, whatever its disposition: the reads of the application list only live ones.
    private Decision StoredDecision(DecisionId id)
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        return tx.Decisions.Get(id)!;
    }
}
