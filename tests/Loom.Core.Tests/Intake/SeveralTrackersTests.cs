using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// References resolved over more than one work tracker: the home tracker, the one whose repository the excerpt was written in, answers first; otherwise exactly one
/// match among the other trackers that claim the text resolves it; a tracker that could not be asked, at home or among
/// the others, leaves the text unresolved, because the match it might hold cannot be ruled out. Both trackers are faked
/// at the level of their meaning, their claims scripted by each test: which forms each tracker claims is tested in its
/// adapter's contract tests, not here.
/// </summary>
public sealed class SeveralTrackersTests : IDisposable
{
    private const string PlanningRemote = "https://github.com/example-gh/planning";
    private static readonly SourceKey Session = new("cc-session:s1");

    // Azure DevOps, tracking the orders repository, and GitHub, tracking the planning repository.
    private readonly FakeWorkTracker _ado = new();
    private readonly FakeWorkTracker _github = new("github:example-gh", PlanningRemote);
    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly CoreHarness _h;

    public SeveralTrackersTests() => _h = new CoreHarness(feed: _feed, workTrackers: [_ado, _github]);

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static readonly ResolvedReference AdoPr7101 = Resolved.Pr(7101, "Retry the export writer").Resolved!;
    private static readonly ResolvedReference AdoPr12 = Resolved.Pr(12, "An old orders PR").Resolved!;

    private static ResolvedReference GitHub(int number, string title, ReferenceKind kind = ReferenceKind.WorkItem) =>
        new("github:example-gh", kind, $$"""{"owner":"example-gh","repository":"planning","number":{{number}}}""", $"example-gh/planning#{number}", title);

    /// <summary>The candidate made from one session excerpt written at <paramref name="origin"/>, read back.</summary>
    private async Task<Plan> FromSessionAsync(GitOrigin? origin, params string[] references)
    {
        var excerpt = new SourceExcerpt(
            SourceKind.ClaudeSession, _h.Time.GetUtcNow().AddMinutes(-5), "Claude Code session s1",
            "[2026-11-04 10:25 +01:00] USER: " + Guid.NewGuid().ToString("N"), origin);
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w" + Guid.NewGuid().ToString("N")), excerpt)));
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Follow up", ExtractedAction.Remind, references)));
        await _h.App.RunPollAsync(Ct);
        return Assert.Single(await _h.App.ListCandidatesAsync(Ct), p => p.Source == Session);
    }

    private static IReadOnlyList<StepReference> References(Plan plan) => Assert.Single(plan.Steps).References;

    private static GitOrigin InPlanning() => new(PlanningRemote, "main");

    private static GitOrigin InOrders() => new(FakeWorkTracker.OrdersRemote, "main");

    // ---- Rule 1: the home tracker answers first ----

    [Fact]
    public async Task A_bare_number_in_a_repository_of_the_home_tracker_resolves_there_and_carries_that_trackers_id()
    {
        var issue = GitHub(14, "Plan the Q1 study");
        _github.Claims("#14", "gh 14").Finds("gh 14", issue);

        var plan = await FromSessionAsync(InPlanning(), "#14");

        var reference = Assert.Single(References(plan));
        Assert.Equal(new StepReference("#14", issue), reference);
        Assert.Equal("github:example-gh", reference.Resolved!.Tracker);
    }

    [Fact]
    public async Task When_the_home_tracker_finds_the_text_another_tracker_that_claims_it_is_not_asked()
    {
        // "PR 12" in the planning repository, which has a PR 12; Azure DevOps claims "PR 12" too, and has one.
        var pr12 = GitHub(12, "Draft the roadmap", ReferenceKind.PullRequest);
        _github.Claims("PR 12", "gh 12").Finds("gh 12", pr12);
        _ado.Claims("PR 12", "pr 12").Finds("pr 12", AdoPr12);

        var plan = await FromSessionAsync(InPlanning(), "PR 12");

        Assert.Equal(pr12, Assert.Single(References(plan)).Resolved);
        Assert.Empty(_ado.Lookups);
    }

    [Fact]
    public async Task When_the_home_tracker_finds_nothing_the_one_other_tracker_that_finds_it_resolves_it()
    {
        // "PR 7101" in the planning repository, which has no PR 7101; Azure DevOps has it.
        _github.Claims("PR 7101", "gh 7101").Finds("gh 7101");
        _ado.Claims("PR 7101", "pr 7101").Finds("pr 7101", AdoPr7101);

        var plan = await FromSessionAsync(InPlanning(), "PR 7101");

        Assert.Equal(AdoPr7101, Assert.Single(References(plan)).Resolved);
    }

    [Fact]
    public async Task The_home_tracker_is_the_one_tracking_the_excerpts_repository_whatever_the_order_of_registration()
    {
        // In the orders repository Azure DevOps is home: its match wins over GitHub's, although GitHub claims the text too.
        _ado.Claims("PR 12", "pr 12").Finds("pr 12", AdoPr12);
        _github.Claims("PR 12", "gh 12").Finds("gh 12", GitHub(12, "Draft the roadmap", ReferenceKind.PullRequest));

        var plan = await FromSessionAsync(InOrders(), "PR 12");

        Assert.Equal(AdoPr12, Assert.Single(References(plan)).Resolved);
        Assert.Empty(_github.Lookups);
    }

    // ---- Rule 3: home could not be asked, or is ambiguous ----

    [Fact]
    public async Task When_the_home_tracker_could_not_be_asked_the_text_stays_unresolved_and_no_other_tracker_is_asked()
    {
        _github.Claims("PR 7101", "gh 7101").FailsOn("gh 7101");
        _ado.Claims("PR 7101", "pr 7101").Finds("pr 7101", AdoPr7101);

        var plan = await FromSessionAsync(InPlanning(), "PR 7101");

        Assert.Equal(new StepReference("PR 7101"), Assert.Single(References(plan)));
        Assert.Empty(_ado.Lookups);
    }

    [Fact]
    public async Task When_the_home_tracker_finds_several_the_text_stays_unresolved_and_no_other_tracker_is_asked()
    {
        // The text may name any of the home tracker's matches; another tracker's single match does not settle which.
        _github.Claims("the roadmap PR", "gh branch").Finds("gh branch", GitHub(12, "Roadmap, part 1", ReferenceKind.PullRequest), GitHub(13, "Roadmap, part 2", ReferenceKind.PullRequest));
        _ado.Claims("the roadmap PR", "ado branch").Finds("ado branch", AdoPr12);

        var plan = await FromSessionAsync(InPlanning(), "the roadmap PR");

        Assert.Equal(new StepReference("the roadmap PR"), Assert.Single(References(plan)));
        Assert.Empty(_ado.Lookups);
    }

    // ---- Rule 2: among the other trackers, exactly one match ----

    [Fact]
    public async Task With_no_home_tracker_the_one_tracker_whose_claim_finds_the_text_resolves_it()
    {
        var issue = GitHub(14, "Plan the Q1 study");
        _github.Claims("example-gh/planning#14", "gh 14").Finds("gh 14", issue);
        _ado.Claims("example-gh/planning#14", "wi 14").Finds("wi 14");

        var plan = await _h.CandidateAsync(Extracted.Manual("Follow up", ExtractedAction.Remind, "example-gh/planning#14"));

        Assert.Equal(issue, Assert.Single(References(plan)).Resolved);
    }

    [Fact]
    public async Task An_origin_no_tracker_tracks_has_no_home_and_the_other_trackers_answer_by_rule_two()
    {
        _ado.Claims("PR 7101", "pr 7101").Finds("pr 7101", AdoPr7101);
        _github.Claims("PR 7101", "gh 7101").Finds("gh 7101");

        var plan = await FromSessionAsync(new GitOrigin("https://gitlab.example.org/team/notes.git", "main"), "PR 7101");

        Assert.Equal(AdoPr7101, Assert.Single(References(plan)).Resolved);
    }

    [Fact]
    public async Task Two_trackers_that_each_find_the_text_leave_it_unresolved()
    {
        _ado.Claims("PR 12", "pr 12").Finds("pr 12", AdoPr12);
        _github.Claims("PR 12", "gh 12").Finds("gh 12", GitHub(12, "Draft the roadmap", ReferenceKind.PullRequest));

        var plan = await _h.CandidateAsync(Extracted.Manual("Follow up", ExtractedAction.Remind, "PR 12"));

        Assert.Equal(new StepReference("PR 12"), Assert.Single(References(plan)));
    }

    [Fact]
    public async Task One_other_tracker_that_finds_several_leaves_the_text_unresolved_even_when_no_other_finds_any()
    {
        _ado.Claims("the roadmap PR", "ado branch").Finds("ado branch", AdoPr12, AdoPr7101);
        _github.Claims("the roadmap PR", "gh branch").Finds("gh branch");

        var plan = await _h.CandidateAsync(Extracted.Manual("Follow up", ExtractedAction.Remind, "the roadmap PR"));

        Assert.Equal(new StepReference("the roadmap PR"), Assert.Single(References(plan)));
    }

    // ---- Rule 4: another claiming tracker that could not be asked ----

    [Fact]
    public async Task One_tracker_that_finds_the_text_while_another_claiming_tracker_could_not_be_asked_leaves_it_unresolved()
    {
        _ado.Claims("PR 12", "pr 12").Finds("pr 12", AdoPr12);
        _github.Claims("PR 12", "gh 12").FailsOn("gh 12");

        var plan = await _h.CandidateAsync(Extracted.Manual("Follow up", ExtractedAction.Remind, "PR 12"));

        Assert.Equal(new StepReference("PR 12"), Assert.Single(References(plan)));
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
    }

    [Fact]
    public async Task A_tracker_that_could_not_be_asked_does_not_block_a_text_it_does_not_claim()
    {
        _ado.Claims("PR 7101", "pr 7101").Finds("pr 7101", AdoPr7101);
        _github.Claims("#14", "gh 14").FailsOn("gh 14");

        var plan = await FromSessionAsync(InPlanning(), "PR 7101", "#14");

        Assert.Equal([new StepReference("PR 7101", AdoPr7101), new StepReference("#14")], References(plan));
    }

    // ---- What each tracker is asked ----

    [Fact]
    public async Task A_text_no_tracker_claims_stays_text_and_costs_no_lookup()
    {
        var plan = await FromSessionAsync(InPlanning(), "the architecture sync");

        Assert.Equal(new StepReference("the architecture sync"), Assert.Single(References(plan)));
        Assert.Empty(_ado.Lookups);
        Assert.Empty(_github.Lookups);
    }

    [Fact]
    public async Task Every_tracker_is_offered_each_distinct_text_with_the_excerpts_origin_and_looks_each_of_its_claims_up_once()
    {
        _github.Claims("#14", "gh 14").Claims("example-gh/planning#14", "gh 14").Finds("gh 14", GitHub(14, "Plan the Q1 study"));

        await FromSessionAsync(InPlanning(), "#14", "example-gh/planning#14", "#14");

        Assert.Equal(
            [("#14", (GitOrigin?)InPlanning()), ("example-gh/planning#14", InPlanning())],
            _ado.ClaimsAsked.OrderBy(c => c.Text, StringComparer.Ordinal));
        Assert.Equal(_ado.ClaimsAsked.OrderBy(c => c.Text, StringComparer.Ordinal), _github.ClaimsAsked.OrderBy(c => c.Text, StringComparer.Ordinal));
        Assert.Equal(["gh 14"], _github.Lookups);
    }

    [Fact]
    public async Task A_reference_resolved_on_a_second_tracker_survives_a_restart_with_its_tracker()
    {
        var issue = GitHub(14, "Plan the Q1 study");
        _github.Claims("#14", "gh 14").Finds("gh 14", issue);
        var plan = await FromSessionAsync(InPlanning(), "#14");

        _h.Restart();

        var back = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).Plan;
        Assert.Equal(new StepReference("#14", issue), Assert.Single(References(back)));
    }
}
