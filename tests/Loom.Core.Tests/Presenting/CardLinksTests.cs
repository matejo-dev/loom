using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// Links on the cards: every PR or work item a card names that loom resolved is a link to
/// its tracker's web page, and so is the card's source when it is a PR or a work item. The page is written by the tracker's
/// registration and the feed from what is stored, never guessed by the core; a reference loom did not resolve stays text.
/// </summary>
public sealed class CardLinksTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;
    private static readonly SourceKey PrThread = new("ado-pr:example/Platform/orders/1301");

    private readonly FakeWorkTracker _tracker = new();
    private readonly ScriptedFeed _feed = new("ado-prs")
    {
        WebUrls = source => source == PrThread ? "https://dev.azure.example/Platform/_git/orders/pullrequest/1301" : null,
    };

    private readonly CoreHarness _h;

    public CardLinksTests()
    {
        _h = new CoreHarness(feed: _feed, workTracker: _tracker);
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        _tracker.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
        _tracker.Claims("PR 1399", "pr 1399").Finds("pr 1399");
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task Each_step_of_a_candidates_card_links_the_prs_and_work_items_loom_resolved_in_the_order_of_its_references()
    {
        _h.Extraction.Yields(Extracted.Plan(
            Extracted.Manual("Check the export against the ledger", ExtractedAction.Remind, "work item 4512", "Luca Moretti", "PR 1399", "PR 1301"),
            Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"),
            Extracted.Manual("Write the ADR")));
        await _h.App.AddSourceTextAsync("Text with references", Ct);

        var card = Assert.Single(await DigestCandidatesAsync());

        Assert.Equal(
            [("work item 4512", "https://work.example/work%20item%204512"), ("PR 1301", "https://work.example/PR%201301")],
            card.Steps[0].Links.Select(l => (l.Text, l.Url)));
        Assert.Equal([("PR 1301", "https://work.example/PR%201301")], card.Steps[1].Links.Select(l => (l.Text, l.Url)));
        Assert.Empty(card.Steps[2].Links);
        Assert.Null(card.SourceUrl);
    }

    [Fact]
    public async Task A_pr_a_step_waits_on_is_a_link_even_when_the_step_does_not_reference_it()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.OnConditions("Drop LEDGER_OLD", "the migration is merged")));
        var candidate = Assert.IsType<PlanId>((await _h.App.AddSourceTextAsync("Text with a condition", Ct)).Candidate);
        var step = (await _h.PlanAsync(candidate)).Steps[0].Id;
        await _h.App.EditCandidateAsync(
            candidate, new CandidateEdit([], [], [new ConditionBinding(step, "the migration is merged", PullRequest: "PR 1301")]), Ct);

        var card = Assert.Single(await DigestCandidatesAsync());

        Assert.Equal("when PR 1301 is completed", card.Steps[0].When);
        Assert.Equal([("PR 1301", "https://work.example/PR%201301")], card.Steps[0].Links.Select(l => (l.Text, l.Url)));
    }

    [Fact]
    public async Task A_reference_resolved_by_a_tracker_that_writes_no_page_or_is_no_longer_registered_stays_text()
    {
        var noPage = new FakeWorkTracker { WebUrls = _ => null };
        var other = new FakeWorkTracker("ado:other", "https://dev.azure.com/other/Platform/_git/orders");
        noPage.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        other.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob with { Tracker = "ado:gone" });
        using var h = new CoreHarness(workTrackers: [noPage, other]);
        h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Review the ledger PR", ExtractedAction.ReviewPullRequest, "PR 1301", "work item 4512")));
        var candidate = Assert.IsType<PlanId>((await h.App.AddSourceTextAsync("Text", Ct)).Candidate);
        Assert.All((await h.PlanAsync(candidate)).Steps[0].References, r => Assert.NotNull(r.Resolved));

        h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        var card = Assert.Single(Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await h.FlyoutAsync()).Digest).Candidates);

        Assert.Empty(card.Steps[0].Links);
    }

    [Fact]
    public async Task The_source_of_a_card_is_a_link_when_its_feed_writes_a_page_for_it_on_the_candidates_card_and_on_its_decisions()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            PrThread,
            new Watermark("w1"),
            new SourceExcerpt(SourceKind.PrReview, _h.Time.GetUtcNow().AddMinutes(-5), "Azure DevOps pull request 1301, thread 7", "Dario: I will drop LEDGER_OLD on Thursday."))));
        _h.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Drop LEDGER_OLD", Thursday)));
        await _h.App.RunPollAsync(Ct);

        var card = Assert.Single(await DigestCandidatesAsync());
        Assert.Equal("https://dev.azure.example/Platform/_git/orders/pullrequest/1301", card.SourceUrl);

        await _h.App.AnswerCandidateAsync(card.Id, CandidateOptionKind.Confirm, Ct);
        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday).AddMinutes(1));
        var due = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal("https://dev.azure.example/Platform/_git/orders/pullrequest/1301", due.SourceUrl);
        Assert.Empty(Assert.Single(due.Steps).Links);
    }

    // The candidates' cards of the digest at Thursday's start of day.
    private async Task<IReadOnlyList<FlyoutCandidate>> DigestCandidatesAsync()
    {
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        return Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest).Candidates;
    }
}
