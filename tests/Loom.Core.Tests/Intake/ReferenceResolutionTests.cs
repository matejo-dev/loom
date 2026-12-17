using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// A step's references resolved to a PR or work item: the work tracker claims the texts it would look up at the excerpt's origin, the core looks each distinct claim
/// up once and binds a claim that finds exactly one; anything else is kept as text and read as unresolved. The work
/// tracker is faked at the level of its meaning, its claims scripted by each test, so that no tracker's reference forms
/// are tested here (Azure DevOps's are in <c>AdoWorkTrackerTests</c>); the session feed, by a scripted feed that reports
/// the excerpt's origin.
/// </summary>
public sealed class ReferenceResolutionTests : IDisposable
{
    private const string Branch = "feature/migrate-ledger";
    private static readonly SourceKey Session = new("cc-session:s1");

    private static readonly ResolvedReference Adr =
        Resolved.Pr(7001, "ADR streams for the platform", project: "Architecture Board", repository: "platform docs").Resolved!;

    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;

    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;

    public ReferenceResolutionTests()
    {
        _h = new CoreHarness(feed: _feed, workTracker: _tracker);
        _tracker.Claims("PR 7001", "pr 7001").Finds("pr 7001", Adr);
        _tracker.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>The candidate made from one session excerpt written in <paramref name="origin"/>, read back.</summary>
    private async Task<Plan> FromSessionAsync(GitOrigin? origin, params ExtractedStep[] steps)
    {
        var excerpt = new SourceExcerpt(
            SourceKind.ClaudeSession, _h.Time.GetUtcNow().AddMinutes(-5), "Claude Code session s1",
            "[2026-11-04 10:25 +01:00] USER: " + Guid.NewGuid().ToString("N"), origin);
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w" + Guid.NewGuid().ToString("N")), excerpt)));
        _h.Extraction.Yields(Extracted.Plan(steps));
        await _h.App.RunPollAsync(Ct);
        return Assert.Single(await _h.App.ListCandidatesAsync(Ct), p => p.Source == Session);
    }

    private static StepReference OnlyReference(Plan plan) => Assert.Single(Assert.Single(plan.Steps).References);

    private static GitOrigin InOrders(string? branch = Branch) => new(FakeWorkTracker.OrdersRemote, branch);

    // ---- A claim that finds exactly one ----

    [Fact]
    public async Task A_reference_the_tracker_claims_and_finds_once_resolves_to_what_it_found_and_keeps_its_text()
    {
        var plan = await _h.CandidateAsync(Extracted.Manual("Answer the review", ExtractedAction.ChangeCode, "PR 7001", "work item 4512"));

        Assert.Equal(
            [new StepReference("PR 7001", Adr), new StepReference("work item 4512", ExportJob)],
            Assert.Single(plan.Steps).References);
    }

    [Fact]
    public async Task The_same_reference_in_several_steps_is_looked_up_once_and_resolved_in_each()
    {
        var plan = await _h.CandidateAsync(
            Extracted.When(ExtractedTrigger.PrCompleted, "Open the cleanup item", "PR 7001"),
            Extracted.Manual("Tell Anna", ExtractedAction.SendMessage, "PR 7001"));

        Assert.Equal(["pr 7001"], _tracker.Lookups);
        Assert.All(plan.Steps, s => Assert.Equal(Adr, Assert.Single(s.References).Resolved));
    }

    [Fact]
    public async Task Different_texts_with_equal_claims_are_looked_up_once_and_each_resolves_keeping_its_own_text()
    {
        _tracker.Claims("!7001", "pr 7001").Claims("Anna's ADR PR #7001", "pr 7001");

        var plan = await _h.CandidateAsync(
            Extracted.When(ExtractedTrigger.PrCompleted, "Open the cleanup item", "!7001"),
            Extracted.Manual("Tell Anna", ExtractedAction.SendMessage, "PR 7001", "Anna's ADR PR #7001"));

        Assert.Equal(["pr 7001"], _tracker.Lookups);
        Assert.Equal(
            [new StepReference("!7001", Adr), new StepReference("PR 7001", Adr), new StepReference("Anna's ADR PR #7001", Adr)],
            plan.Steps.SelectMany(s => s.References));
    }

    [Fact]
    public async Task Each_distinct_text_of_a_pasted_text_is_offered_to_the_tracker_once_with_no_origin()
    {
        await _h.CandidateAsync(
            Extracted.Manual("Answer the review", ExtractedAction.ChangeCode, "PR 7001", "Luca Moretti"),
            Extracted.Manual("Tell Luca", ExtractedAction.SendMessage, "Luca Moretti"));

        Assert.Equal(
            [("Luca Moretti", (GitOrigin?)null), ("PR 7001", null)],
            _tracker.ClaimsAsked.OrderBy(c => c.Text, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Each_distinct_text_of_a_session_is_offered_to_the_tracker_with_the_excerpts_origin()
    {
        _tracker.Claims("the PR", "branch").Finds("branch", Ledger);

        var plan = await FromSessionAsync(
            InOrders(),
            Extracted.When(ExtractedTrigger.PrCompleted, "Open the cleanup item", "the PR"),
            Extracted.Manual("Review Anna's ADR", ExtractedAction.ReviewPullRequest, "PR 7001", "the PR"));

        Assert.Equal(
            [("PR 7001", (GitOrigin?)InOrders()), ("the PR", InOrders())],
            _tracker.ClaimsAsked.OrderBy(c => c.Text, StringComparer.Ordinal));
        Assert.Equal([Ledger, Adr, Ledger], plan.Steps.SelectMany(s => s.References).Select(r => r.Resolved));
    }

    [Fact]
    public async Task A_retried_session_excerpt_resolves_from_the_origin_stored_with_it_after_a_restart()
    {
        _tracker.Claims("the PR", "branch").Finds("branch", Ledger);
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), new SourceExcerpt(
            SourceKind.ClaudeSession, _h.Time.GetUtcNow().AddMinutes(-5), "Claude Code session s1",
            "[2026-11-04 10:25 +01:00] USER: after the PR is merged I open the cleanup item", InOrders()))));
        _h.Extraction.Fails(ExtractionStatus.Malformed);
        await _h.App.RunPollAsync(Ct);
        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal(InOrders(), excerpt.Origin);

        _h.Restart();
        _h.Extraction.Yields(Extracted.Plan(Extracted.When(ExtractedTrigger.PrCompleted, "Open the cleanup item", "the PR")));
        var result = await _h.App.RetryExcerptAsync(excerpt.Id, Ct);

        var plan = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(Assert.IsType<PlanId>(result.Candidate), Ct)).Plan;
        Assert.Equal(Ledger, OnlyReference(plan).Resolved);
        Assert.Equal([("the PR", (GitOrigin?)InOrders())], _tracker.ClaimsAsked);
    }

    // ---- Anything else stays text ----

    [Theory]
    [InlineData("Luca Moretti")]
    [InlineData("the architecture sync")]
    [InlineData("7001")]
    public async Task A_reference_the_tracker_does_not_claim_keeps_its_text_is_unresolved_and_costs_no_lookup(string text)
    {
        var plan = await _h.CandidateAsync(Extracted.Manual("Follow up", ExtractedAction.Remind, text));

        Assert.Equal(new StepReference(text), OnlyReference(plan));
        Assert.Empty(_tracker.Lookups);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_claim_that_finds_none_or_several_resolves_nothing(int found)
    {
        _tracker.Claims("the migration PR", "branch")
            .Finds("branch", [.. Enumerable.Range(0, found).Select(i => Resolved.Pr(1301 + i, "Migrate the ledger, part " + (i + 1)).Resolved!)]);

        var plan = await FromSessionAsync(InOrders(), Extracted.When(ExtractedTrigger.PrCompleted, "Open the cleanup item", "the migration PR"));

        Assert.Equal(new StepReference("the migration PR"), OnlyReference(plan));
    }

    [Fact]
    public async Task A_tracker_that_cannot_be_asked_leaves_every_reference_unresolved_and_the_candidate_is_still_made()
    {
        _tracker.Failing = "Unreachable: the fake was told to fail";

        var plan = await _h.CandidateAsync(Extracted.Manual("Answer the review", ExtractedAction.ChangeCode, "PR 7001"));

        Assert.Null(OnlyReference(plan).Resolved);
        Assert.Equal(ExcerptStatus.Analysed, Assert.Single(await _h.App.ListExcerptsAsync(Ct)).Status);
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
    }

    [Fact]
    public async Task A_claim_that_could_not_be_asked_leaves_only_its_own_texts_unresolved()
    {
        _tracker.FailsOn("pr 7001");

        var plan = await _h.CandidateAsync(Extracted.Manual("Answer the review", ExtractedAction.ChangeCode, "PR 7001", "work item 4512"));

        Assert.Equal(
            [new StepReference("PR 7001"), new StepReference("work item 4512", ExportJob)],
            Assert.Single(plan.Steps).References);
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
    }

    [Fact]
    public async Task Without_a_work_tracker_every_reference_is_unresolved()
    {
        using var h = new CoreHarness();

        var plan = await h.CandidateAsync(Extracted.Manual("Answer the review", ExtractedAction.ChangeCode, "PR 7001"));

        Assert.Equal(new StepReference("PR 7001"), OnlyReference(plan));
    }

    // ---- What a resolution changes, and what it does not ----

    // A step waiting on its one resolved PR waits on it watched; the trigger keeps the
    // text it was extracted with, which names the PR by its display form and title.
    [Fact]
    public async Task A_step_waiting_on_a_resolved_pr_waits_on_it_watched_and_its_trigger_keeps_the_text_naming_the_pr_and_its_title()
    {
        _tracker.Claims("the migration PR", "branch").Finds("branch", Ledger);

        var plan = await FromSessionAsync(InOrders(), Extracted.When(ExtractedTrigger.PrCompleted, "Open the cleanup item", "the migration PR"));

        var trigger = Assert.IsType<PullRequestTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.Equal((Ledger, "PR 1301 \"Migrate the ledger\" is completed"), (trigger.Reference, trigger.Condition));
    }

    // The fake has no states for the work item's type here, so its step still waits on the user; the
    // watched case is in BindingAtExtractionTests.
    [Fact]
    public async Task A_step_waiting_on_a_resolved_work_item_names_it_by_its_display_form_and_title()
    {
        var plan = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));

        var trigger = Assert.IsType<UserAssertedTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.Equal("work item 4512 \"Split the export job\" reaches the expected state", trigger.Text);
    }

    [Fact]
    public async Task An_edit_keeps_the_resolution_of_an_unchanged_reference_and_leaves_new_text_unresolved()
    {
        _tracker.Claims("work item 4513", "wi 4513");
        var plan = await _h.CandidateAsync(Extracted.Manual("Answer the review", ExtractedAction.ChangeCode, "PR 7001", "work item 4512"));
        var claims = _tracker.ClaimsAsked.Count;
        var lookups = _tracker.Lookups.Count;

        var edited = await _h.App.EditCandidateAsync(
            plan.Id,
            new CandidateEdit([new StepChange(plan.Steps[0].Id, References: ["PR 7001", "work item 4513"])], []),
            Ct);

        Assert.Equal(
            [new StepReference("PR 7001", Adr), new StepReference("work item 4513")],
            Assert.Single(edited.Steps).References);
        Assert.Equal(claims, _tracker.ClaimsAsked.Count);
        Assert.Equal(lookups, _tracker.Lookups.Count);
    }

    [Fact]
    public async Task A_resolution_survives_a_restart()
    {
        var plan = await _h.CandidateAsync(Extracted.Manual("Answer the review", ExtractedAction.ChangeCode, "PR 7001", "Luca Moretti"));

        _h.Restart();

        var back = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).Plan;
        Assert.Equal([new StepReference("PR 7001", Adr), new StepReference("Luca Moretti")], back.Steps[0].References);
    }
}
