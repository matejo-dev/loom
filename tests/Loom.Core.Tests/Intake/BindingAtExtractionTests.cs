using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// Binding at extraction (see <c>CandidateBuilder</c>): a <c>pr_completed</c> step with
/// exactly one resolved PR among its references waits on that PR, watched; a <c>work_item_state</c> step with exactly one
/// resolved work item waits on it reaching the first state of its type's Completed category, the type's other states kept
/// with the trigger. Anything else waits on the user. Nothing is watched before confirmation,
/// and confirming unedited keeps the watched trigger. The tracker is faked at the level of its
/// meaning.
/// </summary>
public sealed class BindingAtExtractionTests : IDisposable
{
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference Adr = Resolved.Pr(7001, "ADR streams").Resolved!;
    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;

    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;

    public BindingAtExtractionTests()
    {
        _h = new CoreHarness(workTracker: _tracker);
        _tracker.Claims("PR 1301", "pr 1301").Claims("!1301", "pr 1301").Finds("pr 1301", Ledger);
        _tracker.Claims("PR 7001", "pr 7001").Finds("pr 7001", Adr);
        _tracker.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static Trigger OnlyTrigger(Plan plan) => Assert.Single(Assert.Single(plan.Steps).Triggers);

    [Fact]
    public async Task A_pr_completed_step_with_exactly_one_resolved_pr_waits_on_that_pr_watched_and_keeps_the_text_it_waited_on_before()
    {
        var plan = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));

        Assert.Equal(new PullRequestTrigger(Ledger) { Condition = "PR 1301 \"Migrate the ledger\" is completed" }, OnlyTrigger(plan));
    }

    [Fact]
    public async Task Two_texts_naming_the_same_pr_are_one_resolved_pr()
    {
        var plan = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301", "!1301"));

        Assert.Equal(Ledger, Assert.IsType<PullRequestTrigger>(OnlyTrigger(plan)).Reference);
    }

    [Theory]
    [InlineData("PR 1301", "PR 7001")]
    [InlineData("work item 4512")]
    [InlineData("the migration PR")]
    public async Task A_pr_completed_step_with_no_resolved_pr_or_several_still_waits_on_the_user_naming_its_references(params string[] references)
    {
        var plan = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", references));

        var trigger = Assert.IsType<UserAssertedTrigger>(OnlyTrigger(plan));
        Assert.EndsWith(" is completed", trigger.Text, StringComparison.Ordinal);
        Assert.Empty(_tracker.StatesAsked);
    }

    [Fact]
    public async Task A_work_item_state_step_with_exactly_one_resolved_work_item_waits_on_the_first_completed_state_of_its_type_with_the_others_kept()
    {
        var plan = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));

        Assert.Equal(
            new WorkItemStateTrigger(ExportJob, "Closed", ["New", "Active", "Resolved", "Closed", "Removed"])
            {
                Condition = "work item 4512 \"Split the export job\" reaches the expected state",
            },
            OnlyTrigger(plan));
        Assert.Equal([ExportJob.Locator], _tracker.StatesAsked);
    }

    [Fact]
    public async Task A_work_item_whose_type_has_no_completed_state_is_not_guessed_and_its_step_waits_on_the_user()
    {
        _tracker.HasStates(ExportJob, new WorkItemTypeState("To Do", "Proposed"), new WorkItemTypeState("Doing", "InProgress"));

        var plan = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));

        Assert.Equal(
            new UserAssertedTrigger("work item 4512 \"Split the export job\" reaches the expected state"),
            OnlyTrigger(plan));
    }

    [Fact]
    public async Task A_work_item_whose_states_cannot_be_asked_leaves_its_step_waiting_on_the_user_and_the_candidate_is_still_made()
    {
        var other = Resolved.WorkItem(4600, "Archive the old exports").Resolved!;
        _tracker.Claims("work item 4600", "wi 4600").Finds("wi 4600", other);

        var plan = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4600"));

        Assert.IsType<UserAssertedTrigger>(OnlyTrigger(plan));
        Assert.Equal(ExcerptStatus.Analysed, Assert.Single(await _h.App.ListExcerptsAsync(Ct)).Status);
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
    }

    [Fact]
    public async Task Nothing_is_read_for_a_candidate_however_many_polls_run()
    {
        await _h.CandidateAsync(
            Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"),
            Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));

        await _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));
        await _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));

        Assert.Empty(_tracker.Reads);
    }

    [Fact]
    public async Task Confirming_unedited_keeps_the_watched_triggers_and_the_next_poll_reads_them_from_when_the_source_was_written()
    {
        var candidate = await _h.CandidateAsync(
            Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"),
            Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));

        var confirmed = await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);
        await _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));

        Assert.Equal(candidate.Steps.Select(s => s.Triggers), confirmed.Steps.Select(s => s.Triggers));
        var read = Assert.Single(_tracker.Reads);
        Assert.Equal(
            [
                new WatchedItem(ReferenceKind.PullRequest, Ledger.Locator, null, candidate.SourceTimestamp),
                new WatchedItem(ReferenceKind.WorkItem, ExportJob.Locator, null, candidate.SourceTimestamp),
            ],
            read.OrderBy(i => i.Kind));
    }
}
