using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// The references of open plans: every read of a feed,
/// poll or baseline, is handed the resolved references of the work items that a pending step of a confirmed plan not in
/// shadow mode references or waits on, of every tracker, each once, so that the work item feed can add them to its
/// watched set. Which plans are open stays in the core; which items are the user's stays in the feed. The feed is
/// scripted, and the trackers are faked at the level of their meaning.
/// </summary>
public sealed class OpenPlanReferencesTests : IDisposable
{
    private const string PlanningRemote = "https://github.com/example-gh/planning";

    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;
    private static readonly ResolvedReference Retention = Resolved.WorkItem(4630, "Retention of the event store").Resolved!;
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference Roadmap = new(
        "github:example-gh", ReferenceKind.WorkItem, """{"owner":"example-gh","repository":"planning","number":14}""", "example-gh/planning#14", "Plan the Q1 study");

    private readonly FakeWorkTracker _ado = new();
    private readonly FakeWorkTracker _github = new("github:example-gh", PlanningRemote);
    private readonly ScriptedFeed _feed = new("ado-work-items");
    private readonly CoreHarness _h;

    public OpenPlanReferencesTests()
    {
        _h = new CoreHarness(feed: _feed, workTrackers: [_ado, _github]);
        _ado.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
        _ado.Claims("work item 4630", "wi 4630").Finds("wi 4630", Retention).HasStates(Retention, TypeStates.Bug);
        _ado.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        _github.Claims("example-gh/planning#14", "issue 14").Finds("issue 14", Roadmap);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>A step that stays pending once confirmed (it waits on a condition the user will tell about) and names <paramref name="references"/>.</summary>
    private static ExtractedStep Waiting(string description, params string[] references) =>
        new(ExtractedAction.Remind, ExtractedTrigger.Condition, ["Anna is back"], references, null, description);

    /// <summary>Runs one poll fifteen minutes on and returns the references of open plans its read of the feed was handed.</summary>
    private async Task<IReadOnlyList<ResolvedReference>> HandedAtNextPollAsync()
    {
        await _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));
        return _feed.References[^1];
    }

    private static void Same(IEnumerable<ResolvedReference> expected, IReadOnlyList<ResolvedReference> handed) =>
        Assert.Equal(
            expected.Select(r => r.Tracker + " " + r.Locator).Order(StringComparer.Ordinal),
            handed.Select(r => r.Tracker + " " + r.Locator).Order(StringComparer.Ordinal));

    [Fact]
    public async Task A_work_item_a_pending_step_of_a_confirmed_plan_references_is_handed_to_the_feed_at_the_next_poll()
    {
        await _h.ConfirmedAsync(Waiting("Ask Anna about the export split", "work item 4512"));

        var handed = await HandedAtNextPollAsync();

        Assert.Equal([ExportJob], handed);
    }

    [Fact]
    public async Task A_work_item_a_pending_step_waits_on_is_handed_though_the_step_does_not_reference_it()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnConditions("Release the export", "the retention is decided"));
        await _h.App.BindConditionAsync(new ConditionBinding(plan.Steps[0].Id, "the retention is decided", WorkItem: "work item 4630"), Ct);
        Assert.Empty((await _h.PlanAsync(plan.Id)).Steps[0].References);

        var handed = await HandedAtNextPollAsync();

        Assert.Equal([Retention], handed);
    }

    [Fact]
    public async Task Each_work_item_is_handed_once_however_many_steps_and_plans_reference_it_or_wait_on_it()
    {
        await _h.ConfirmedAsync(Waiting("Ask Anna about the export split", "work item 4512"), Waiting("Tell Luca", "work item 4512"));
        await _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));

        var handed = await HandedAtNextPollAsync();

        Assert.Equal([ExportJob], handed);
    }

    [Fact]
    public async Task The_work_items_of_every_tracker_are_handed_the_feed_keeps_those_of_its_own()
    {
        await _h.ConfirmedAsync(Waiting("Compare the export split with the roadmap", "work item 4512", "example-gh/planning#14"));

        var handed = await HandedAtNextPollAsync();

        Same([ExportJob, Roadmap], handed);
    }

    [Fact]
    public async Task A_pr_referenced_or_waited_on_is_not_handed_only_work_items_are()
    {
        await _h.ConfirmedAsync(Waiting("Check the migration against the export split", "PR 1301", "work item 4512"));
        await _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));

        var handed = await HandedAtNextPollAsync();

        Assert.Equal([ExportJob], handed);
    }

    [Fact]
    public async Task A_candidate_hands_nothing_until_it_is_confirmed()
    {
        await _h.CandidateAsync(Waiting("Ask Anna about the export split", "work item 4512"));
        await _h.ConfirmedAsync(Waiting("Ask about the retention", "work item 4630"));

        var handed = await HandedAtNextPollAsync();

        Assert.Equal([Retention], handed);
    }

    [Fact]
    public async Task A_plan_confirmed_in_shadow_mode_hands_nothing_until_it_is_confirmed_again()
    {
        var shadow = await ShadowPlanAsync(Waiting("Ask Anna about the export split", "work item 4512"));
        await _h.ConfirmedAsync(Waiting("Ask about the retention", "work item 4630"));
        Assert.Equal([Retention], await HandedAtNextPollAsync());

        await _h.App.ConfirmCandidateAsync(shadow.Id, null, Ct);
        var handed = await HandedAtNextPollAsync();

        Same([ExportJob, Retention], handed);
    }

    [Fact]
    public async Task A_step_done_or_dropped_hands_nothing_and_the_pending_steps_of_the_same_plan_still_do()
    {
        var plan = await _h.ConfirmedAsync(
            Waiting("Ask Anna about the export split", "work item 4512"),
            Waiting("Ask about the retention", "work item 4630"),
            Waiting("Compare with the roadmap", "example-gh/planning#14"));

        await _h.App.MarkStepDoneAsync(plan.Steps[0].Id, Ct);
        await _h.App.DropStepAsync(plan.Steps[1].Id, Ct);
        var handed = await HandedAtNextPollAsync();

        Assert.Equal([Roadmap], handed);
    }

    [Fact]
    public async Task The_baseline_is_handed_them_too()
    {
        await _h.ConfirmedAsync(Waiting("Ask Anna about the export split", "work item 4512"));

        await _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));

        Assert.Equal([0], _feed.Baselines);
        Assert.Equal([ExportJob], _feed.References[0]);
    }

    // As the migration leaves such a plan (see ShadowPlanTests).
    private async Task<Plan> ShadowPlanAsync(params ExtractedStep[] steps)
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
