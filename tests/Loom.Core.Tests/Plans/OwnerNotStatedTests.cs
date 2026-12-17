using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Plans;

/// <summary>
/// A step whose owner the source does not state (case P23). The
/// extraction marks it; the candidate keeps it as a step marked "owner not stated", neither the user's nor dropped. At
/// confirmation the user answers "yours, someone else's (who?), or nobody's?": mine keeps it as a step, someone else's
/// moves it to the plan's context with the name, nobody's drops it visibly. Confirmed unanswered, the step stays pending,
/// is never evaluated, and its question waits in the digest until answered: it never becomes the user's by default.
/// </summary>
public sealed class OwnerNotStatedTests : IDisposable
{
    private const string Runbook = "Update the runbook for the new queue";
    private const string Rollback = "Try the rollback script on staging";
    private const string Notes = "Send the release notes to Marco";

    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateOnly Friday = new(2026, 11, 6);

    private static readonly DecisionOptionKind[] OwnerOptions = [DecisionOptionKind.Mine, DecisionOptionKind.SomeoneElse, DecisionOptionKind.Nobody];

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    // The extraction's answer for something to do whose owner the source does not state.
    private static ExtractedStep Unowned(ExtractedStep step) => step with { OwnerStated = false };

    private static CandidateEdit Owners(params StepAnswer[] answers) => new([], [], Owners: answers);

    // ---- The candidate ----

    [Fact]
    public async Task A_step_whose_owner_the_source_does_not_state_is_kept_in_the_candidate_marked_owner_not_stated_and_the_users_own_step_is_not()
    {
        var candidate = await _h.CandidateAsync(
            Unowned(Extracted.OnDate(Runbook, Friday, ExtractedAction.WriteDocument)),
            Extracted.OnDate(Notes, Thursday, ExtractedAction.SendMessage));

        Assert.Equal([(Runbook, true), (Notes, false)], candidate.Steps.Select(s => (s.Description, s.OwnerNotStated)));
        Assert.All(candidate.Steps, s => Assert.Equal(StepState.Pending, s.State));
        Assert.Empty(candidate.CommitmentsByOthers);
    }

    // ---- Answered at confirmation ----

    [Fact]
    public async Task Mine_at_confirmation_keeps_the_step_as_the_users_own_and_it_goes_live_like_any_step()
    {
        var candidate = await _h.CandidateAsync(Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)));
        var step = candidate.Steps[0].Id;
        Assert.True(candidate.Steps[0].OwnerNotStated);

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, Owners(new StepAnswer(step, DecisionOptionKind.Mine)), Ct);

        var kept = Assert.Single(plan.Steps);
        Assert.Equal((Runbook, false, StepState.Due), (kept.Description, kept.OwnerNotStated, kept.State));
        Assert.Equal(DecisionKind.StepsDue, Assert.Single(await _h.DecisionsAboutAsync(step)).Kind);
        Assert.False(plan.Edited, "answering whose a step is belongs to confirming, like a binding; it corrects nothing");
    }

    [Fact]
    public async Task Someone_elses_at_confirmation_moves_the_step_to_the_plans_context_with_the_name_given_and_a_step_waiting_on_it_waits_on_what_it_waited_on()
    {
        var candidate = await _h.CandidateAsync(
            Unowned(Extracted.OnDate(Runbook, Friday, ExtractedAction.WriteDocument)),
            Extracted.AfterPrevious(Notes, ExtractedAction.SendMessage));
        var (runbook, notes) = (candidate.Steps[0].Id, candidate.Steps[1].Id);
        Assert.True(candidate.Steps[0].OwnerNotStated);

        var plan = await _h.App.ConfirmCandidateAsync(
            candidate.Id, Owners(new StepAnswer(runbook, DecisionOptionKind.SomeoneElse, "Luca Moretti")), Ct);

        var left = Assert.Single(plan.Steps);
        Assert.Equal(notes, left.Id);
        Assert.Equal([new TimeTrigger(CoreHarness.StartOfDay(Friday))], left.Triggers);
        Assert.Equal([new CommitmentByOther("Luca Moretti", Runbook)], plan.CommitmentsByOthers);
        Assert.Empty(await _h.DecisionsAboutAsync(runbook));
        Assert.False(plan.Edited);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Someone_elses_with_no_name_is_refused_at_confirmation_and_nothing_is_changed(string? person)
    {
        var candidate = await _h.CandidateAsync(Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)));
        var step = candidate.Steps[0].Id;

        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.ConfirmCandidateAsync(candidate.Id, Owners(new StepAnswer(step, DecisionOptionKind.SomeoneElse, person)), Ct));

        var after = await _h.PlanAsync(candidate.Id);
        Assert.Equal(PlanStatus.Candidate, after.Status);
        Assert.Equal(candidate.Steps, after.Steps);
        Assert.Empty(after.CommitmentsByOthers);
    }

    [Fact]
    public async Task Nobodys_at_confirmation_drops_the_step_visibly_it_stays_in_the_plan_dropped_with_its_drop_in_the_history()
    {
        var candidate = await _h.CandidateAsync(
            Unowned(Extracted.Manual(Rollback, ExtractedAction.Investigate)),
            Extracted.OnDate(Notes, Thursday, ExtractedAction.SendMessage));
        var rollback = candidate.Steps[0].Id;
        Assert.True(candidate.Steps[0].OwnerNotStated);

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, Owners(new StepAnswer(rollback, DecisionOptionKind.Nobody)), Ct);

        Assert.Equal([(Rollback, StepState.Dropped), (Notes, StepState.Pending)], plan.Steps.Select(s => (s.Description, s.State)));
        Assert.Empty(plan.CommitmentsByOthers);
        Assert.Empty(await _h.DecisionsAboutAsync(rollback));
        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History;
        Assert.Contains(history, e => e.Kind == PlanEventKind.StepDropped && e.Step == rollback);
        Assert.False(plan.Edited);
    }

    [Fact]
    public async Task An_owner_answer_for_a_step_whose_owner_is_stated_is_refused_and_nothing_is_changed()
    {
        var candidate = await _h.CandidateAsync(
            Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)),
            Extracted.Manual(Notes, ExtractedAction.SendMessage));
        var notes = candidate.Steps[1].Id;
        Assert.True(candidate.Steps[0].OwnerNotStated);

        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.ConfirmCandidateAsync(candidate.Id, Owners(new StepAnswer(notes, DecisionOptionKind.Nobody)), Ct));

        Assert.Equal(PlanStatus.Candidate, (await _h.PlanAsync(candidate.Id)).Status);
    }

    [Theory]
    [InlineData(DecisionOptionKind.Done)]
    [InlineData(DecisionOptionKind.Drop)]
    [InlineData(DecisionOptionKind.Yes)]
    [InlineData(DecisionOptionKind.ItHappened)]
    public async Task An_owner_answer_that_is_not_mine_someone_elses_or_nobodys_is_refused_and_nothing_is_changed(DecisionOptionKind option)
    {
        var candidate = await _h.CandidateAsync(Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)));
        Assert.True(candidate.Steps[0].OwnerNotStated);

        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.ConfirmCandidateAsync(candidate.Id, Owners(new StepAnswer(candidate.Steps[0].Id, option)), Ct));

        Assert.Equal(PlanStatus.Candidate, (await _h.PlanAsync(candidate.Id)).Status);
    }

    // ---- Confirmed unanswered ----

    [Fact]
    public async Task Confirmed_unanswered_the_step_stays_pending_owner_not_stated_and_its_question_is_deferred_to_the_next_digest_never_a_flyout()
    {
        var candidate = await _h.CandidateAsync(
            Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)),
            Extracted.Manual(Notes, ExtractedAction.SendMessage));
        Assert.True(candidate.Steps[0].OwnerNotStated);

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);

        // A step with no trigger is due at confirmation; one whose owner is not stated is not, since it is not the user's.
        var (unowned, own) = (plan.Steps[0], plan.Steps[1]);
        Assert.Equal((StepState.Pending, true), (unowned.State, unowned.OwnerNotStated));
        Assert.Equal(StepState.Due, own.State);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(unowned.Id));
        Assert.Equal((DecisionKind.OwnerNotStated, DecisionDisposition.Deferred), (asked.Kind, asked.Disposition));
        Assert.Equal([unowned.Id], asked.Steps);
        Assert.Equal(OwnerOptions, asked.Options.Select(o => o.Kind));
        Assert.Null(await _h.FlyoutAsync());

        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        var shown = Assert.Single(digest.Decisions, d => d.Id == asked.Id);
        Assert.Equal($"Yours, someone else's or nobody's? {Runbook}", shown.Title);

        // Where it came from is one line under the title, and nothing is left for "Details".
        Assert.False(string.IsNullOrWhiteSpace(shown.SourceLine));
        Assert.Null(shown.DeepDive);
        var options = Assert.Single(shown.Steps).Options;
        Assert.Equal(["Mine", "Someone else's", "Nobody's"], options.Select(o => o.Label));
    }

    [Fact]
    public async Task Confirmed_unanswered_a_step_is_never_the_users_by_default_its_date_passing_makes_it_not_due_and_its_condition_is_not_asked_about()
    {
        var plan = await _h.ConfirmedAsync(
            Unowned(Extracted.OnDate(Runbook, Thursday, ExtractedAction.WriteDocument)),
            Unowned(Extracted.OnConditions(Rollback, "the deploy is on staging")));
        Assert.All(plan.Steps, s => Assert.True(s.OwnerNotStated));

        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday));
        await _h.PollAtAsync(CoreHarness.StartOfDay(Friday));

        var after = await _h.PlanAsync(plan.Id);
        Assert.All(after.Steps, s => Assert.Equal((StepState.Pending, true), (s.State, s.OwnerNotStated)));
        var decisions = await _h.App.ListDecisionsAsync(Ct);
        Assert.Equal(2, decisions.Count);
        Assert.All(decisions, d => Assert.Equal(DecisionKind.OwnerNotStated, d.Kind));
    }

    [Fact]
    public async Task Mine_answered_later_makes_the_step_the_users_and_a_date_already_passed_makes_it_due_at_the_next_poll()
    {
        var plan = await _h.ConfirmedAsync(Unowned(Extracted.OnDate(Runbook, Thursday, ExtractedAction.WriteDocument)));
        var step = plan.Steps[0].Id;
        Assert.True(plan.Steps[0].OwnerNotStated);
        var later = CoreHarness.StartOfDay(Thursday).AddHours(1);
        await _h.PollAtAsync(later);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal(DecisionKind.OwnerNotStated, asked.Kind);

        await _h.App.AnswerDecisionAsync(asked.Id, [new StepAnswer(step, DecisionOptionKind.Mine)], Ct);

        Assert.False((await _h.StepAsync(plan.Id, step)).OwnerNotStated);
        await _h.PollAtAsync(later.AddMinutes(15));
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step)).State);
        Assert.Equal(DecisionKind.StepsDue, Assert.Single(await _h.DecisionsAboutAsync(step)).Kind);
    }

    [Fact]
    public async Task Mine_answered_later_on_a_step_with_a_condition_opens_its_it_happened_question()
    {
        var plan = await _h.ConfirmedAsync(Unowned(Extracted.OnConditions(Rollback, "the deploy is on staging")));
        var step = plan.Steps[0].Id;
        Assert.True(plan.Steps[0].OwnerNotStated);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step));

        await _h.App.AnswerDecisionAsync(asked.Id, [new StepAnswer(step, DecisionOptionKind.Mine)], Ct);

        var happened = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal(DecisionKind.ConditionHappened, happened.Kind);
        Assert.Equal(new UserAssertedTrigger("the deploy is on staging"), happened.Trigger);
    }

    [Theory]
    [InlineData(DecisionOptionKind.SomeoneElse, "Luca Moretti")]
    [InlineData(DecisionOptionKind.Nobody, null)]
    public async Task Someone_elses_or_nobodys_answered_later_drops_the_step_and_someone_elses_adds_it_to_the_plans_context_with_the_name(
        DecisionOptionKind option, string? person)
    {
        var plan = await _h.ConfirmedAsync(
            Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)),
            Extracted.Manual(Notes, ExtractedAction.SendMessage));
        var step = plan.Steps[0].Id;
        Assert.True(plan.Steps[0].OwnerNotStated);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step));

        var answered = await _h.App.AnswerDecisionAsync(asked.Id, [new StepAnswer(step, option, person)], Ct);

        Assert.Equal([new StepAnswer(step, option, person)], answered.Answer);
        var after = await _h.PlanAsync(plan.Id);
        Assert.Equal([StepState.Dropped, StepState.Due], after.Steps.Select(s => s.State));
        CommitmentByOther[] context = person is null ? [] : [new CommitmentByOther(person, Runbook)];
        Assert.Equal(context, after.CommitmentsByOthers);
        Assert.Empty(await _h.DecisionsAboutAsync(step));
        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History;
        Assert.Contains(history, e => e.Kind == PlanEventKind.StepDropped && e.Step == step);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Someone_elses_answered_later_with_no_name_is_refused_and_the_question_stays(string? person)
    {
        var plan = await _h.ConfirmedAsync(Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)));
        var step = plan.Steps[0].Id;
        Assert.True(plan.Steps[0].OwnerNotStated);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step));

        await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.AnswerDecisionAsync(asked.Id, [new StepAnswer(step, DecisionOptionKind.SomeoneElse, person)], Ct));

        Assert.Equal(asked.Id, Assert.Single(await _h.DecisionsAboutAsync(step)).Id);
        Assert.Equal(plan.Steps, (await _h.PlanAsync(plan.Id)).Steps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Marking_done_or_dropping_a_step_whose_owner_is_not_stated_withdraws_its_question(bool done)
    {
        var plan = await _h.ConfirmedAsync(Unowned(Extracted.OnDate(Runbook, Friday, ExtractedAction.WriteDocument)));
        var step = plan.Steps[0].Id;
        Assert.True(plan.Steps[0].OwnerNotStated);
        Assert.Equal(DecisionKind.OwnerNotStated, Assert.Single(await _h.DecisionsAboutAsync(step)).Kind);

        var after = done ? await _h.App.MarkStepDoneAsync(step, Ct) : await _h.App.DropStepAsync(step, Ct);

        Assert.Equal(done ? StepState.Done : StepState.Dropped, after.Steps[0].State);
        Assert.Empty(await _h.DecisionsAboutAsync(step));
    }

    [Fact]
    public async Task Confirmed_as_already_done_every_step_is_done_and_no_owner_question_is_left()
    {
        var candidate = await _h.CandidateAsync(
            Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)),
            Extracted.Manual(Notes, ExtractedAction.SendMessage));
        Assert.True(candidate.Steps[0].OwnerNotStated);

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, null, alreadyDone: true, note: null, Ct);

        Assert.All(plan.Steps, s => Assert.Equal(StepState.Done, s.State));
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task An_unanswered_owner_question_survives_a_restart_stays_listed_until_answered_and_comes_back_in_the_digest_once_stale()
    {
        var plan = await _h.ConfirmedAsync(Unowned(Extracted.Manual(Runbook, ExtractedAction.WriteDocument)));
        var step = plan.Steps[0].Id;
        Assert.True(plan.Steps[0].OwnerNotStated);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step));

        _h.Restart();

        Assert.Equal(plan, await _h.PlanAsync(plan.Id));
        Assert.Equal(asked.Id, Assert.Single(await _h.DecisionsAboutAsync(step)).Id);

        // The next digest lists it; once that digest is closed, the question stays among the decisions, and the digest after
        // it turns stale lists it again.
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        var first = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Contains(first.Digest!.Decisions, d => d.Id == asked.Id);
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(first), Ct);
        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(first), Ct);
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Friday));
        Assert.Equal(asked.Id, Assert.Single(await _h.DecisionsAboutAsync(step)).Id);

        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday.AddDays(8)));
        var stale = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        Assert.Contains(stale.Decisions, d => d.Id == asked.Id && d.Stale);
    }
}
