using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// A new candidate's step that shares a resolved reference and
/// the action with a step of a confirmed plan not yet done or dropped, but gives it another date or other conditions,
/// raises "change this step?" with the new value; the change is applied only on yes, and the candidate keeps no second
/// step for it. Deterministic, no LLM. The work tracker is faked at the level of its meaning; the later source is a PR
/// thread read by a scripted feed.
/// </summary>
public sealed class StepChangeTests : IDisposable
{
    private const string Review = "Review the ledger migration";

    private static readonly SourceKey Thread = new("ado-pr:example/Billing/billing-service/1301");
    private static readonly SourceKey OtherSession = new("cc-session:s2");
    private static readonly DateOnly Tuesday = new(2026, 11, 10);
    private static readonly DateOnly Thursday = new(2026, 11, 12);
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;

    private readonly ScriptedFeed _feed = new("ado-prs");
    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;
    private int _reads;

    public StepChangeTests()
    {
        _h = new CoreHarness(feed: _feed, workTracker: _tracker);
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static ExtractedStep ReviewBy(DateOnly date, string description = Review, string reference = "PR 1301") =>
        new(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Time, [], [reference], date, description);

    private static ExtractedStep ReviewWhen(params string[] conditions) =>
        new(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Condition, conditions, ["PR 1301"], null, Review);

    private static ExtractedStep Runbook() => Extracted.Manual("Update the runbook", ExtractedAction.WriteDocument, "runbook");

    /// <summary>One poll in which <paramref name="source"/> has a new text that the extraction reads as <paramref name="steps"/>; the candidates of that source.</summary>
    private async Task<List<Plan>> ReadAsync(SourceKey source, params ExtractedStep[] steps)
    {
        _reads++;
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            source,
            new Watermark($"w{_reads}"),
            new SourceExcerpt(SourceKind.PrReview, _h.Time.GetUtcNow(), "Pull request 1301 'Migrate the ledger'", $"Thread on the pull request\nLuca Moretti: comment {_reads}"))));
        _h.Extraction.Yields(Extracted.Plan(steps));
        await _h.App.RunPollAsync(Ct);
        return [.. (await _h.App.ListCandidatesAsync(Ct)).Where(p => p.Source == source)];
    }

    private async Task<List<Decision>> ChangesAsync() =>
        [.. (await _h.App.ListDecisionsAsync(Ct)).Where(d => d.Kind == DecisionKind.ChangeStep)];

    private Task<Decision> AnswerAsync(Decision decision, DecisionOptionKind option) =>
        _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(decision.Steps.Single(), option)], Ct);

    // ---- The change raised ----

    [Fact]
    public async Task A_later_source_giving_a_confirmed_step_another_date_raises_one_change_this_step_with_the_new_date_and_no_candidate_step()
    {
        var plan = await _h.ConfirmedAsync(ReviewBy(Tuesday));
        var step = plan.Steps.Single();

        var candidates = await ReadAsync(Thread, ReviewBy(Thursday));

        Assert.Empty(candidates);
        var change = Assert.Single(await ChangesAsync());
        Assert.Equal((plan.Id, step.Id), (change.Plan, change.Steps.Single()));
        Assert.Equal(new NewValue(DueAt: CoreHarness.StartOfDay(Thursday)), change.NewValue);
        Assert.Equal(
            [(step.Id, DecisionOptionKind.Yes), (step.Id, DecisionOptionKind.No)],
            change.Options.Select(o => (o.Step, o.Kind)));
        Assert.Equal(DecisionDisposition.Deferred, change.Disposition);

        // Applied only on yes: until then the step waits on its old date.
        Assert.Equal([new TimeTrigger(CoreHarness.StartOfDay(Tuesday))], (await _h.StepAsync(plan.Id, step.Id)).Triggers);
    }

    [Fact]
    public async Task A_later_source_giving_a_confirmed_step_other_conditions_raises_change_this_step_with_the_new_conditions_in_the_sources_order()
    {
        var plan = await _h.ConfirmedAsync(ReviewWhen("Luca pushes the fix"));

        var candidates = await ReadAsync(Thread, ReviewWhen("Anna approves the schema", "Luca pushes the fix"));

        Assert.Empty(candidates);
        var change = Assert.Single(await ChangesAsync());
        Assert.Equal(plan.Steps.Single().Id, change.Steps.Single());
        Assert.Equal(new NewValue(Conditions: ["Anna approves the schema", "Luca pushes the fix"]), change.NewValue);
    }

    [Fact]
    public async Task The_candidate_keeps_its_other_steps_and_only_the_changed_one_leaves_it()
    {
        await _h.ConfirmedAsync(ReviewBy(Tuesday));

        var candidates = await ReadAsync(Thread, ReviewBy(Thursday), Runbook());

        Assert.Equal("Update the runbook", Assert.Single(Assert.Single(candidates).Steps).Description);
        Assert.Single(await ChangesAsync());
    }

    [Fact]
    public async Task Change_this_step_raises_no_flyout_and_the_next_digest_asks_it_with_the_step_and_its_new_date()
    {
        var plan = await _h.ConfirmedAsync(ReviewBy(Tuesday));
        await ReadAsync(Thread, ReviewBy(Thursday));

        Assert.Null(await _h.FlyoutAsync());
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(new DateOnly(2026, 11, 5)));
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());

        Assert.Empty(flyout.Decisions);
        var shown = Assert.Single(Assert.IsType<FlyoutDigest>(flyout.Digest).Decisions, d => d.Kind == DecisionKind.ChangeStep);
        Assert.Contains(Review, shown.Title, StringComparison.Ordinal);
        Assert.Contains("Thu 12 Nov, 09:00", shown.Title, StringComparison.Ordinal);
        var asked = Assert.Single(shown.Steps);
        Assert.Equal(plan.Steps.Single().Id, asked.Id);
        Assert.Equal([DecisionOptionKind.Yes, DecisionOptionKind.No], asked.Options.Select(o => o.Kind));
        Assert.All(asked.Options, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
        Assert.NotEqual(asked.Options[0].Label, asked.Options[1].Label);
    }

    // ---- Yes and no ----

    [Fact]
    public async Task Yes_gives_the_step_the_new_date_as_edit_step_would_and_records_the_change_in_its_history()
    {
        var plan = await _h.ConfirmedAsync(ReviewBy(Tuesday));
        var step = plan.Steps.Single();
        await ReadAsync(Thread, ReviewBy(Thursday));

        var answered = await AnswerAsync(Assert.Single(await ChangesAsync()), DecisionOptionKind.Yes);

        Assert.Equal(DecisionDisposition.Answered, answered.Disposition);
        Assert.Empty(await ChangesAsync());
        var changed = await _h.StepAsync(plan.Id, step.Id);
        Assert.Equal(StepState.Pending, changed.State);
        Assert.Equal([new TimeTrigger(CoreHarness.StartOfDay(Thursday))], changed.Triggers);
        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History;
        Assert.Single(history, e => e.Kind == PlanEventKind.StepEdited && e.Step == step.Id);

        await _h.PollAtAsync(CoreHarness.StartOfDay(Tuesday));
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, step.Id)).State);
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday));
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step.Id)).State);
    }

    [Fact]
    public async Task Yes_gives_the_step_exactly_the_new_conditions_one_already_there_keeping_its_trigger_and_its_it_happened()
    {
        var plan = await _h.ConfirmedAsync(ReviewWhen("Luca pushes the fix", "the build is green"));
        var step = plan.Steps.Single();
        var luca = Assert.Single(await _h.DecisionsAboutAsync(step.Id), d => ((UserAssertedTrigger)d.Trigger!).Text == "Luca pushes the fix");
        await ReadAsync(Thread, ReviewWhen("Luca pushes the fix", "Anna approves the schema"));

        await AnswerAsync(Assert.Single(await ChangesAsync()), DecisionOptionKind.Yes);

        Assert.Equal(
            [new UserAssertedTrigger("Luca pushes the fix"), new UserAssertedTrigger("Anna approves the schema")],
            (await _h.StepAsync(plan.Id, step.Id)).Triggers);
        var questions = await _h.DecisionsAboutAsync(step.Id);
        Assert.Equal(2, questions.Count);
        Assert.All(questions, d => Assert.Equal(DecisionKind.ConditionHappened, d.Kind));
        Assert.Contains(questions, d => d.Id == luca.Id);
        Assert.Contains(questions, d => ((UserAssertedTrigger)d.Trigger!).Text == "Anna approves the schema");
    }

    [Fact]
    public async Task No_leaves_the_step_as_it_was()
    {
        var plan = await _h.ConfirmedAsync(ReviewBy(Tuesday));
        var before = await _h.StepAsync(plan.Id, plan.Steps.Single().Id);
        await ReadAsync(Thread, ReviewBy(Thursday));

        var answered = await AnswerAsync(Assert.Single(await ChangesAsync()), DecisionOptionKind.No);

        Assert.Equal(DecisionDisposition.Answered, answered.Disposition);
        Assert.Equal(before, await _h.StepAsync(plan.Id, before.Id));
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task A_due_step_given_a_new_date_goes_back_to_pending_until_then_and_its_steps_due_decision_is_withdrawn()
    {
        var thursday = new DateOnly(2026, 11, 5);
        var plan = await _h.ConfirmedAsync(ReviewBy(thursday));
        var step = plan.Steps.Single();
        await _h.PollAtAsync(CoreHarness.StartOfDay(thursday));
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step.Id)).State);
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(thursday).AddHours(1));
        await ReadAsync(Thread, ReviewBy(Thursday));
        var change = Assert.Single(await ChangesAsync());

        await AnswerAsync(change, DecisionOptionKind.Yes);

        var changed = await _h.StepAsync(plan.Id, step.Id);
        Assert.Equal(StepState.Pending, changed.State);
        Assert.Equal([new TimeTrigger(CoreHarness.StartOfDay(Thursday))], changed.Triggers);
        Assert.Empty(await _h.DecisionsAboutAsync(step.Id));
    }

    // ---- What is no change ----

    public enum NoChange
    {
        SameDate,
        NoDateStated,
        OtherAction,
        UnresolvedReferenceOnly,
    }

    [Theory]
    [InlineData(NoChange.SameDate)]
    [InlineData(NoChange.NoDateStated)]
    [InlineData(NoChange.OtherAction)]
    [InlineData(NoChange.UnresolvedReferenceOnly)]
    public async Task A_new_step_that_changes_nothing_or_shares_no_resolved_reference_and_action_stays_in_the_candidate_as_before(NoChange which)
    {
        await _h.ConfirmedAsync(ReviewBy(Tuesday));
        var later = which switch
        {
            NoChange.SameDate => ReviewBy(Tuesday, "Review the migration"),
            NoChange.NoDateStated => new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Manual, [], ["PR 1301"], null, "Review the migration"),
            NoChange.OtherAction => ReviewBy(Thursday, "Review the migration") with { Action = ExtractedAction.Remind },
            NoChange.UnresolvedReferenceOnly => ReviewBy(Thursday, "Review the migration", reference: "the ledger PR"),
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };

        var candidates = await ReadAsync(Thread, later);

        Assert.Equal("Review the migration", Assert.Single(Assert.Single(candidates).Steps).Description);
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task A_condition_bound_to_a_date_keeps_its_text_so_a_source_stating_it_again_changes_nothing()
    {
        var plan = await _h.ConfirmedAsync(ReviewWhen("Luca pushes the fix"));
        await _h.App.BindConditionAsync(new ConditionBinding(plan.Steps.Single().Id, "Luca pushes the fix", At: CoreHarness.StartOfDay(Tuesday)), Ct);

        var candidates = await ReadAsync(Thread, ReviewWhen("Luca pushes the fix"));

        Assert.Single(Assert.Single(candidates).Steps);
        Assert.Empty(await ChangesAsync());
    }

    [Theory]
    [InlineData(StepState.Done)]
    [InlineData(StepState.Dropped)]
    public async Task A_step_done_or_dropped_is_never_changed_and_the_candidate_keeps_the_new_step(StepState ended)
    {
        var plan = await _h.ConfirmedAsync(ReviewBy(Tuesday));
        var step = plan.Steps.Single().Id;
        _ = ended == StepState.Done ? await _h.App.MarkStepDoneAsync(step, Ct) : await _h.App.DropStepAsync(step, Ct);

        var candidates = await ReadAsync(Thread, ReviewBy(Thursday));

        Assert.Single(Assert.Single(candidates).Steps);
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task When_two_open_steps_share_the_reference_and_the_action_nothing_is_changed_and_the_candidate_keeps_the_step()
    {
        await _h.ConfirmedAsync(ReviewBy(Tuesday));
        await _h.ConfirmedAsync(ReviewBy(Tuesday, "Review the ledger views"));

        var candidates = await ReadAsync(Thread, ReviewBy(Thursday));

        Assert.Single(Assert.Single(candidates).Steps);
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task A_step_of_a_plan_confirmed_in_shadow_mode_is_not_changed_until_the_plan_is_confirmed_again()
    {
        var candidate = await _h.CandidateAsync(ReviewBy(Tuesday));
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Plans.Update(
                candidate with { Status = PlanStatus.Confirmed, ConfirmedInShadowMode = true },
                new PlanEvent(candidate.Id, _h.Time.GetUtcNow(), PlanEventKind.Confirmed, null, null));
            tx.Commit();
        }

        var candidates = await ReadAsync(Thread, ReviewBy(Thursday));

        Assert.Single(Assert.Single(candidates).Steps);
        Assert.Empty(await ChangesAsync());
    }

    // ---- Once ----

    [Theory]
    [InlineData(DecisionOptionKind.Yes)]
    [InlineData(DecisionOptionKind.No)]
    public async Task A_source_read_again_as_it_grows_does_not_raise_the_change_again_whatever_the_answer(DecisionOptionKind answer)
    {
        await _h.ConfirmedAsync(ReviewBy(Tuesday));
        await ReadAsync(Thread, ReviewBy(Thursday));
        await AnswerAsync(Assert.Single(await ChangesAsync()), answer);

        var candidates = await ReadAsync(Thread, ReviewBy(Thursday), Runbook());

        Assert.Equal("Update the runbook", Assert.Single(Assert.Single(candidates).Steps).Description);
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task The_same_change_from_another_source_once_answered_no_is_not_raised_again_and_its_step_is_not_kept()
    {
        await _h.ConfirmedAsync(ReviewBy(Tuesday));
        await ReadAsync(Thread, ReviewBy(Thursday));
        await AnswerAsync(Assert.Single(await ChangesAsync()), DecisionOptionKind.No);

        var candidates = await ReadAsync(OtherSession, ReviewBy(Thursday, "Review PR 1301 by Thursday"));

        Assert.Empty(candidates);
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task A_new_value_for_a_step_whose_change_is_not_yet_answered_withdraws_the_older_change()
    {
        var plan = await _h.ConfirmedAsync(ReviewBy(Tuesday));
        await ReadAsync(Thread, ReviewBy(Thursday));
        var older = Assert.Single(await ChangesAsync());

        await ReadAsync(OtherSession, ReviewBy(new DateOnly(2026, 11, 13)));

        var newer = Assert.Single(await ChangesAsync());
        Assert.NotEqual(older.Id, newer.Id);
        Assert.Equal((plan.Steps.Single().Id, new NewValue(DueAt: CoreHarness.StartOfDay(new DateOnly(2026, 11, 13)))), (newer.Steps.Single(), newer.NewValue));
        await Assert.ThrowsAsync<LoomCommandException>(() => AnswerAsync(older, DecisionOptionKind.Yes));
    }

    [Theory]
    [InlineData(StepState.Done)]
    [InlineData(StepState.Dropped)]
    public async Task A_change_whose_step_is_done_or_dropped_meanwhile_is_withdrawn(StepState ended)
    {
        var plan = await _h.ConfirmedAsync(ReviewBy(Tuesday));
        var step = plan.Steps.Single().Id;
        await ReadAsync(Thread, ReviewBy(Thursday));
        var change = Assert.Single(await ChangesAsync());

        _ = ended == StepState.Done ? await _h.App.MarkStepDoneAsync(step, Ct) : await _h.App.DropStepAsync(step, Ct);

        Assert.Empty(await ChangesAsync());
        await Assert.ThrowsAsync<LoomCommandException>(() => AnswerAsync(change, DecisionOptionKind.Yes));
    }

    // ---- Before same-source deduplication ----

    [Fact]
    public async Task A_source_that_changes_the_conditions_of_a_step_it_proposed_and_the_user_confirmed_raises_the_change_instead_of_dropping_it()
    {
        // Same-source deduplication compares action, trigger kind, due date, references and description, not conditions: the
        // step below equals the confirmed one on all of these, so without the change check first it would be dropped silently.
        var first = Assert.Single(await ReadAsync(Thread, ReviewWhen("Luca pushes the fix")));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(Thread, ReviewWhen("Anna approves the schema"));

        Assert.Empty(candidates);
        var change = Assert.Single(await ChangesAsync());
        Assert.Equal((first.Steps.Single().Id, new NewValue(Conditions: ["Anna approves the schema"])), (change.Steps.Single(), change.NewValue));
    }
}
