using System.Net;
using System.Text;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.Ado;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The contract of the PR feed. The shape cases run in two modes: over the
/// recorded fixtures under <c>Ado/Fixtures</c>, hand-written in the shape of the service's responses, and
/// against the fake ADO the scenario tests use, seeded with the same pull requests (<see cref="AdoSample"/>), so that the
/// fake cannot drift from the fixtures. The other cases, failures included, run against the fake. No case calls ADO.
/// </summary>
public sealed class AdoPullRequestFeedTests
{
    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key1301 = AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Billing", "billing-service", 1301);
    private static readonly SourceKey Key1402 = AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Platform", "platform-docs", 1402);
    private static readonly SourceKey Key1450 = AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Billing", "billing-service", 1450);

    private static readonly string Thread1301Code =
        "Thread on /src/Ledger/LedgerMigration.cs, line 42 (status: Resolved)\n"
        + "[2026-11-04 09:05 +01:00] Luca Moretti: Rename tmp to subtotal.\n"
        + "[2026-11-04 09:20 +01:00] Dario Conti: Done.";

    private static readonly string Thread1301General =
        "Thread on the pull request (status: Active)\n"
        + "[2026-11-04 09:10 +01:00] Luca Moretti: The cleanup of LEDGER_OLD should not be in this PR. Can you open a work item for it after the merge?\n"
        + "[2026-11-04 09:25 +01:00] Dario Conti: Agreed, I will open the work item once this is merged.";

    private static readonly string Thread1301Views =
        "Thread on /src/Ledger/LedgerViews.sql, lines 10-12 (status: Closed)\n"
        + $"[2026-11-04 09:30 +01:00] Anna Ferri: @Dario Conti please check the rollback script. @<{AdoSample.StrangerId}> FYI.";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));

    public enum Mode
    {
        Recorded,
        Fake,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AdoPullRequestFeed Feed(HttpMessageHandler handler, string? pat = FakeAdo.DefaultPat) =>
        new(new AdoPullRequestOptions(AdoSample.Organization, pat, Zone), () => new HttpClient(handler, disposeHandler: false), _time);

    private static IReadOnlyList<SourceExcerpt> Excerpts(FeedPoll poll, SourceKey source) =>
        [.. poll.Sources.Where(s => s.Source == source).SelectMany(s => s.Excerpts)];

    private static SourcePoll Read(FeedPoll poll, SourceKey source) => Assert.Single(poll.Sources, s => s.Source == source);

    /// <summary>The watermarks the core would hand the next poll: those before, replaced by those this poll returned.</summary>
    private static Dictionary<SourceKey, Watermark> After(FeedPoll poll, Dictionary<SourceKey, Watermark>? before = null)
    {
        var after = new Dictionary<SourceKey, Watermark>(before ?? []);
        foreach (var source in poll.Sources)
        {
            if (source.Watermark is { } watermark)
            {
                after[source.Source] = watermark;
            }
        }

        return after;
    }

    /// <summary>The PR world of a shape case, in the mode asked: its handler, and how PR 1301 grows.</summary>
    private static (HttpMessageHandler Handler, Action Grow) World(Mode mode)
    {
        if (mode == Mode.Recorded)
        {
            var recorded = new RecordedAdo();
            return (recorded, () => recorded.Use("threads-1301.json", "threads-1301-grown.json"));
        }

        var ado = new FakeAdo();
        var (pr1301, _, _) = AdoSample.Seed(ado);
        return (ado, () => AdoSample.Grow(pr1301));
    }

    private static (FakeAdo Ado, FakePullRequest Pr1301, FakePullRequest Pr1402) Fake()
    {
        var ado = new FakeAdo();
        var (pr1301, pr1402, _) = AdoSample.Seed(ado);
        return (ado, pr1301, pr1402);
    }

    // ---- The feed's name in plain words ----

    [Fact]
    public void A_notice_names_the_feed_azure_devops_pull_requests()
    {
        var feed = Feed(new FakeAdo());

        Assert.Equal(("ado-prs", "Azure DevOps pull requests"), (feed.Name.Value, feed.DisplayName));
    }

    [Fact]
    public async Task Each_pr_read_is_named_in_plain_words_by_its_number()
    {
        var (ado, _, _) = Fake();

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Equal("Azure DevOps pull request 1301", Read(poll, Key1301).DisplayName);
    }

    // ---- Shape cases, recorded and against the fake ----

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Only_prs_the_user_created_or_reviews_in_person_are_read_never_one_reviewed_only_through_a_group(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Null(poll.Failure);
        Assert.Equal(
            [Key1301.Value, Key1402.Value],
            poll.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(poll.Sources.SelectMany(s => s.Excerpts), e => e.Text.Contains("GROUP-ONLY", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_pr_read_from_its_start_is_its_description_then_its_threads_each_with_its_file_status_and_timed_comments(Mode mode)
    {
        var (handler, _) = World(mode);

        var excerpt = Assert.Single(Excerpts(await Feed(handler).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct), Key1301));

        // The system thread, the deleted comment and the deleted thread are left out; a mention of someone the PR knows is
        // written with the name, one of a stranger as ADO stores it.
        Assert.Equal(
            "Description of the pull request:\n" + AdoSample.Description1301 + "\n\n"
            + Thread1301Code + "\n\n" + Thread1301General + "\n\n" + Thread1301Views,
            excerpt.Text);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_excerpt_is_a_pr_review_dated_by_its_latest_comment_whose_context_names_the_pr_its_author_and_the_users_part(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        var authored = Assert.Single(Excerpts(poll, Key1301));
        Assert.Equal(SourceKind.PrReview, authored.Kind);
        Assert.Equal(AdoSample.At(8, 30), authored.Timestamp);
        Assert.Equal("Pull request 1301 'Migrate the ledger tables' in Billing/billing-service, author Dario Conti, the user is author", authored.Context);
        var reviewed = Assert.Single(Excerpts(poll, Key1402));
        Assert.Equal(AdoSample.At(8, 45), reviewed.Timestamp);
        Assert.Equal("Pull request 1402 'ADR-021: tenant isolation' in Platform/platform-docs, author Anna Ferri, the user is reviewer", reviewed.Context);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_description_sent_is_the_whole_one_not_the_400_characters_a_listing_shows(Mode mode)
    {
        var (handler, _) = World(mode);

        var excerpt = Assert.Single(Excerpts(await Feed(handler).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct), Key1402));

        Assert.StartsWith("Description of the pull request:\n" + AdoSample.Description1402 + "\n\n", excerpt.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Only_threads_changed_after_the_watermark_are_sent_each_whole_and_an_unchanged_pr_is_absent(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);
        var since = After(await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct));

        grow();
        var poll = await feed.PollAsync(since, [], Ct);

        Assert.DoesNotContain(poll.Sources, s => s.Source == Key1402);
        var excerpt = Assert.Single(Excerpts(poll, Key1301));
        Assert.Equal(
            Thread1301General + "\n[2026-11-04 10:00 +01:00] Luca Moretti: Thanks. Add the two legacy views to that work item too.\n\n"
            + "Thread on the pull request (status: Active)\n"
            + "[2026-11-04 10:05 +01:00] Anna Ferri: After the merge, will someone update the runbook?\n"
            + "[2026-11-04 10:10 +01:00] Dario Conti: Yes, I will update the runbook after the merge.",
            excerpt.Text);
        Assert.Equal(AdoSample.At(9, 10), excerpt.Timestamp);
        Assert.NotEqual(since[Key1301], Read(poll, Key1301).Watermark);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_baseline_places_every_pr_read_at_its_current_threads_and_description_with_no_excerpt(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);

        var baseline = await feed.BaselineAsync([], Ct);

        Assert.Null(baseline.Failure);
        Assert.Equal([Key1301.Value, Key1402.Value], baseline.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.All(baseline.Sources, s =>
        {
            Assert.Empty(s.Excerpts);
            Assert.Null(s.Failure);
            Assert.NotNull(s.Watermark);
        });

        var since = After(baseline);
        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);

        grow();
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key1301));
        Assert.DoesNotContain("Description of the pull request", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Rename tmp to subtotal", excerpt.Text, StringComparison.Ordinal);
        Assert.Contains("Yes, I will update the runbook after the merge.", excerpt.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Each_excerpt_names_the_pr_it_is_on_as_its_tracker_resolves_it_and_the_comments_the_user_wrote_in_it_as_written(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);

        var first = await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        var authored = Assert.Single(Excerpts(first, Key1301));
        Assert.Equal(
            new ResolvedReference("ado:example", ReferenceKind.PullRequest, Resolved.PrLocator("Billing", "billing-service", 1301), "PR 1301", "Migrate the ledger tables"),
            authored.Item);
        Assert.Equal(["Done.", "Agreed, I will open the work item once this is merged."], authored.UserComments);
        var reviewed = Assert.Single(Excerpts(first, Key1402));
        Assert.Equal(
            new ResolvedReference("ado:example", ReferenceKind.PullRequest, Resolved.PrLocator("Platform", "platform-docs", 1402), "PR 1402", "ADR-021: tenant isolation"),
            reviewed.Item);
        Assert.Equal(["Yes, I will review it on Friday."], reviewed.UserComments);

        // A later read reports the user's comments of the threads it sends, each thread whole.
        grow();
        var grown = Assert.Single(Excerpts(await feed.PollAsync(After(first), [], Ct), Key1301));
        Assert.Equal(["Agreed, I will open the work item once this is merged.", "Yes, I will update the runbook after the merge."], grown.UserComments);
    }

    // ---- Against the fake ----

    [Fact]
    public async Task A_comment_of_the_user_on_several_lines_is_reported_whole_and_the_pr_is_the_one_the_work_tracker_resolves_from_its_number()
    {
        var ado = new FakeAdo();
        ado.PullRequest(1700, "Billing", "billing-service", "Tidy the ledger client", AdoPerson.Dario, AdoSample.At(7, 0))
            .Thread(AdoSample.At(8, 0))
            .Comment(AdoPerson.Luca, AdoSample.At(8, 0), "Can you reply to the board?")
            .Comment(AdoPerson.Dario, AdoSample.At(8, 5), "First line of the reply.\r\nSecond line of the reply.");
        var tracker = new AdoWorkTracker(
            new AdoPullRequestOptions(AdoSample.Organization, FakeAdo.DefaultPat, Zone), () => new HttpClient(ado, disposeHandler: false), _time);

        var excerpt = Assert.Single(Excerpts(
            await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct),
            AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Billing", "billing-service", 1700)));
        var lookup = await tracker.LookUpAsync(Assert.IsType<WorkClaim>(tracker.Claim("PR 1700", null)), Ct);

        Assert.Equal(["First line of the reply.\nSecond line of the reply."], excerpt.UserComments);
        Assert.Contains("Dario Conti: First line of the reply.\nSecond line of the reply.", excerpt.Text, StringComparison.Ordinal);
        Assert.Equal(Assert.Single(lookup.Found), excerpt.Item);
    }

    [Fact]
    public async Task Thread_times_are_compared_as_instants_not_as_the_strings_ado_writes()
    {
        // ADO writes zero to three decimals: "08:00:00.5Z" sorts before "08:00:00Z" as a string, yet comes after it.
        var ado = new FakeAdo();
        var pr = ado.PullRequest(1700, "Billing", "billing-service", "Tidy the ledger client", AdoPerson.Dario, AdoSample.At(7, 0));
        var thread = pr.Thread(AdoSample.At(8, 0)).Comment(AdoPerson.Luca, AdoSample.At(8, 0), "Can the timeout be shorter?");
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct));

        thread.Comment(AdoPerson.Dario, AdoSample.At(8, 0).AddMilliseconds(500), "HALF-SECOND-LATER yes, I will shorten it.");
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), AdoPullRequestFeed.SourceOf("example", "Billing", "billing-service", 1700)));

        Assert.Contains("HALF-SECOND-LATER", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_thread_whose_status_changed_is_sent_again_whole_with_its_new_status()
    {
        var (ado, pr1301, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct));

        pr1301.Threads.Single(t => t.Id == 130103).SetStatus("fixed", AdoSample.At(9, 0));
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key1301));

        Assert.Equal(Thread1301General.Replace("(status: Active)", "(status: Resolved)", StringComparison.Ordinal), excerpt.Text);
    }

    [Fact]
    public async Task A_changed_description_is_sent_alone_once_and_an_unchanged_one_never_again()
    {
        var (ado, pr1301, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct));

        pr1301.Description = "Moves LEDGER to the new schema. The cleanup of LEDGER_OLD now happens in this PR.";
        var changed = await feed.PollAsync(since, [], Ct);
        var excerpt = Assert.Single(Excerpts(changed, Key1301));
        since = After(changed, since);

        Assert.Equal("Description of the pull request:\n" + pr1301.Description, excerpt.Text);
        Assert.Equal("Pull request 1301 'Migrate the ledger tables' in Billing/billing-service, author Dario Conti, the user is author", excerpt.Context);
        Assert.Equal(_time.GetUtcNow(), excerpt.Timestamp);
        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);
    }

    [Fact]
    public async Task A_pr_that_enters_the_set_after_the_baseline_is_read_from_its_start()
    {
        var (ado, _, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.BaselineAsync([], Ct));

        var newer = ado.PullRequest(1510, "Billing", "billing-service", "Retry policy for the export job", AdoPerson.Luca, AdoSample.At(10, 0), "Adds retries.")
            .Reviewer(AdoPerson.Dario);
        newer.Thread(AdoSample.At(10, 5)).Comment(AdoPerson.Luca, AdoSample.At(10, 5), "Can you check the backoff before Friday?");
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), AdoPullRequestFeed.SourceOf("example", "Billing", "billing-service", 1510)));

        Assert.Equal(
            "Description of the pull request:\nAdds retries.\n\nThread on the pull request (status: Active)\n"
            + "[2026-11-04 11:05 +01:00] Luca Moretti: Can you check the backoff before Friday?",
            excerpt.Text);
    }

    [Fact]
    public async Task A_pr_the_user_is_added_to_as_a_reviewer_after_the_baseline_is_read_from_its_start()
    {
        var ado = new FakeAdo();
        var (_, _, pr1450) = AdoSample.Seed(ado);
        var feed = Feed(ado);
        var since = After(await feed.BaselineAsync([], Ct));

        pr1450.Reviewer(AdoPerson.Dario);
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key1450));

        Assert.Contains("[2026-11-04 09:50 +01:00] Sara Galli: GROUP-ONLY please review the pricing rules.", excerpt.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("abandoned")]
    [InlineData("reviewer removed")]
    public async Task A_pr_that_leaves_the_set_is_read_once_more_by_id_then_never_again(string how)
    {
        var (ado, _, pr1402) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct));

        // Follow-ups are often written when the PR is completed.
        pr1402.Threads[0].Comment(AdoPerson.Anna, AdoSample.At(11, 0), "Merged. Dario, please open the follow-up for the threat model.");
        _ = how == "reviewer removed" ? pr1402.RemoveReviewer(AdoPerson.Dario) : pr1402;
        pr1402.Status = how == "reviewer removed" ? "active" : how;
        var last = await feed.PollAsync(since, [], Ct);
        since = After(last, since);

        Assert.Contains("Merged. Dario, please open the follow-up", Assert.Single(Excerpts(last, Key1402)).Text, StringComparison.Ordinal);
        var asked = ado.Requests.Count;
        pr1402.Threads[0].Comment(AdoPerson.Anna, AdoSample.At(11, 30), "AFTER-THE-LAST-READ one more thing.");
        var after = await feed.PollAsync(since, [], Ct);

        Assert.DoesNotContain(after.Sources, s => s.Source == Key1402);
        Assert.DoesNotContain(ado.Requests.Skip(asked), r => r.Uri.AbsolutePath.Contains("/pullRequests/1402", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_closed_pr_back_in_the_set_is_read_from_where_its_last_read_stopped()
    {
        var (ado, _, pr1402) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct));
        pr1402.Status = "abandoned";
        since = After(await feed.PollAsync(since, [], Ct), since);
        since = After(await feed.PollAsync(since, [], Ct), since);

        pr1402.Threads[0].Comment(AdoPerson.Anna, AdoSample.At(11, 0), "WHILE-CLOSED reopening this, the section changed.");
        pr1402.Status = "active";
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key1402));

        Assert.Contains("WHILE-CLOSED", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Description of the pull request", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_last_read_answered_not_found_closes_the_pr_with_no_excerpt_and_no_failure()
    {
        var (ado, _, pr1402) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct));

        pr1402.Status = "completed";
        ado.Fail("/pullRequests/1402", HttpStatusCode.NotFound);
        var last = await feed.PollAsync(since, [], Ct);
        var read = Read(last, Key1402);
        since = After(last, since);

        Assert.Null(read.Failure);
        Assert.Empty(read.Excerpts);
        Assert.NotNull(read.Watermark);
        var asked = ado.Requests.Count;
        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);
        Assert.DoesNotContain(ado.Requests.Skip(asked), r => r.Uri.AbsolutePath.Contains("/pullRequests/1402", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_pr_with_a_long_review_is_sent_as_several_excerpts_cut_between_threads_none_over_the_budget_and_none_lost()
    {
        var ado = new FakeAdo();
        var pr = ado.PullRequest(1600, "Billing", "billing-service", "Rewrite the invoice engine", AdoPerson.Dario, AdoSample.At(7, 0), "Rewrites the invoice engine.");
        var budget = AdoPullRequestFeed.ExcerptTokenBudget * AdoPullRequestFeed.CharactersPerToken;
        for (var i = 0; i < 40; i++)
        {
            pr.Thread(AdoSample.At(8, i)).Comment(AdoPerson.Luca, AdoSample.At(8, i), $"REMARK-{i:D2} " + new string('r', 2000));
        }

        // One thread longer than the budget on its own: sent whole, alone.
        pr.Thread(AdoSample.At(9, 0)).Comment(AdoPerson.Luca, AdoSample.At(9, 0), "HUGE " + new string('h', budget + 100));

        var excerpts = Excerpts(await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct), AdoPullRequestFeed.SourceOf("example", "Billing", "billing-service", 1600));

        Assert.True(excerpts.Count >= 4, $"expected several excerpts, got {excerpts.Count}");
        Assert.StartsWith("Description of the pull request:\nRewrites the invoice engine.", excerpts[0].Text, StringComparison.Ordinal);
        Assert.Single(excerpts, e => e.Text.Contains("Description of the pull request", StringComparison.Ordinal));
        var huge = Assert.Single(excerpts, e => e.Text.Contains("HUGE ", StringComparison.Ordinal));
        Assert.StartsWith("Thread on the pull request", huge.Text, StringComparison.Ordinal);
        Assert.Equal(1, huge.Text.Split("Thread on the pull request").Length - 1);
        Assert.All(excerpts.Where(e => e != huge), e => Assert.True(e.Text.Length <= budget, $"an excerpt of {e.Text.Length} characters"));
        var remarks = excerpts.SelectMany(e => System.Text.RegularExpressions.Regex.Matches(e.Text, @"REMARK-\d\d").Select(m => m.Value)).ToList();
        Assert.Equal(Enumerable.Range(0, 40).Select(i => $"REMARK-{i:D2}"), remarks);
    }

    [Fact]
    public async Task Every_pr_of_a_listing_longer_than_one_page_is_read()
    {
        var ado = new FakeAdo();
        for (var id = 2000; id < 2150; id++)
        {
            ado.PullRequest(id, "Billing", "billing-service", $"Change {id}", AdoPerson.Dario, AdoSample.At(7, 0), $"PAGED-{id}");
        }

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Equal(150, poll.Sources.Count(s => s.Excerpts.Count > 0));
    }

    // The reviewer search may list PRs the user reviews only through a group, which loom
    // leaves out. A full page of them adds nothing to the PRs read, yet it is not ADO ignoring $skip: the next page is read.
    [Fact]
    public async Task A_full_page_of_prs_reviewed_only_through_a_group_does_not_end_the_listing_and_a_pr_on_the_next_page_is_read()
    {
        var ado = new FakeAdo();
        for (var id = 3100; id < 3100 + AdoPullRequestFeed.PageSize; id++)
        {
            ado.PullRequest(id, "Billing", "billing-service", $"Group review {id}", AdoPerson.Sara, AdoSample.At(7, 0), $"GROUP-ONLY-{id}")
                .GroupReviewer(AdoSample.BillingReviewers, userInGroup: true);
        }

        // ADO lists the newest first: this one comes on the second page.
        ado.PullRequest(3000, "Billing", "billing-service", "Retry policy", AdoPerson.Sara, AdoSample.At(7, 0), "IN-PERSON review the retries.")
            .Reviewer(AdoPerson.Dario);

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Null(poll.Failure);
        var key3000 = AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Billing", "billing-service", 3000);
        Assert.Contains(poll.Sources, s => s.Source == key3000);
        Assert.DoesNotContain(poll.Sources.SelectMany(s => s.Excerpts), e => e.Text.Contains("GROUP-ONLY", StringComparison.Ordinal));
    }

    // A listing that ignores $skip answers the same full page again, and the
    // listing ends there instead of asking for it for ever.
    [Fact]
    public async Task A_listing_that_ignores_skip_ends_after_the_page_it_repeats()
    {
        var ado = new FakeAdo();
        for (var id = 2000; id < 2150; id++)
        {
            ado.PullRequest(id, "Billing", "billing-service", $"Change {id}", AdoPerson.Dario, AdoSample.At(7, 0), $"PAGED-{id}");
        }

        var poll = await Feed(new SkipIgnored(ado)).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Null(poll.Failure);
        Assert.Equal(AdoPullRequestFeed.PageSize, poll.Sources.Count(s => s.Excerpts.Count > 0));
        Assert.InRange(ado.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/_apis/git/pullrequests", StringComparison.OrdinalIgnoreCase)), 2, 4);
    }

    [Fact]
    public async Task Every_request_is_a_read_with_the_pat_as_basic_authentication_an_empty_user_and_no_sign_in_redirect()
    {
        var (ado, _, _) = Fake();

        await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.NotEmpty(ado.Requests);
        var basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + FakeAdo.DefaultPat));
        Assert.All(ado.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal(basic, r.Authorization);
            Assert.Equal("Suppress", r.FedAuthRedirect);
            Assert.Equal("https", r.Uri.Scheme);
            Assert.Equal("dev.azure.com", r.Uri.Host);
            Assert.Contains("api-version=7.1", r.Uri.Query, StringComparison.Ordinal);
        });
    }

    // ---- Failures, against the fake ----

    [Fact]
    public async Task Without_a_pat_every_read_is_not_available_and_ado_is_never_called()
    {
        var (ado, _, _) = Fake();
        var feed = Feed(ado, pat: null);

        var poll = await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);
        var baseline = await feed.BaselineAsync([], Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, poll.Failure?.Kind);
        Assert.Equal(SourceFailureKind.NotAvailable, baseline.Failure?.Kind);
        Assert.Contains("AdoPat", poll.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(ado.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_listing_refused_fails_the_whole_feed_on_credentials_without_the_pat_in_the_detail(HttpStatusCode status)
    {
        var (ado, _, _) = Fake();
        ado.Fail("/_apis/git/pullrequests", status);

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
        Assert.DoesNotContain(FakeAdo.DefaultPat, poll.Failure!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_pat_fails_the_whole_feed_on_credentials()
    {
        var (ado, _, _) = Fake();

        var poll = await Feed(ado, pat: "a-wrong-pat-1111111111111111111111111111111111111111").PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
        Assert.DoesNotContain("a-wrong-pat", poll.Failure!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_page_instead_of_json_is_a_credentials_failure()
    {
        // Without X-TFS-FedAuthRedirect: Suppress, ADO answers a wrong PAT with 203 and an HTML sign-in page.
        var (ado, _, _) = Fake();
        ado.Respond("/_apis/connectionData", int.MaxValue, () => new HttpResponseMessage(HttpStatusCode.NonAuthoritativeInformation)
        {
            Content = new StringContent("<html><head><title>Azure DevOps Services | Sign In</title></head></html>", Encoding.UTF8, "text/html"),
        });

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
    }

    [Fact]
    public async Task A_listing_of_an_unknown_shape_fails_the_whole_feed_as_format_not_understood()
    {
        var (ado, _, _) = Fake();
        ado.Answer("/_apis/git/pullrequests", """{"items":[{"pullRequestId":"not a number"}]}""");

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, poll.Failure?.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, SourceFailureKind.NotFound)]
    [InlineData(HttpStatusCode.Forbidden, SourceFailureKind.Credentials)]
    public async Task One_pr_that_cannot_be_read_fails_alone_and_the_others_are_read(HttpStatusCode status, SourceFailureKind kind)
    {
        var (ado, _, _) = Fake();
        ado.Fail("/pullRequests/1301/threads", status);

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Null(poll.Failure);
        var failed = Read(poll, Key1301);
        Assert.Equal(kind, failed.Failure?.Kind);
        Assert.Null(failed.Watermark);
        Assert.Single(Excerpts(poll, Key1402));
    }

    [Fact]
    public async Task Threads_of_an_unknown_shape_fail_their_pr_as_format_not_understood()
    {
        var (ado, _, _) = Fake();
        ado.Answer("/pullRequests/1301/threads", """{"value":[{"id":130101,"comments":"not a list","lastUpdatedDate":"yesterday"}],"count":1}""");

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, Read(poll, Key1301).Failure?.Kind);
        Assert.Single(Excerpts(poll, Key1402));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_busy_or_failing_service_is_asked_twice_then_the_pr_is_unreachable(HttpStatusCode status)
    {
        var (ado, _, _) = Fake();
        ado.Fail("/pullRequests/1301/threads", status);

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Equal(SourceFailureKind.Unreachable, Read(poll, Key1301).Failure?.Kind);
        Assert.Equal(2, ado.RequestsTo("/pullRequests/1301/threads").Count);
        Assert.Single(Excerpts(poll, Key1402));
    }

    [Fact]
    public async Task A_retry_after_is_waited_for_on_the_injected_clock_before_the_one_retry()
    {
        var (ado, _, _) = Fake();
        ado.Fail("/pullRequests/1301/threads", HttpStatusCode.TooManyRequests, times: 1, retryAfter: "30");

        var polling = Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);
        await RequestsSeenAsync(ado, "/pullRequests/1301/threads", 1, polling);
        _time.Advance(TimeSpan.FromSeconds(29));
        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);

        Assert.False(polling.IsCompleted, "the poll ended before the Retry-After had passed");
        Assert.Single(ado.RequestsTo("/pullRequests/1301/threads"));
        _time.Advance(TimeSpan.FromSeconds(1));
        var poll = await polling.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);

        Assert.Equal(2, ado.RequestsTo("/pullRequests/1301/threads").Count);
        Assert.Null(Read(poll, Key1301).Failure);
        Assert.Single(Excerpts(poll, Key1301));
    }

    [Fact]
    public async Task A_retry_after_longer_than_a_minute_is_not_waited_for_and_the_pr_is_unreachable_until_the_next_poll()
    {
        var (ado, _, _) = Fake();
        ado.Fail("/pullRequests/1301/threads", HttpStatusCode.TooManyRequests, times: 1, retryAfter: "3600");

        var poll = await Feed(ado).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct).WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);

        Assert.Equal(SourceFailureKind.Unreachable, Read(poll, Key1301).Failure?.Kind);
        Assert.Single(ado.RequestsTo("/pullRequests/1301/threads"));
    }

    // ---- A baseline that cannot read a PR ----

    [Fact]
    public async Task A_pr_that_cannot_be_read_at_the_baseline_is_placed_at_the_baseline_time_and_the_others_at_their_current_position()
    {
        var (ado, _, _) = Fake();
        ado.Fail("/pullRequests/1402/threads", HttpStatusCode.InternalServerError);
        var feed = Feed(ado);

        var baseline = await feed.BaselineAsync([], Ct);

        Assert.Null(baseline.Failure);
        Assert.Equal([Key1301.Value, Key1402.Value], baseline.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.All(baseline.Sources, s =>
        {
            Assert.Empty(s.Excerpts);
            Assert.Null(s.Failure);
            Assert.NotNull(s.Watermark);
        });
    }

    [Fact]
    public async Task A_pr_that_could_not_be_read_at_the_baseline_has_its_threads_updated_after_the_baseline_read_and_none_before()
    {
        var (ado, _, pr1402) = Fake();
        ado.Fail("/pullRequests/1402/threads", HttpStatusCode.InternalServerError, times: 2);
        var feed = Feed(ado);
        var since = After(await feed.BaselineAsync([], Ct));

        // The baseline ran at 12:00; the existing thread was last updated at 08:45, the new one at 12:30.
        pr1402.Thread(AdoSample.At(12, 30)).Comment(AdoPerson.Luca, AdoSample.At(12, 30), "AFTER-THE-BASELINE is the threat model linked?");
        var poll = await feed.PollAsync(since, [], Ct);

        Assert.DoesNotContain(poll.Sources, s => s.Source == Key1301);
        var excerpt = Assert.Single(Excerpts(poll, Key1402));
        Assert.Equal(
            "Thread on the pull request (status: Active)\n[2026-11-04 13:30 +01:00] Luca Moretti: AFTER-THE-BASELINE is the threat model linked?",
            excerpt.Text);
    }

    [Fact]
    public async Task A_pr_that_could_not_be_read_at_the_baseline_has_its_description_recorded_unsent_at_its_first_read_and_sent_once_it_changes()
    {
        var (ado, _, pr1402) = Fake();
        ado.Fail("/pullRequests/1402", HttpStatusCode.NotFound, times: 1);
        var feed = Feed(ado);
        var since = After(await feed.BaselineAsync([], Ct));

        var first = await feed.PollAsync(since, [], Ct);
        var read = Read(first, Key1402);
        Assert.Empty(read.Excerpts);
        Assert.NotNull(read.Watermark);
        since = After(first, since);
        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);

        pr1402.Description = "CHANGED-DESCRIPTION Tenants are isolated by database from now on.";
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key1402));

        Assert.Equal("Description of the pull request:\n" + pr1402.Description, excerpt.Text);
    }

    [Theory]
    [InlineData("/_apis/connectionData")]
    [InlineData("/_apis/git/pullrequests")]
    public async Task A_baseline_that_cannot_know_which_prs_to_read_fails_whole_and_places_none(string path)
    {
        var (ado, _, _) = Fake();
        ado.Fail(path, HttpStatusCode.InternalServerError);

        var baseline = await Feed(ado).BaselineAsync([], Ct);

        Assert.Empty(baseline.Sources);
        Assert.Equal(SourceFailureKind.Unreachable, baseline.Failure?.Kind);
    }

    /// <summary>
    /// Waits, in real time and with a bound, until the fake has seen <paramref name="count"/> requests to a path or the
    /// poll has ended, whichever comes first, so that a poll that fails at once never makes the test hang.
    /// </summary>
    private static async Task RequestsSeenAsync(FakeAdo ado, string path, int count, Task polling)
    {
        var deadline = TimeProvider.System.GetTimestamp() + (10 * TimeProvider.System.TimestampFrequency);
        while (ado.RequestsTo(path).Count < count && !polling.IsCompleted && TimeProvider.System.GetTimestamp() < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Ct);
        }
    }

    [Fact]
    public void The_web_page_of_a_pr_this_feed_reports_is_its_azure_devops_page_and_a_key_it_did_not_write_has_none()
    {
        var feed = Feed(new FakeAdo());

        Assert.Equal("https://dev.azure.com/example/Billing/_git/billing-service/pullrequest/1301", feed.WebUrl(Key1301));
        Assert.Equal(
            "https://dev.azure.com/example/Architecture%20Board/_git/platform%20docs/pullrequest/7001",
            feed.WebUrl(AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Architecture Board", "platform docs", 7001)));
        Assert.Null(feed.WebUrl(AdoPullRequestFeed.SourceOf("other", "Billing", "billing-service", 1301)));
        Assert.Null(feed.WebUrl(AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Billing", 4630)));
        Assert.Null(feed.WebUrl(feed.Name));
    }

    [Fact]
    public void The_folder_of_a_pr_this_feed_reports_is_its_repository_and_a_key_it_did_not_write_has_none()
    {
        var feed = Feed(new FakeAdo());

        Assert.Equal("billing-service", feed.Folder(Key1301, string.Empty));
        Assert.Equal(
            "platform docs",
            feed.Folder(AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Architecture Board", "platform docs", 7001), string.Empty));
        Assert.Null(feed.Folder(AdoPullRequestFeed.SourceOf("other", "Billing", "billing-service", 1301), string.Empty));
        Assert.Null(feed.Folder(AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Billing", 4630), string.Empty));
        Assert.Null(feed.Folder(feed.Name, string.Empty));
    }

    /// <summary>The fake ADO behind a listing that ignores <c>$skip</c>: every listing request is answered from its first page.</summary>
    private sealed class SkipIgnored(FakeAdo ado) : DelegatingHandler(ado)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/_apis/git/pullrequests", StringComparison.OrdinalIgnoreCase))
            {
                request.RequestUri = new Uri(System.Text.RegularExpressions.Regex.Replace(uri.AbsoluteUri, @"([?&])\$skip=[0-9]+&?", "$1"));
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
