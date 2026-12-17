using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// Watched PRs and work items: every poll asks each work tracker once for the
/// items the confirmed plans wait on, from where its last read stopped, or from when the source was written at the first
/// read. A PR completed and a work item state reached latch their trigger once; an abandoned or not found item blocks its
/// step, and a PR active again unblocks it; a tracker that cannot be asked changes nothing but its failure count, kept per
/// tracker, whose third consecutive failure raises one notice naming it. The tracker is faked at the level of its meaning.
/// </summary>
public sealed class WatchedTriggerTests : IDisposable
{
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;
    private static readonly SourceKey AdoTracker = new(FakeWorkTracker.TrackerId);

    // The tracker's words are the Azure DevOps tracker's.
    private readonly FakeWorkTracker _tracker = new() { DisplayName = "Azure DevOps (example)" };
    private readonly CoreHarness _h;
    private readonly DateTimeOffset _t0;

    public WatchedTriggerTests()
    {
        _h = new CoreHarness(workTracker: _tracker);
        _t0 = _h.Time.GetUtcNow();
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        _tracker.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private Task<Plan> ConfirmedOnPrAsync() => _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));

    private Task<Plan> ConfirmedOnWorkItemAsync() =>
        _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));

    private async Task<Step> OnlyStepAsync(Plan plan) => Assert.Single((await _h.PlanAsync(plan.Id)).Steps);

    private Task PollAsync(int minutes) => _h.PollAtAsync(_t0.AddMinutes(minutes));

    private async Task<List<Decision>> NoticesAsync() =>
        [.. (await _h.App.ListDecisionsAsync(Ct)).Where(d => d.Kind == DecisionKind.SourceUnreachable)];

    // ---- A PR completed ----

    [Fact]
    public async Task A_step_waiting_on_a_pr_becomes_due_at_the_first_poll_that_reads_it_completed_with_one_decision_naming_the_pr()
    {
        var plan = await ConfirmedOnPrAsync();
        await PollAsync(15);
        Assert.Equal(StepState.Pending, (await OnlyStepAsync(plan)).State);
        Assert.Empty(await _h.DecisionsAboutAsync(plan.Steps[0].Id));

        _tracker.Completes(Ledger);
        await PollAsync(30);

        var step = await OnlyStepAsync(plan);
        Assert.Equal(StepState.Due, step.State);
        Assert.Equal(_t0.AddMinutes(30), Assert.IsType<PullRequestTrigger>(Assert.Single(step.Triggers)).LatchedAt);
        var decision = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        Assert.Equal((DecisionKind.StepsDue, DecisionDisposition.Open), (decision.Kind, decision.Disposition));
        Assert.Equal(Ledger, Assert.IsType<PullRequestTrigger>(decision.Trigger).Reference);
    }

    [Fact]
    public async Task The_first_read_of_an_item_starts_from_when_its_source_was_written_not_from_the_confirmation()
    {
        var candidate = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        _h.Time.SetUtcNow(_t0.AddDays(2));
        await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);

        await _h.PollAtAsync(_t0.AddDays(2).AddMinutes(15));

        var item = Assert.Single(Assert.Single(_tracker.Reads));
        Assert.Equal(new WatchedItem(ReferenceKind.PullRequest, Ledger.Locator, null, candidate.SourceTimestamp), item);
    }

    [Fact]
    public async Task An_abandoned_pr_blocks_its_step_with_the_reason_and_asks_nothing_and_the_pr_active_again_unblocks_it()
    {
        var plan = await ConfirmedOnPrAsync();
        _tracker.Blocks(Ledger, "PR 1301 was abandoned");

        await PollAsync(15);

        var blocked = await OnlyStepAsync(plan);
        Assert.Equal((StepState.Pending, "PR 1301 was abandoned"), (blocked.State, blocked.Blocked));
        Assert.Empty(await _h.DecisionsAboutAsync(blocked.Id));

        _tracker.Answers(Ledger, new WatchedItemState(false, [], null, null));
        await PollAsync(30);

        var again = await OnlyStepAsync(plan);
        Assert.Equal((StepState.Pending, (string?)null), (again.State, again.Blocked));
    }

    [Fact]
    public async Task An_item_not_found_blocks_its_step_and_never_counts_as_a_failure_of_its_tracker()
    {
        var plan = await ConfirmedOnWorkItemAsync();
        _tracker.Blocks(ExportJob, "work item 4512 was not found");

        await PollAsync(15);
        await PollAsync(30);
        await PollAsync(45);

        Assert.Equal("work item 4512 was not found", (await OnlyStepAsync(plan)).Blocked);
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Empty(await NoticesAsync());
    }

    // A step whose owner is not stated is never evaluated,
    // so its tracker is not asked about the item it waits on and its trigger does not latch. Once the user answers Mine, the
    // first read starts from when the source was written, as any first read does, so a state reached meanwhile still counts,
    // latched by the poll that reads it.
    [Fact]
    public async Task The_item_a_step_whose_owner_is_not_stated_waits_on_is_not_read_and_its_trigger_latches_only_after_mine()
    {
        var plan = await _h.ConfirmedAsync(
            Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512") with { OwnerStated = false });
        var step = plan.Steps[0].Id;
        Assert.True(plan.Steps[0].OwnerNotStated);
        _tracker.Answers(ExportJob, new WatchedItemState(false, ["Closed"], null, null));

        await PollAsync(15);

        Assert.Empty(_tracker.Reads);
        Assert.Null(Assert.IsType<WorkItemStateTrigger>(Assert.Single((await OnlyStepAsync(plan)).Triggers)).LatchedAt);

        var owner = Assert.Single(await _h.DecisionsAboutAsync(step), d => d.Kind == DecisionKind.OwnerNotStated);
        await _h.App.AnswerDecisionAsync(owner.Id, [new StepAnswer(step, DecisionOptionKind.Mine)], Ct);
        await PollAsync(30);

        var read = Assert.Single(Assert.Single(_tracker.Reads));
        Assert.Equal(new WatchedItem(ReferenceKind.WorkItem, ExportJob.Locator, null, plan.SourceTimestamp), read);
        var due = await OnlyStepAsync(plan);
        Assert.Equal(StepState.Due, due.State);
        Assert.Equal(_t0.AddMinutes(30), Assert.IsType<WorkItemStateTrigger>(Assert.Single(due.Triggers)).LatchedAt);
    }

    // Nor is such a step blocked by what the tracker says of the item it waits on.
    [Fact]
    public async Task An_abandoned_pr_does_not_block_a_step_whose_owner_is_not_stated()
    {
        var plan = await _h.ConfirmedAsync(
            Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301") with { OwnerStated = false });
        _tracker.Blocks(Ledger, "PR 1301 was abandoned");

        await PollAsync(15);

        Assert.Null((await OnlyStepAsync(plan)).Blocked);
    }

    [Fact]
    public async Task A_trigger_fires_once_and_its_pr_is_never_read_again_across_polls_and_restarts()
    {
        var plan = await ConfirmedOnPrAsync();
        _tracker.Completes(Ledger);
        await PollAsync(15);

        await PollAsync(30);
        _h.Restart();
        await PollAsync(45);

        Assert.Single(_tracker.Reads);
        var history = (await _h.App.GetPlanAsync(plan.Id, Ct))!.History;
        Assert.Single(history, e => e.Kind == PlanEventKind.StepDue);
        Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[0].Id));
    }

    // ---- A work item state ----

    [Fact]
    public async Task A_step_waiting_on_a_work_item_state_becomes_due_when_a_read_finds_that_state_among_those_reached_and_never_on_another()
    {
        var plan = await ConfirmedOnWorkItemAsync();
        _tracker.Answers(ExportJob, new WatchedItemState(false, ["Active", "Resolved"], null, new Watermark("7")));
        await PollAsync(15);
        Assert.Equal(StepState.Pending, (await OnlyStepAsync(plan)).State);

        // Closed, then reopened before the poll: reached and left between two reads, it still fires.
        _tracker.Answers(ExportJob, new WatchedItemState(false, ["Closed", "Active"], null, new Watermark("9")));
        await PollAsync(30);

        var step = await OnlyStepAsync(plan);
        Assert.Equal(StepState.Due, step.State);
        var decision = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        Assert.Equal("Closed", Assert.IsType<WorkItemStateTrigger>(decision.Trigger).State);
    }

    [Fact]
    public async Task The_watermark_a_read_returns_is_handed_to_the_next_read_and_survives_a_restart()
    {
        await ConfirmedOnWorkItemAsync();
        _tracker.Answers(ExportJob, new WatchedItemState(false, ["Active"], null, new Watermark("7")));
        await PollAsync(15);
        _tracker.Answers(ExportJob, new WatchedItemState(false, [], null, null));

        await PollAsync(30);
        _h.Restart();
        await PollAsync(45);

        Assert.Equal([null, new Watermark("7"), new Watermark("7")], _tracker.Reads.Select(r => Assert.Single(r).Watermark));
    }

    // ---- A tracker that cannot be asked ----

    [Fact]
    public async Task A_tracker_that_cannot_be_asked_changes_nothing_and_its_third_failed_read_raises_one_notice_naming_it()
    {
        var onPr = await ConfirmedOnPrAsync();
        var onItem = await ConfirmedOnWorkItemAsync();
        _tracker.Answers(ExportJob, new WatchedItemState(false, ["Active"], null, new Watermark("7")));
        await PollAsync(15);
        var before = (await _h.PlanAsync(onPr.Id), await _h.PlanAsync(onItem.Id));
        _tracker.ReadFailing = new SourceFailure(SourceFailureKind.Unreachable, "Azure DevOps cannot be reached");

        await PollAsync(30);
        await PollAsync(45);
        Assert.Empty(await NoticesAsync());
        await PollAsync(60);
        await PollAsync(75);

        Assert.Equal(before, (await _h.PlanAsync(onPr.Id), await _h.PlanAsync(onItem.Id)));
        var notice = Assert.Single(await NoticesAsync());
        Assert.Equal((SourceKey?)AdoTracker, notice.Source);
        var failing = Assert.Single((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal((AdoTracker, SourceFailureKind.Unreachable, 4), (failing.Source, failing.Kind, failing.ConsecutiveFailures));
        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        // The tracker's words in the title, its id behind "Details".
        Assert.StartsWith("Azure DevOps (example) cannot be read since ", shown.Title, StringComparison.Ordinal);
        Assert.Contains(FakeWorkTracker.TrackerId, shown.DeepDive, StringComparison.Ordinal);
        Assert.Equal(_t0.AddMinutes(30), shown.Since);
    }

    [Fact]
    public async Task While_one_tracker_cannot_be_asked_the_items_of_another_are_read_and_latch_as_usual()
    {
        var github = new FakeWorkTracker("github:example-gh", "https://github.com/example-gh/planning");
        var roadmap = new ResolvedReference(
            "github:example-gh", ReferenceKind.PullRequest, """{"owner":"example-gh","repository":"planning","number":12}""", "example-gh/planning#12", "Draft the roadmap");
        github.Claims("example-gh/planning#12", "n example-gh/planning 12").Finds("n example-gh/planning 12", roadmap);
        using var h = new CoreHarness(workTrackers: [_tracker, github]);
        var onAdo = await h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        var onGitHub = await h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Publish the roadmap", "example-gh/planning#12"));
        _tracker.ReadFailing = new SourceFailure(SourceFailureKind.Credentials, "Azure DevOps refused the PAT");
        _tracker.Completes(Ledger);
        github.Completes(roadmap);

        await h.PollAtAsync(_t0.AddMinutes(15));

        Assert.Equal(StepState.Due, Assert.Single((await h.PlanAsync(onGitHub.Id)).Steps).State);
        Assert.Equal(StepState.Pending, Assert.Single((await h.PlanAsync(onAdo.Id)).Steps).State);
        Assert.Equal([AdoTracker], (await h.App.GetStatusAsync(Ct)).FailingSources.Select(s => s.Source));
    }

    // A tracker whose read throws an error it did not foresee
    // fails alone, as one that answers "could not ask" does, and the rest of the poll goes on.
    [Fact]
    public async Task While_one_tracker_throws_an_error_it_did_not_foresee_another_trackers_items_latch_a_step_due_by_time_is_due_and_the_feeds_are_read()
    {
        var github = new FakeWorkTracker("github:example-gh", "https://github.com/example-gh/planning");
        var roadmap = new ResolvedReference(
            "github:example-gh", ReferenceKind.PullRequest, """{"owner":"example-gh","repository":"planning","number":12}""", "example-gh/planning#12", "Draft the roadmap");
        github.Claims("example-gh/planning#12", "n example-gh/planning 12").Finds("n example-gh/planning 12", roadmap);
        var feed = new ScriptedFeed("cc-sessions");
        using var h = new CoreHarness(feed: feed, workTrackers: [_tracker, github]);
        var onAdo = await h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        var onGitHub = await h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Publish the roadmap", "example-gh/planning#12"));
        var onDate = await h.ConfirmedAsync(Extracted.OnDate("Check the ingestion dashboard", new DateOnly(2026, 11, 4)));
        _tracker.ReadThrows = new InvalidOperationException("an error the adapter did not foresee");
        _tracker.Completes(Ledger);
        github.Completes(roadmap);

        await h.PollAtAsync(_t0.AddMinutes(15));

        Assert.Equal(StepState.Due, Assert.Single((await h.PlanAsync(onGitHub.Id)).Steps).State);
        Assert.Equal(StepState.Due, Assert.Single((await h.PlanAsync(onDate.Id)).Steps).State);
        Assert.Equal(StepState.Pending, Assert.Single((await h.PlanAsync(onAdo.Id)).Steps).State);
        var failing = Assert.Single((await h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal((AdoTracker, SourceFailureKind.FormatNotUnderstood), (failing.Source, failing.Kind));
        Assert.Contains("an error the adapter did not foresee", failing.Detail, StringComparison.Ordinal);
        Assert.Single(feed.Polls);
    }

    [Fact]
    public async Task On_recovery_what_happened_meanwhile_fires_once_and_the_notice_is_withdrawn()
    {
        var plan = await ConfirmedOnPrAsync();
        _tracker.ReadFailing = new SourceFailure(SourceFailureKind.Unreachable, "Azure DevOps cannot be reached");
        await PollAsync(15);
        await PollAsync(30);
        await PollAsync(45);
        Assert.Single(await NoticesAsync());

        _tracker.ReadFailing = null;
        _tracker.Completes(Ledger);
        await PollAsync(60);
        await PollAsync(75);

        Assert.Empty(await NoticesAsync());
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal(StepState.Due, (await OnlyStepAsync(plan)).State);
        Assert.Single((await _h.App.GetPlanAsync(plan.Id, Ct))!.History, e => e.Kind == PlanEventKind.StepDue);
    }

    // ---- What is read, and how often ----

    [Fact]
    public async Task Each_poll_asks_a_tracker_once_for_every_item_it_watches_and_a_tracker_with_nothing_watched_not_at_all()
    {
        var idle = new FakeWorkTracker("github:example-gh", "https://github.com/example-gh/planning");
        using var h = new CoreHarness(workTrackers: [_tracker, idle]);
        await h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        await h.ConfirmedAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));

        await h.PollAtAsync(_t0.AddMinutes(15));
        await h.PollAtAsync(_t0.AddMinutes(30));

        Assert.Equal([2, 2], _tracker.Reads.Select(r => r.Count));
        Assert.Empty(idle.Reads);
    }

    [Fact]
    public async Task A_plan_confirmed_in_shadow_mode_is_never_read_until_it_is_confirmed_again()
    {
        var candidate = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Plans.Update(
                candidate with { Status = PlanStatus.Confirmed, ConfirmedInShadowMode = true },
                new PlanEvent(candidate.Id, _t0, PlanEventKind.Confirmed, null, null));
            tx.Commit();
        }

        _tracker.Completes(Ledger);
        await PollAsync(15);
        Assert.Empty(_tracker.Reads);

        await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);
        await PollAsync(30);

        Assert.Single(_tracker.Reads);
        Assert.Equal(StepState.Due, (await OnlyStepAsync(candidate)).State);
    }

    // ---- The flyout ----

    [Fact]
    public async Task A_flyout_about_steps_due_on_a_pr_or_a_work_item_is_titled_by_what_it_reached()
    {
        await ConfirmedOnPrAsync();
        await ConfirmedOnWorkItemAsync();
        _tracker.Completes(Ledger);
        _tracker.Answers(ExportJob, new WatchedItemState(false, ["Closed"], null, new Watermark("8")));

        await PollAsync(15);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal(
            ["Closed: work item 4512 \"Split the export job\"", "Completed: PR 1301 \"Migrate the ledger\""],
            flyout.Decisions.Select(d => d.Title).Order(StringComparer.Ordinal));
    }
}
