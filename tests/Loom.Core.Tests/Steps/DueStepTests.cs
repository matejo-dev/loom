using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// A step of a confirmed plan becomes due when all its triggers hold: a time at the first poll at or
/// after it, an earlier step when it is marked done, an "I will tell you" condition when the user says it
/// happened.
/// </summary>
public sealed class DueStepTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task A_step_due_on_a_date_becomes_due_at_the_first_poll_at_or_after_its_time_and_not_before()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        var step = plan.Steps[0].Id;
        var due = CoreHarness.StartOfDay(Thursday);

        await _h.PollAtAsync(due.AddMinutes(-1));
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, step)).State);
        Assert.Empty(await _h.DecisionsAboutAsync(step));

        await _h.PollAtAsync(due);

        var after = await _h.StepAsync(plan.Id, step);
        Assert.Equal(StepState.Due, after.State);
        Assert.Null(after.Late);
        Assert.Equal(due, Assert.IsType<TimeTrigger>(Assert.Single(after.Triggers)).LatchedAt);
        var decision = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal((DecisionKind.StepsDue, DecisionDisposition.Open, due), (decision.Kind, decision.Disposition, decision.OpenedAt));
        Assert.Equal(due, Assert.IsType<TimeTrigger>(decision.Trigger).At);
        Assert.Equal([step], decision.Steps);
    }

    [Theory]
    [InlineData(15, false)]
    [InlineData(16, true)]
    public async Task A_step_is_late_only_when_the_poll_that_makes_it_due_starts_more_than_one_poll_interval_after_its_time(int minutesAfter, bool late)
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        var due = CoreHarness.StartOfDay(Thursday);

        await _h.PollAtAsync(due.AddMinutes(minutesAfter));

        var step = Assert.Single((await _h.PlanAsync(plan.Id)).Steps);
        Assert.Equal(StepState.Due, step.State);
        Assert.Equal(late ? due : null, step.Late);
    }

    [Fact]
    public async Task A_step_whose_time_passed_while_loom_was_stopped_becomes_due_late_at_the_first_poll_after_start_with_its_original_time()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        await _h.PollAtAsync(_h.Time.GetUtcNow());

        _h.Restart();
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddDays(2).AddHours(3));

        var step = Assert.Single((await _h.PlanAsync(plan.Id)).Steps);
        Assert.Equal(StepState.Due, step.State);
        Assert.Equal(CoreHarness.StartOfDay(Thursday), step.Late);
        Assert.Single(await _h.DecisionsAboutAsync(step.Id));
    }

    [Fact]
    public async Task Marking_a_step_done_makes_the_step_waiting_on_it_due_in_the_same_command()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Draft the ADR", Thursday), Extracted.AfterPrevious("Ask Anna to review it"));
        var (draft, review) = (plan.Steps[0].Id, plan.Steps[1].Id);
        var now = _h.Time.GetUtcNow();

        var after = await _h.App.MarkStepDoneAsync(draft, Ct);

        Assert.Equal([StepState.Done, StepState.Due], after.Steps.Select(s => s.State));
        Assert.Equal(now, Assert.IsType<AfterStepTrigger>(Assert.Single(after.Steps[1].Triggers)).LatchedAt);
        var decision = Assert.Single(await _h.DecisionsAboutAsync(review));
        Assert.Equal(new AfterStepTrigger(draft), decision.Trigger! with { LatchedAt = null });
        Assert.Equal(DecisionDisposition.Open, decision.Disposition);
        Assert.Equal(after.Steps, (await _h.PlanAsync(plan.Id)).Steps);
    }

    [Fact]
    public async Task Answering_done_on_the_decision_of_a_due_step_makes_the_step_waiting_on_it_due()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Draft the ADR", Thursday), Extracted.AfterPrevious("Ask Anna to review it"));
        var (draft, review) = (plan.Steps[0].Id, plan.Steps[1].Id);
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday));
        var decision = Assert.Single(await _h.DecisionsAboutAsync(draft));

        var answered = await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(draft, DecisionOptionKind.Done)], Ct);

        Assert.Equal(DecisionDisposition.Answered, answered.Disposition);
        Assert.Equal([new StepAnswer(draft, DecisionOptionKind.Done)], answered.Answer);
        Assert.Equal([StepState.Done, StepState.Due], (await _h.PlanAsync(plan.Id)).Steps.Select(s => s.State));
        Assert.Empty(await _h.DecisionsAboutAsync(draft));
        Assert.Single(await _h.DecisionsAboutAsync(review));
    }

    [Fact]
    public async Task A_pending_step_can_be_marked_done_before_its_time_and_is_never_asked_about()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Draft the ADR", Thursday), Extracted.AfterPrevious("Ask Anna to review it"));
        var draft = plan.Steps[0].Id;

        await _h.App.MarkStepDoneAsync(draft, Ct);
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddHours(1));

        Assert.Equal([StepState.Done, StepState.Due], (await _h.PlanAsync(plan.Id)).Steps.Select(s => s.State));
        Assert.Empty(await _h.DecisionsAboutAsync(draft));
    }

    [Fact]
    public async Task A_condition_left_unbound_waits_on_the_user_with_its_text_whatever_it_names_and_the_step_is_due_when_the_user_says_it_happened()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnConditions("Review the ADR streams", "PR 7101 is merged"));
        var step = plan.Steps[0].Id;

        await _h.PollAtAsync(_h.Time.GetUtcNow().AddDays(5));

        var waiting = await _h.StepAsync(plan.Id, step);
        Assert.Equal(StepState.Pending, waiting.State);
        Assert.Equal([new UserAssertedTrigger("PR 7101 is merged")], waiting.Triggers);
        var question = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal(DecisionKind.ConditionHappened, question.Kind);
        Assert.Equal(new UserAssertedTrigger("PR 7101 is merged"), question.Trigger);
        Assert.Equal([new DecisionOption(step, DecisionOptionKind.ItHappened)], question.Options);

        await _h.App.AnswerDecisionAsync(question.Id, [new StepAnswer(step, DecisionOptionKind.ItHappened)], Ct);

        var due = await _h.StepAsync(plan.Id, step);
        Assert.Equal(StepState.Due, due.State);
        Assert.Equal(_h.Time.GetUtcNow(), Assert.Single(due.Triggers).LatchedAt);
        var decision = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal(DecisionKind.StepsDue, decision.Kind);
        Assert.Equal("PR 7101 is merged", Assert.IsType<UserAssertedTrigger>(decision.Trigger).Text);
    }

    [Fact]
    public async Task A_condition_bound_to_a_time_at_confirmation_keeps_its_text_asks_nothing_and_the_step_is_due_at_that_time()
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions("Review the ADR streams", "after the board meeting"));
        var step = candidate.Steps[0].Id;
        var at = new DateTimeOffset(2026, 11, 6, 15, 0, 0, TimeSpan.FromHours(1));

        var plan = await _h.App.ConfirmCandidateAsync(
            candidate.Id, new CandidateEdit([], [], [new ConditionBinding(step, "after the board meeting", at)]), Ct);

        Assert.Equal([new TimeTrigger(at) { Condition = "after the board meeting" }], plan.Steps[0].Triggers);
        Assert.Empty(await _h.DecisionsAboutAsync(step));
        await _h.PollAtAsync(at.AddMinutes(-1));
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, step)).State);
        await _h.PollAtAsync(at);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step)).State);
    }

    [Fact]
    public async Task Binding_a_confirmed_condition_to_a_time_withdraws_its_question_and_binding_it_back_asks_it_again()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnConditions("Review the ADR streams", "after the board meeting"));
        var step = plan.Steps[0].Id;
        var at = new DateTimeOffset(2026, 11, 6, 15, 0, 0, TimeSpan.FromHours(1));
        Assert.Single(await _h.DecisionsAboutAsync(step));

        var bound = await _h.App.BindConditionAsync(new ConditionBinding(step, "after the board meeting", at), Ct);

        Assert.Equal([new TimeTrigger(at) { Condition = "after the board meeting" }], bound.Steps[0].Triggers);
        Assert.Empty(await _h.DecisionsAboutAsync(step));

        var back = await _h.App.BindConditionAsync(new ConditionBinding(step, "after the board meeting"), Ct);

        Assert.Equal([new UserAssertedTrigger("after the board meeting")], back.Steps[0].Triggers);
        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(await _h.DecisionsAboutAsync(step)).Kind);
        Assert.Equal(
            [PlanEventKind.ConditionBound, PlanEventKind.ConditionBound],
            Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History.Where(e => e.Step == step).Select(e => e.Kind));
    }

    [Fact]
    public async Task Binding_a_condition_the_step_does_not_have_or_one_that_already_held_is_refused_and_changes_nothing()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnConditions("Review the ADR streams", "Anna is back", "the ADR PR is open"));
        var step = plan.Steps[0].Id;
        var question = (await _h.DecisionsAboutAsync(step)).Single(d => d.Trigger is UserAssertedTrigger { Text: "Anna is back" });
        await _h.App.AnswerDecisionAsync(question.Id, [new StepAnswer(step, DecisionOptionKind.ItHappened)], Ct);
        var before = await _h.PlanAsync(plan.Id);
        var at = _h.Time.GetUtcNow().AddDays(1);

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.BindConditionAsync(new ConditionBinding(step, "Luca is back", at), Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.BindConditionAsync(new ConditionBinding(step, "Anna is back", at), Ct));

        Assert.Equal(before, await _h.PlanAsync(plan.Id));
    }

    [Fact]
    public async Task A_step_with_two_conditions_is_due_only_once_the_user_said_both_happened()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnConditions("Review the ADR streams", "Anna is back", "the ADR PR is open"));
        var step = plan.Steps[0].Id;
        var questions = await _h.DecisionsAboutAsync(step);
        Assert.Equal(2, questions.Count);

        await _h.App.AnswerDecisionAsync(questions[0].Id, [new StepAnswer(step, DecisionOptionKind.ItHappened)], Ct);
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, step)).State);

        await _h.App.AnswerDecisionAsync(questions[1].Id, [new StepAnswer(step, DecisionOptionKind.ItHappened)], Ct);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step)).State);
    }
    // ---- One card per plan and what the firing trigger waits on ----

    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference Views = Resolved.Pr(1302, "Rebuild the ledger views").Resolved!;

    // Two steps of one plan, each waiting on a condition, bound at confirmation to the PRs named, in the words given.
    private static async Task<Plan> BoundAsync(CoreHarness h, (string Condition, string Pr) first, (string Condition, string Pr) second)
    {
        var candidate = await h.CandidateAsync(
            new ExtractedStep(ExtractedAction.Remind, ExtractedTrigger.Condition, [first.Condition], [], null, "Drop LEDGER_OLD"),
            new ExtractedStep(ExtractedAction.Remind, ExtractedTrigger.Condition, [second.Condition], [], null, "Tell Anna the ledger moved"));
        return await h.App.ConfirmCandidateAsync(
            candidate.Id,
            new CandidateEdit([], [], [
                new ConditionBinding(candidate.Steps[0].Id, first.Condition, null, first.Pr, null, null),
                new ConditionBinding(candidate.Steps[1].Id, second.Condition, null, second.Pr, null, null),
            ]),
            Ct);
    }

    [Fact]
    public async Task Two_steps_of_one_plan_bound_to_one_pr_in_different_words_due_on_its_merge_make_one_card_titled_by_the_pr()
    {
        var tracker = new FakeWorkTracker();
        tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        using var h = new CoreHarness(workTracker: tracker);
        var plan = await BoundAsync(h, ("the ledger migration is merged", "PR 1301"), ("PR 1301 is in", "PR 1301"));
        Assert.Equal(
            ["the ledger migration is merged", "PR 1301 is in"],
            plan.Steps.Select(s => Assert.IsType<PullRequestTrigger>(Assert.Single(s.Triggers)).Condition));
        var t0 = h.Time.GetUtcNow();
        await h.PollAtAsync(t0.AddMinutes(15));

        tracker.Completes(Ledger);
        await h.PollAtAsync(t0.AddMinutes(30));

        Assert.All((await h.PlanAsync(plan.Id)).Steps, s => Assert.Equal(StepState.Due, s.State));
        var card = Assert.Single(await h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.StepsDue);
        Assert.Equal(plan.Steps.Select(s => s.Id), card.Steps);
        Assert.Equal(Ledger, Assert.IsType<PullRequestTrigger>(card.Trigger).Reference);
    }

    [Fact]
    public async Task Steps_of_one_plan_on_two_prs_merged_at_the_same_poll_make_two_cards()
    {
        var tracker = new FakeWorkTracker();
        tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        tracker.Claims("PR 1302", "pr 1302").Finds("pr 1302", Views);
        using var h = new CoreHarness(workTracker: tracker);
        var plan = await BoundAsync(h, ("the ledger migration is merged", "PR 1301"), ("the views are rebuilt", "PR 1302"));
        var t0 = h.Time.GetUtcNow();
        await h.PollAtAsync(t0.AddMinutes(15));

        tracker.Completes(Ledger).Completes(Views);
        await h.PollAtAsync(t0.AddMinutes(30));

        var cards = (await h.App.ListDecisionsAsync(Ct))
            .Where(d => d.Kind == DecisionKind.StepsDue)
            .ToDictionary(d => Assert.Single(d.Steps), d => Assert.IsType<PullRequestTrigger>(d.Trigger).Reference);
        Assert.Equal(2, cards.Count);
        Assert.Equal(Ledger, cards[plan.Steps[0].Id]);
        Assert.Equal(Views, cards[plan.Steps[1].Id]);
    }

}
