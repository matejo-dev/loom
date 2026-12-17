using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// Binding to a PR or a work item: at confirmation, or later on a
/// confirmed plan, a condition, or a PR or work item trigger named by its text, is bound to a PR completed, a work item
/// reaching a state, a date, several of them (all must hold) or "I will tell you". A PR or work item the plan has not
/// resolved is looked up during the command, outside the one-at-a-time section; not found or could not ask, the command
/// fails with the reason and changes nothing.
/// </summary>
public sealed class WatchedBindingTests : IDisposable
{
    private const string Merged = "PR 7101 is merged";

    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference Streams =
        Resolved.Pr(7101, "ADR streams", project: "Architecture Board", repository: "platform docs").Resolved!;

    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;

    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;

    public WatchedBindingTests()
    {
        _h = new CoreHarness(workTracker: _tracker);
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        _tracker.Claims("PR 7101", "pr 7101").Finds("pr 7101", Streams);
        _tracker.Claims("PR 404", "pr 404");
        _tracker.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private Task<Plan> CandidateOnMergedAsync() => _h.CandidateAsync(Extracted.OnConditions("Review the ADR streams", Merged));

    private static CandidateEdit Binding(Plan plan, string condition, DateTimeOffset? at = null, string? pullRequest = null, string? workItem = null, string? state = null) =>
        new([], [], [new ConditionBinding(plan.Steps[0].Id, condition, at, pullRequest, workItem, state)]);

    // ---- At confirmation ----

    [Fact]
    public async Task A_condition_bound_at_confirmation_to_a_pr_the_plan_did_not_resolve_is_looked_up_during_the_command_and_watched()
    {
        var candidate = await CandidateOnMergedAsync();

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, Binding(candidate, Merged, pullRequest: "PR 7101"), Ct);

        Assert.Equal(new PullRequestTrigger(Streams) { Condition = Merged }, Assert.Single(plan.Steps[0].Triggers));
        Assert.Contains("pr 7101", _tracker.Lookups);
        Assert.Empty(await _h.DecisionsAboutAsync(plan.Steps[0].Id));
    }

    [Fact]
    public async Task A_binding_to_a_pr_the_plan_already_resolved_makes_no_lookup()
    {
        var candidate = await _h.CandidateAsync(
            new ExtractedStep(ExtractedAction.Remind, ExtractedTrigger.Condition, ["the migration is merged"], ["PR 1301"], null, "Drop LEDGER_OLD"));
        var lookups = _tracker.Lookups.Count;

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, Binding(candidate, "the migration is merged", pullRequest: "PR 1301"), Ct);

        Assert.Equal(Ledger, Assert.IsType<PullRequestTrigger>(Assert.Single(plan.Steps[0].Triggers)).Reference);
        Assert.Equal(lookups, _tracker.Lookups.Count);
    }

    [Theory]
    [InlineData("PR 404")]
    [InlineData("the big PR")]
    [InlineData("work item 4512")]
    public async Task A_binding_naming_a_pr_that_is_not_found_not_read_by_any_tracker_or_not_a_pr_fails_the_command_with_the_reason_and_changes_nothing(string text)
    {
        var candidate = await CandidateOnMergedAsync();

        var refused = await Assert.ThrowsAsync<LoomCommandException>(
            () => _h.App.ConfirmCandidateAsync(candidate.Id, Binding(candidate, Merged, pullRequest: text), Ct));

        Assert.Contains(text, refused.Message, StringComparison.Ordinal);
        var after = await _h.PlanAsync(candidate.Id);
        Assert.Equal(candidate with { PresentedAt = after.PresentedAt }, after);
        Assert.DoesNotContain((await _h.App.GetPlanAsync(candidate.Id, Ct))!.History, e => e.Kind == PlanEventKind.Confirmed);
    }

    [Fact]
    public async Task A_binding_whose_tracker_cannot_be_asked_fails_the_command_with_the_trackers_reason()
    {
        _tracker.FailsOn("pr 7101");
        var candidate = await CandidateOnMergedAsync();

        var refused = await Assert.ThrowsAsync<LoomCommandException>(
            () => _h.App.ConfirmCandidateAsync(candidate.Id, Binding(candidate, Merged, pullRequest: "PR 7101"), Ct));

        Assert.Contains("the fake was told to fail", refused.Message, StringComparison.Ordinal);
        Assert.Equal(PlanStatus.Candidate, (await _h.PlanAsync(candidate.Id)).Status);
    }

    [Theory]
    [InlineData("Resolved", "Resolved")]
    [InlineData(null, "Closed")]
    public async Task A_work_item_binding_waits_on_the_state_named_among_its_types_states_or_on_the_one_preselected(string? named, string expected)
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions("Release the export", "the export job is done"));

        var plan = await _h.App.ConfirmCandidateAsync(
            candidate.Id, Binding(candidate, "the export job is done", workItem: "work item 4512", state: named), Ct);

        Assert.Equal(
            new WorkItemStateTrigger(ExportJob, expected, ["New", "Active", "Resolved", "Closed", "Removed"]) { Condition = "the export job is done" },
            Assert.Single(plan.Steps[0].Triggers));
    }

    [Fact]
    public async Task A_work_item_binding_naming_a_state_its_type_does_not_have_fails_naming_the_states_it_has()
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions("Release the export", "the export job is done"));

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.ConfirmCandidateAsync(
            candidate.Id, Binding(candidate, "the export job is done", workItem: "work item 4512", state: "Deployed"), Ct));

        Assert.Contains("Deployed", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Resolved", refused.Message, StringComparison.Ordinal);
        Assert.Equal(PlanStatus.Candidate, (await _h.PlanAsync(candidate.Id)).Status);
    }

    [Fact]
    public async Task A_condition_bound_to_a_date_and_a_pr_waits_on_both_each_keeping_its_text()
    {
        var candidate = await CandidateOnMergedAsync();
        var thursday = CoreHarness.StartOfDay(new DateOnly(2026, 11, 5));

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, Binding(candidate, Merged, at: thursday, pullRequest: "PR 7101"), Ct);
        await _h.PollAtAsync(thursday);

        Assert.Equal(
            [new TimeTrigger(thursday) { Condition = Merged }, new PullRequestTrigger(Streams) { Condition = Merged }],
            plan.Steps[0].Triggers);
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);

        _tracker.Completes(Streams);
        await _h.PollAtAsync(thursday.AddMinutes(15));

        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Fact]
    public async Task A_pr_trigger_made_at_extraction_is_replaced_at_confirmation_by_naming_the_text_it_keeps()
    {
        const string Completed = "PR 1301 \"Migrate the ledger\" is completed";
        var candidate = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        var thursday = CoreHarness.StartOfDay(new DateOnly(2026, 11, 5));

        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, Binding(candidate, Completed, at: thursday), Ct);

        Assert.Equal(new TimeTrigger(thursday) { Condition = Completed }, Assert.Single(plan.Steps[0].Triggers));
    }

    // ---- On a confirmed plan ----

    [Fact]
    public async Task Binding_a_condition_of_a_confirmed_plan_to_a_pr_looks_it_up_and_withdraws_its_it_happened_question()
    {
        var candidate = await CandidateOnMergedAsync();
        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);
        var step = plan.Steps[0].Id;
        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(await _h.DecisionsAboutAsync(step)).Kind);

        var bound = await _h.App.BindConditionAsync(new ConditionBinding(step, Merged, PullRequest: "PR 7101"), Ct);

        Assert.Equal(new PullRequestTrigger(Streams) { Condition = Merged }, Assert.Single(bound.Steps[0].Triggers));
        Assert.Empty(await _h.DecisionsAboutAsync(step));
        Assert.Contains(PlanEventKind.ConditionBound, (await _h.App.GetPlanAsync(plan.Id, Ct))!.History.Select(e => e.Kind));
    }

    [Fact]
    public async Task A_watched_trigger_bound_back_to_i_will_tell_you_waits_on_the_user_with_the_text_it_keeps()
    {
        const string Completed = "PR 1301 \"Migrate the ledger\" is completed";
        var plan = await _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));

        var bound = await _h.App.BindConditionAsync(new ConditionBinding(plan.Steps[0].Id, Completed), Ct);

        Assert.Equal(new UserAssertedTrigger(Completed), Assert.Single(bound.Steps[0].Triggers));
        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[0].Id)).Kind);
    }

    [Fact]
    public async Task A_binding_on_a_confirmed_plan_that_cannot_be_looked_up_fails_and_leaves_the_step_as_it_was()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnConditions("Review the ADR streams", Merged));

        await Assert.ThrowsAsync<LoomCommandException>(
            () => _h.App.BindConditionAsync(new ConditionBinding(plan.Steps[0].Id, Merged, PullRequest: "PR 404"), Ct));

        Assert.Equal(plan.Steps[0], await _h.StepAsync(plan.Id, plan.Steps[0].Id));
    }

    // ---- Outside the one-at-a-time section ----

    [Fact]
    public async Task The_lookup_of_a_binding_runs_outside_the_one_at_a_time_section_so_reads_go_on_meanwhile()
    {
        var candidate = await CandidateOnMergedAsync();
        var (started, release) = _tracker.HoldLookups();

        var confirming = _h.App.ConfirmCandidateAsync(candidate.Id, Binding(candidate, Merged, pullRequest: "PR 7101"), Ct);
        await started.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var listed = await _h.App.ListCandidatesAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        release();
        var plan = await confirming.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Contains(candidate.Id, listed.Select(p => p.Id));
        Assert.Equal(PlanStatus.Confirmed, plan.Status);
    }
}
