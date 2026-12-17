using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.GitHub;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The contract of the GitHub PR feed: it reads GitHub PRs as the Azure DevOps
/// feed reads ADO PRs. Every case runs against the fake GitHub the scenario tests use, seeded with
/// <see cref="GitHubSample"/>; its shapes follow GitHub's documentation. The PR of the fixtures runs over the files and against this fake in
/// <see cref="GitHubRecordedPullRequestTests"/>. No case calls GitHub.
/// </summary>
public sealed class GitHubPullRequestFeedTests : IDisposable
{
    private const string Owner = GitHubSample.Owner;

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key21 = GitHubPullRequestFeed.SourceOf(Owner, "billing-service", 21);
    private static readonly SourceKey Key7 = GitHubPullRequestFeed.SourceOf(Owner, "platform-docs", 7);
    private static readonly SourceKey Key30 = GitHubPullRequestFeed.SourceOf(Owner, "billing-service", 30);

    private static readonly string Thread21Code =
        "Thread on src/Ledger/LedgerMigration.cs, line 42\n"
        + "[2026-11-04 09:05 +01:00] luca-moretti: Rename tmp to subtotal.\n"
        + "[2026-11-04 09:20 +01:00] dario-conti: Done.";

    private static readonly string Thread21Views =
        "Thread on src/Ledger/LedgerViews.sql, lines 10-12\n"
        + "[2026-11-04 09:30 +01:00] anna-ferri: @dario-conti please check the rollback script.";

    private static readonly string Thread21Runbook =
        "Thread on docs/runbook.md\n"
        + "[2026-11-04 09:32 +01:00] luca-moretti: The runbook needs a section on the migration.";

    private static readonly string Conversation21 =
        "Conversation on the pull request\n"
        + "[2026-11-04 09:10 +01:00] luca-moretti: The cleanup of LEDGER_OLD should not be in this PR. Can you open an issue for it after the merge?\n"
        + "[2026-11-04 09:25 +01:00] dario-conti: Agreed, I will open the issue once this is merged.";

    private static readonly string Review21 =
        "Review by luca-moretti (changes requested)\n"
        + "[2026-11-04 09:15 +01:00] luca-moretti: Two remarks before this can go in.";

    // The three reads whose positions a watermark holds, as it names them.
    private static readonly string[] Reads = ["reviewComments", "conversation", "reviews"];

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new();
    private readonly FakeGitHubItem _pr21;
    private readonly FakeGitHubItem _pr7;

    public GitHubPullRequestFeedTests()
    {
        (_pr21, _pr7, _) = GitHubSample.Seed(_github);
    }

    public void Dispose() => _github.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<SourceKey, Watermark> Nothing => [];

    private GitHubPullRequestFeed Feed(string? token = FakeGitHub.DefaultToken) =>
        new(new GitHubOptions(Owner, token), Zone, () => new HttpClient(_github, disposeHandler: false), _time);

    private GitHubPullRequestFeed Feed(HttpMessageHandler handler) =>
        new(new GitHubOptions(Owner, FakeGitHub.DefaultToken), Zone, () => new HttpClient(handler, disposeHandler: false), _time);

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

    /// <summary>
    /// The watermark in the shape written before the three reads each had a position: one position, the latest of the three reads', as
    /// <c>lastUpdated</c>, with the description's hash and whether the PR is closed.
    /// </summary>
    private static Watermark OnePosition(Watermark watermark)
    {
        var mark = System.Text.Json.Nodes.JsonNode.Parse(watermark.Value)!.AsObject();
        var latest = Reads
            .Select(read => mark[read]?.GetValue<DateTimeOffset>())
            .Max();
        var old = new System.Text.Json.Nodes.JsonObject
        {
            ["lastUpdated"] = latest,
            ["descriptionHash"] = mark["descriptionHash"]?.DeepClone(),
            ["closed"] = mark["closed"]?.DeepClone(),
        };
        return new Watermark(old.ToJsonString());
    }

    private static string Q(FakeGitHubRequest request) =>
        Uri.UnescapeDataString(Regex.Match(request.Uri.Query, "[?&]q=([^&]*)").Groups[1].Value.Replace('+', ' '));

    // ---- The feed's name in plain words ----

    [Fact]
    public void A_notice_names_the_feed_github_pull_requests_of_its_owner()
    {
        var feed = Feed();

        Assert.Equal(("github-prs:example-gh", "GitHub pull requests of example-gh"), (feed.Name.Value, feed.DisplayName));
    }

    [Fact]
    public async Task Each_pr_read_is_named_in_plain_words_by_its_repository_and_number()
    {
        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Equal("GitHub pull request billing-service#21", Read(poll, Key21).DisplayName);
    }

    // ---- Which PRs, and what one holds ----

    [Fact]
    public void The_feed_is_named_after_its_owner_and_each_pr_is_a_source_named_after_its_repository_and_number()
    {
        Assert.Equal("github-prs:example-gh", Feed().Name.Value);
        Assert.Equal("github-pr:example-gh/billing-service/21", Key21.Value);
    }

    [Fact]
    public async Task Only_open_prs_of_the_owner_that_the_user_created_was_asked_to_review_in_person_or_already_reviewed_are_read()
    {
        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Null(poll.Failure);
        Assert.Equal(
            [Key21.Value, Key30.Value, Key7.Value],
            poll.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        var texts = poll.Sources.SelectMany(s => s.Excerpts).Select(e => e.Text).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("TEAM-ONLY", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("CLOSED-PR", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("ISSUE-NOT-PR", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("OTHER-OWNER", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_poll_asks_who_the_user_is_once_and_runs_three_searches_with_the_in_person_review_qualifier_never_the_team_one()
    {
        await Feed().PollAsync(Nothing, [], Ct);

        Assert.Single(_github.Requests, r => r.Uri.AbsolutePath == "/user");
        var searches = _github.RequestsTo("/search/issues");
        Assert.Equal(
            [
                "is:pr is:open org:example-gh author:@me",
                "is:pr is:open org:example-gh reviewed-by:@me",
                "is:pr is:open org:example-gh user-review-requested:@me",
            ],
            searches.Select(Q).Order(StringComparer.Ordinal));
        Assert.All(searches, r => Assert.Contains("per_page=100", r.Uri.Query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pr_read_from_its_start_is_its_description_its_review_threads_its_conversation_then_its_reviews()
    {
        var excerpt = Assert.Single(Excerpts(await Feed().PollAsync(Nothing, [], Ct), Key21));

        // Bots' comments, the bare approval and the pending review are left out; the description's CRLF become LF; no
        // thread says it is resolved, because GitHub's REST API does not say it.
        Assert.Equal(
            "Description of the pull request:\n" + GitHubSample.Description21Text + "\n\n"
            + Thread21Code + "\n\n" + Thread21Views + "\n\n" + Thread21Runbook + "\n\n" + Conversation21 + "\n\n" + Review21,
            excerpt.Text);
    }

    [Fact]
    public async Task The_excerpt_is_a_pr_review_dated_by_its_latest_comment_naming_the_pr_and_the_users_part_with_the_repository_as_its_origin()
    {
        var poll = await Feed().PollAsync(Nothing, [], Ct);

        var authored = Assert.Single(Excerpts(poll, Key21));
        Assert.Equal(SourceKind.PrReview, authored.Kind);
        Assert.Equal(GitHubSample.At(8, 32), authored.Timestamp);
        Assert.Equal(TimeSpan.FromHours(1), authored.Timestamp.Offset);
        Assert.Equal("Pull request example-gh/billing-service#21 'Migrate the ledger tables', author dario-conti, the user (login dario-conti) is the author", authored.Context);
        Assert.Equal(new GitOrigin("https://github.com/example-gh/billing-service", null), authored.Origin);

        var reviewed = Assert.Single(Excerpts(poll, Key7));
        Assert.Equal(GitHubSample.At(8, 45), reviewed.Timestamp);
        Assert.Equal("Pull request example-gh/platform-docs#7 'ADR-021: tenant isolation', author anna-ferri, the user (login dario-conti) is the reviewer", reviewed.Context);
        Assert.Equal(new GitOrigin("https://github.com/example-gh/platform-docs", null), reviewed.Origin);
    }

    [Fact]
    public async Task A_pr_the_user_already_reviewed_is_read_with_its_review_although_github_dropped_the_request()
    {
        var excerpt = Assert.Single(Excerpts(await Feed().PollAsync(Nothing, [], Ct), Key30));

        Assert.Equal(
            "Description of the pull request:\nAdds retries.\n\n"
            + "Review by dario-conti (commented)\n[2026-11-04 09:50 +01:00] dario-conti: REVIEWED-BEFORE Looks fine apart from the retry count.",
            excerpt.Text);
        Assert.EndsWith("the user (login dario-conti) is the reviewer", excerpt.Context, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_excerpt_names_the_pr_it_is_on_as_the_tracker_resolves_it_and_the_comments_and_review_bodies_the_user_wrote_in_it()
    {
        var poll = await Feed().PollAsync(Nothing, [], Ct);
        var tracker = new GitHubWorkTracker(new GitHubOptions(Owner, FakeGitHub.DefaultToken), () => new HttpClient(_github, disposeHandler: false), _time);
        var lookup = await tracker.LookUpAsync(Assert.IsType<WorkClaim>(tracker.Claim("example-gh/billing-service#21", null)), Ct);

        var authored = Assert.Single(Excerpts(poll, Key21));
        Assert.Equal(
            new ResolvedReference(
                "github:example-gh", ReferenceKind.PullRequest, """{"owner":"example-gh","repository":"billing-service","number":21}""",
                "example-gh/billing-service#21", "Migrate the ledger tables"),
            authored.Item);
        Assert.Equal(Assert.Single(lookup.Found), authored.Item);

        // In the order of the text: a review thread's reply, then the conversation; others' comments and bots' are not the user's.
        Assert.Equal(["Done.", "Agreed, I will open the issue once this is merged."], authored.UserComments);
        Assert.Equal(["Yes, I will review it on Friday."], Assert.Single(Excerpts(poll, Key7)).UserComments);
        Assert.Equal(["REVIEWED-BEFORE Looks fine apart from the retry count."], Assert.Single(Excerpts(poll, Key30)).UserComments);
    }

    // ---- What changed since the watermark ----

    [Fact]
    public async Task Only_threads_conversation_comments_and_reviews_changed_after_the_watermark_are_sent_and_an_unchanged_pr_is_absent()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));

        GitHubSample.Grow(_pr21);
        var poll = await feed.PollAsync(since, [], Ct);

        Assert.DoesNotContain(poll.Sources, s => s.Source == Key7 || s.Source == Key30);
        var excerpt = Assert.Single(Excerpts(poll, Key21));

        // The changed thread is sent whole; the conversation brings the comments before its new ones as context.
        Assert.Equal(
            Thread21Code + "\n[2026-11-04 10:00 +01:00] luca-moretti: Thanks. Also drop the two legacy views.\n\n"
            + Conversation21 + "\n"
            + "[2026-11-04 10:05 +01:00] anna-ferri: After the merge, will someone update the runbook?\n"
            + "[2026-11-04 10:10 +01:00] dario-conti: Yes, I will update the runbook after the merge.\n\n"
            + "Review by anna-ferri (commented)\n[2026-11-04 10:12 +01:00] anna-ferri: RUNBOOK-REVIEW the runbook section is missing.",
            excerpt.Text);
        Assert.Equal(GitHubSample.At(9, 12), excerpt.Timestamp);
        Assert.NotEqual(since[Key21], Read(poll, Key21).Watermark);
        Assert.Empty((await feed.PollAsync(After(poll, since), [], Ct)).Sources);
    }

    // A PR is read in four calls, one after the other. A review submitted between the read
    // of the review comments and the read of the reviews is seen by the second and not by the first; its inline comments,
    // written before it was submitted, must still be sent at the next poll.
    [Fact]
    public async Task Inline_comments_of_a_review_submitted_while_a_poll_read_the_pr_are_sent_at_the_next_poll()
    {
        var during = new DuringRead(_github);
        var feed = Feed(during);
        var since = After(await feed.PollAsync(Nothing, [], Ct));
        during.Before("/billing-service/pulls/21/reviews", () =>
        {
            _pr21.ReviewThread("src/Ledger/LedgerReport.cs", line: 7)
                .Comment(GitHubSample.Anna, GitHubSample.At(10, 0), "INLINE-REMARK the report still reads LEDGER_OLD.");
            _pr21.Review(GitHubSample.Anna, "COMMENTED", GitHubSample.At(10, 0).AddSeconds(5));
        });

        var read = await feed.PollAsync(since, [], Ct);
        var next = await feed.PollAsync(After(read, since), [], Ct);

        Assert.Contains(_pr21.ReviewThreads, t => t.Path == "src/Ledger/LedgerReport.cs");
        Assert.Contains(
            Excerpts(read, Key21).Concat(Excerpts(next, Key21)),
            e => e.Text.Contains("INLINE-REMARK the report still reads LEDGER_OLD.", StringComparison.Ordinal));
    }

    // The same cause on the conversation: a comment written after the conversation was
    // read, and before a review submitted later was read, must still be sent at the next poll.
    [Fact]
    public async Task A_conversation_comment_written_while_a_poll_read_the_pr_is_sent_at_the_next_poll_even_after_a_later_review()
    {
        var during = new DuringRead(_github);
        var feed = Feed(during);
        var since = After(await feed.PollAsync(Nothing, [], Ct));
        during.Before("/billing-service/pulls/21/reviews", () =>
        {
            _pr21.Comment(GitHubSample.Anna, GitHubSample.At(10, 0), "LATE-COMMENT can you also drop the old view?");
            _pr21.Review(GitHubSample.Anna, "COMMENTED", GitHubSample.At(10, 0).AddSeconds(5));
        });

        var read = await feed.PollAsync(since, [], Ct);
        var next = await feed.PollAsync(After(read, since), [], Ct);

        Assert.Contains(_pr21.Conversation, c => c.Body.StartsWith("LATE-COMMENT", StringComparison.Ordinal));
        Assert.Contains(
            Excerpts(read, Key21).Concat(Excerpts(next, Key21)),
            e => e.Text.Contains("LATE-COMMENT can you also drop the old view?", StringComparison.Ordinal));
    }

    // A read position in the older form holds one instant, the
    // latest update of all three reads; it is read as each read's position, so that no PR is read again from its start.
    [Fact]
    public async Task A_read_position_written_before_the_per_read_positions_is_read_as_each_reads_and_no_pr_is_read_again()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));
        var written = since.ToDictionary(s => s.Key, s => OnePosition(s.Value));

        Assert.Empty((await feed.PollAsync(written, [], Ct)).Sources);
    }

    // The other way round: a watermark with three positions still
    // holds lastUpdated, the latest of them, so that an older daemon reading this watermark keeps a
    // position and does not read every open PR again from its start.
    [Fact]
    public async Task A_read_position_also_keeps_the_latest_of_its_three_positions_as_one_instant()
    {
        var watermark = Assert.NotNull(Read(await Feed().PollAsync(Nothing, [], Ct), Key21).Watermark);

        var mark = System.Text.Json.Nodes.JsonNode.Parse(watermark.Value)!.AsObject();
        var latest = Reads.Select(read => mark[read]?.GetValue<DateTimeOffset>()).Max();
        Assert.NotNull(latest);
        Assert.Equal(latest, mark["lastUpdated"]?.GetValue<DateTimeOffset>());
    }

    [Fact]
    public async Task A_thread_with_an_edited_comment_is_sent_again_whole_with_the_new_text()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));

        _pr21.ReviewThreads[1].Comments[0].Edit("@dario-conti please check the rollback script and the views.", GitHubSample.At(9, 0));
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key21));

        Assert.Equal(
            "Thread on src/Ledger/LedgerViews.sql, lines 10-12\n"
            + "[2026-11-04 09:30 +01:00] anna-ferri: @dario-conti please check the rollback script and the views.",
            excerpt.Text);
    }

    [Fact]
    public async Task Conversation_comments_are_asked_since_the_watermark_and_come_with_at_most_the_four_comments_before_them()
    {
        var repository = _github.Repository(Owner, "long-talk");
        var pr = repository.PullRequest(40, "Long discussion", "feature/talk");
        for (var i = 1; i <= 6; i++)
        {
            pr.Comment(GitHubSample.Luca, GitHubSample.At(8, i), $"EARLIER-{i}");
        }

        var key = GitHubPullRequestFeed.SourceOf(Owner, "long-talk", 40);
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));
        Assert.DoesNotContain(_github.RequestsTo("/long-talk/issues/40/comments"), r => r.Uri.Query.Contains("since=", StringComparison.Ordinal));

        pr.Comment(GitHubSample.Anna, GitHubSample.At(9, 0), "LATEST can you split this PR?");
        var asked = _github.Requests.Count;
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), key));

        Assert.Contains(_github.Requests.Skip(asked), r => r.Uri.AbsolutePath.EndsWith("/long-talk/issues/40/comments", StringComparison.Ordinal)
            && r.Uri.Query.Contains("since=", StringComparison.Ordinal));
        Assert.Equal(
            "Conversation on the pull request\n"
            + "[2026-11-04 09:03 +01:00] luca-moretti: EARLIER-3\n"
            + "[2026-11-04 09:04 +01:00] luca-moretti: EARLIER-4\n"
            + "[2026-11-04 09:05 +01:00] luca-moretti: EARLIER-5\n"
            + "[2026-11-04 09:06 +01:00] luca-moretti: EARLIER-6\n"
            + "[2026-11-04 10:00 +01:00] anna-ferri: LATEST can you split this PR?",
            excerpt.Text);
    }

    [Fact]
    public async Task What_only_a_bot_or_a_bare_approval_added_costs_no_excerpt()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));

        _pr21.Comment(GitHubSample.Bot, GitHubSample.At(9, 0), "BOT-COMMENT preview redeployed.");
        _pr21.ReviewThreads[0].Comment(GitHubSample.Bot, GitHubSample.At(9, 1), "BOT-COMMENT suggestion applied.");
        _pr21.Review(GitHubSample.Anna, "APPROVED", GitHubSample.At(9, 2));

        Assert.Empty(Excerpts(await feed.PollAsync(since, [], Ct), Key21));
    }

    [Fact]
    public async Task A_changed_description_is_sent_alone_once_and_an_unchanged_one_never_again()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));

        _pr21.Body = "Moves LEDGER to the new schema. The cleanup of LEDGER_OLD now happens in this PR.";
        var changed = await feed.PollAsync(since, [], Ct);
        var excerpt = Assert.Single(Excerpts(changed, Key21));
        since = After(changed, since);

        Assert.Equal("Description of the pull request:\n" + _pr21.Body, excerpt.Text);
        Assert.Equal("Pull request example-gh/billing-service#21 'Migrate the ledger tables', author dario-conti, the user (login dario-conti) is the author", excerpt.Context);
        Assert.Equal(_time.GetUtcNow(), excerpt.Timestamp);
        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);
    }

    [Fact]
    public async Task A_pr_with_no_description_is_read_without_a_description_block()
    {
        var pr = _github.Repository(Owner, "quiet").PullRequest(3, "Bump the formatter", "chore/fmt");
        pr.ReviewThread("tools/format.json", line: 1).Comment(GitHubSample.Luca, GitHubSample.At(8, 0), "Pin it to the minor version.");

        var excerpt = Assert.Single(Excerpts(await Feed().PollAsync(Nothing, [], Ct), GitHubPullRequestFeed.SourceOf(Owner, "quiet", 3)));

        Assert.Equal("Thread on tools/format.json, line 1\n[2026-11-04 09:00 +01:00] luca-moretti: Pin it to the minor version.", excerpt.Text);
    }

    // ---- Where reading starts ----

    [Fact]
    public async Task A_baseline_places_every_pr_read_at_its_current_position_with_no_excerpt()
    {
        var feed = Feed();

        var baseline = await feed.BaselineAsync([], Ct);

        Assert.Null(baseline.Failure);
        Assert.Equal([Key21.Value, Key30.Value, Key7.Value], baseline.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.All(baseline.Sources, s =>
        {
            Assert.Empty(s.Excerpts);
            Assert.Null(s.Failure);
            Assert.NotNull(s.Watermark);
        });

        var since = After(baseline);
        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);

        GitHubSample.Grow(_pr21);
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key21));
        Assert.DoesNotContain("Description of the pull request", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("LedgerViews.sql", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Review by luca-moretti", excerpt.Text, StringComparison.Ordinal);
        Assert.Contains("Thanks. Also drop the two legacy views.", excerpt.Text, StringComparison.Ordinal);
        Assert.Contains("RUNBOOK-REVIEW", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pr_that_enters_the_set_after_the_baseline_is_read_from_its_start()
    {
        var feed = Feed();
        var since = After(await feed.BaselineAsync([], Ct));

        var newer = _github.Repository(Owner, "exports").PullRequest(5, "Retry the export job", "feature/export", author: GitHubSample.Luca);
        newer.Body = "Adds retries.";
        newer.RequestReview(FakeGitHub.DefaultUser);
        newer.Comment(GitHubSample.Luca, GitHubSample.At(12, 5), "Can you check the backoff before Friday?");
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), GitHubPullRequestFeed.SourceOf(Owner, "exports", 5)));

        Assert.Equal(
            "Description of the pull request:\nAdds retries.\n\nConversation on the pull request\n"
            + "[2026-11-04 13:05 +01:00] luca-moretti: Can you check the backoff before Friday?",
            excerpt.Text);
    }

    [Fact]
    public async Task A_pr_that_cannot_be_read_at_the_baseline_is_placed_at_the_baseline_time_and_the_others_at_their_current_position()
    {
        _github.Fail("/platform-docs/pulls/7/reviews", HttpStatusCode.InternalServerError);

        var baseline = await Feed().BaselineAsync([], Ct);

        Assert.Null(baseline.Failure);
        Assert.Equal([Key21.Value, Key30.Value, Key7.Value], baseline.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.All(baseline.Sources, s =>
        {
            Assert.Empty(s.Excerpts);
            Assert.Null(s.Failure);
            Assert.NotNull(s.Watermark);
        });
    }

    [Fact]
    public async Task A_pr_that_could_not_be_read_at_the_baseline_has_what_was_written_after_the_baseline_read_and_nothing_before()
    {
        _github.Fail("/platform-docs/pulls/7/reviews", HttpStatusCode.InternalServerError, times: 2);
        var feed = Feed();
        var since = After(await feed.BaselineAsync([], Ct));

        // The baseline ran at 12:00; the PR's comments are from 08:40 and 08:45, the new one from 12:30.
        _pr7.Comment(GitHubSample.Luca, GitHubSample.At(12, 30), "AFTER-THE-BASELINE is the threat model linked?");
        var poll = await feed.PollAsync(since, [], Ct);

        Assert.DoesNotContain(poll.Sources, s => s.Source == Key21);
        var excerpt = Assert.Single(Excerpts(poll, Key7));
        Assert.Equal(
            "Conversation on the pull request\n"
            + "[2026-11-04 09:40 +01:00] anna-ferri: Dario, can you review the isolation section by Friday?\n"
            + "[2026-11-04 09:45 +01:00] dario-conti: Yes, I will review it on Friday.\n"
            + "[2026-11-04 13:30 +01:00] luca-moretti: AFTER-THE-BASELINE is the threat model linked?",
            excerpt.Text);
    }

    [Fact]
    public async Task A_pr_that_could_not_be_read_at_the_baseline_has_its_description_recorded_unsent_at_its_first_read_and_sent_once_it_changes()
    {
        _github.Fail("/platform-docs/pulls/7", HttpStatusCode.NotFound, times: 1);
        var feed = Feed();
        var since = After(await feed.BaselineAsync([], Ct));

        var first = await feed.PollAsync(since, [], Ct);
        var read = Read(first, Key7);
        Assert.Empty(read.Excerpts);
        Assert.NotNull(read.Watermark);
        since = After(first, since);
        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);

        _pr7.Body = "CHANGED-DESCRIPTION Tenants are isolated by database from now on.";
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key7));

        Assert.Equal("Description of the pull request:\n" + _pr7.Body, excerpt.Text);
    }

    [Fact]
    public async Task A_pr_whose_review_request_github_dropped_after_the_users_review_stays_in_the_set()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));

        _pr7.Review(FakeGitHub.DefaultUser, "APPROVED", GitHubSample.At(9, 0));
        since = After(await feed.PollAsync(since, [], Ct), since);
        since = After(await feed.PollAsync(since, [], Ct), since);
        _pr7.Comment(GitHubSample.Anna, GitHubSample.At(10, 0), "STILL-READ thanks, merging tomorrow.");

        Assert.Contains("STILL-READ", Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key7)).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("merged")]
    [InlineData("closed")]
    [InlineData("review request withdrawn")]
    public async Task A_pr_that_leaves_the_set_is_read_once_more_then_never_again(string how)
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));

        // Follow-ups are often written when the PR is merged.
        _pr7.Comment(GitHubSample.Anna, GitHubSample.At(11, 0), "Merged. Dario, please open the follow-up for the threat model.");
        switch (how)
        {
            case "merged":
                _pr7.State = "closed";
                _pr7.MergedAt = GitHubSample.At(11, 1);
                break;
            case "closed":
                _pr7.State = "closed";
                break;
            default:
                _pr7.RemoveReviewRequest(FakeGitHub.DefaultUser);
                break;
        }

        var last = await feed.PollAsync(since, [], Ct);
        since = After(last, since);

        Assert.Contains("Merged. Dario, please open the follow-up", Assert.Single(Excerpts(last, Key7)).Text, StringComparison.Ordinal);
        var asked = _github.Requests.Count;
        _pr7.Comment(GitHubSample.Anna, GitHubSample.At(11, 30), "AFTER-THE-LAST-READ one more thing.");
        var after = await feed.PollAsync(since, [], Ct);

        Assert.DoesNotContain(after.Sources, s => s.Source == Key7);
        Assert.DoesNotContain(_github.Requests.Skip(asked), r => r.Uri.AbsolutePath.Contains("/platform-docs/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_closed_pr_back_in_the_set_is_read_from_where_its_last_read_stopped()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));
        _pr7.State = "closed";
        since = After(await feed.PollAsync(since, [], Ct), since);
        since = After(await feed.PollAsync(since, [], Ct), since);

        _pr7.Comment(GitHubSample.Anna, GitHubSample.At(11, 0), "WHILE-CLOSED reopening this, the section changed.");
        _pr7.State = "open";
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, [], Ct), Key7));

        Assert.Contains("WHILE-CLOSED", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Description of the pull request", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_last_read_answered_not_found_closes_the_pr_with_no_excerpt_and_no_failure()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));

        _pr7.State = "closed";
        _github.Fail("/platform-docs/pulls/7", HttpStatusCode.NotFound);
        var last = await feed.PollAsync(since, [], Ct);
        var read = Read(last, Key7);
        since = After(last, since);

        Assert.Null(read.Failure);
        Assert.Empty(read.Excerpts);
        Assert.NotNull(read.Watermark);
        var asked = _github.Requests.Count;
        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);
        Assert.DoesNotContain(_github.Requests.Skip(asked), r => r.Uri.AbsolutePath.Contains("/platform-docs/", StringComparison.OrdinalIgnoreCase));
    }

    // ---- Size and paging ----

    [Fact]
    public async Task A_pr_with_a_long_review_is_sent_as_several_excerpts_cut_between_blocks_none_over_the_budget_and_none_lost()
    {
        var pr = _github.Repository(Owner, "invoices").PullRequest(60, "Rewrite the invoice engine", "feature/invoices");
        pr.Body = "Rewrites the invoice engine.";
        var budget = GitHubPullRequestFeed.ExcerptTokenBudget * GitHubPullRequestFeed.CharactersPerToken;
        for (var i = 0; i < 40; i++)
        {
            pr.ReviewThread($"src/Invoices/Part{i:D2}.cs", line: 10).Comment(GitHubSample.Luca, GitHubSample.At(8, i), $"REMARK-{i:D2} " + new string('r', 2000));
        }

        // One thread longer than the budget on its own: sent whole, alone.
        pr.ReviewThread("src/Invoices/Huge.cs", line: 1).Comment(GitHubSample.Luca, GitHubSample.At(9, 0), "HUGE " + new string('h', budget + 100));

        var excerpts = Excerpts(await Feed().PollAsync(Nothing, [], Ct), GitHubPullRequestFeed.SourceOf(Owner, "invoices", 60));

        Assert.True(excerpts.Count >= 4, $"expected several excerpts, got {excerpts.Count}");
        Assert.StartsWith("Description of the pull request:\nRewrites the invoice engine.", excerpts[0].Text, StringComparison.Ordinal);
        Assert.Single(excerpts, e => e.Text.Contains("Description of the pull request", StringComparison.Ordinal));
        var huge = Assert.Single(excerpts, e => e.Text.Contains("HUGE ", StringComparison.Ordinal));
        Assert.StartsWith("Thread on src/Invoices/Huge.cs, line 1", huge.Text, StringComparison.Ordinal);
        Assert.Equal(1, huge.Text.Split("Thread on ").Length - 1);
        Assert.All(excerpts.Where(e => e != huge), e => Assert.True(e.Text.Length <= budget, $"an excerpt of {e.Text.Length} characters"));
        var remarks = excerpts.SelectMany(e => Regex.Matches(e.Text, @"REMARK-\d\d").Select(m => m.Value)).ToList();
        Assert.Equal(Enumerable.Range(0, 40).Select(i => $"REMARK-{i:D2}"), remarks);
    }

    [Fact]
    public async Task Every_pr_of_a_search_longer_than_one_page_is_read()
    {
        var bulk = _github.Repository(Owner, "bulk");
        for (var n = 1000; n < 1150; n++)
        {
            bulk.PullRequest(n, $"Change {n}", $"feature/change-{n}").Body = $"PAGED-{n}";
        }

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Equal(150, poll.Sources.Count(s => s.Source.Value.StartsWith("github-pr:example-gh/bulk/", StringComparison.Ordinal) && s.Excerpts.Count > 0));
    }

    // ---- GitHub's search ceiling ----

    [Fact]
    public async Task A_search_finding_more_than_githubs_1000_gives_the_1000_most_recently_updated_and_never_asks_a_page_past_them()
    {
        // 1,050 open PRs of the user, the lowest numbers the most recently updated: the 1,000 most recently updated are not
        // the first 1,000 of the fake's order when no sort is asked (the highest numbers first).
        var bulk = _github.Repository(Owner, "bulk");
        var at = new DateTimeOffset(2026, 11, 4, 10, 0, 0, TimeSpan.Zero);
        for (var n = 2000; n < 3050; n++)
        {
            var pr = bulk.PullRequest(n, $"Change {n}", $"feature/change-{n}");
            pr.Body = $"PAGED-{n}";
            pr.Changed(at.AddSeconds(3050 - n));
        }

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Null(poll.Failure);
        var read = poll.Sources
            .Where(s => s.Excerpts.Count > 0 && s.Source.Value.StartsWith("github-pr:example-gh/bulk/", StringComparison.Ordinal))
            .Select(s => s.Source.Value)
            .Order(StringComparer.Ordinal);
        Assert.Equal(Enumerable.Range(2000, 1000).Select(n => GitHubPullRequestFeed.SourceOf(Owner, "bulk", n).Value).Order(StringComparer.Ordinal), read);
        Assert.All(_github.RequestsTo("/search/issues"), r => Assert.True(Page(r) <= 10, $"A page past GitHub's 1,000 results was asked: {r.Uri}"));
    }

    [Fact]
    public async Task Each_search_asks_the_most_recently_updated_first()
    {
        await Feed().PollAsync(Nothing, [], Ct);

        var searches = _github.RequestsTo("/search/issues");
        Assert.Equal(3, searches.Select(Q).Distinct(StringComparer.Ordinal).Count());
        Assert.All(searches, r =>
        {
            Assert.Equal("updated", Param(r, "sort"));
            Assert.Equal("desc", Param(r, "order"));
        });
    }

    [Fact]
    public async Task A_search_of_exactly_one_full_page_asks_the_next_page_and_stops_on_its_short_answer()
    {
        // With the sample's PR 21, the user's open PRs of the owner are exactly 100: one full page.
        var bulk = _github.Repository(Owner, "bulk");
        for (var n = 2000; n < 2099; n++)
        {
            bulk.PullRequest(n, $"Change {n}", $"feature/change-{n}").Body = $"PAGED-{n}";
        }

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Null(poll.Failure);
        Assert.Equal(99, poll.Sources.Count(s => s.Source.Value.StartsWith("github-pr:example-gh/bulk/", StringComparison.Ordinal) && s.Excerpts.Count > 0));
        var authored = _github.RequestsTo("/search/issues").Where(r => Q(r).Contains("author:", StringComparison.Ordinal));
        Assert.Equal("1, 2", string.Join(", ", authored.Select(Page).Order()));
    }

    private static int Page(FakeGitHubRequest request) =>
        int.Parse(Param(request, "page") ?? "1", CultureInfo.InvariantCulture);

    private static string? Param(FakeGitHubRequest request, string name) =>
        Regex.Match(request.Uri.Query, $"[?&]{name}=([^&]*)") is { Success: true } match ? Uri.UnescapeDataString(match.Groups[1].Value) : null;


    [Fact]
    public async Task Every_review_comment_and_review_of_a_pr_longer_than_one_page_is_read()
    {
        var pr = _github.Repository(Owner, "busy").PullRequest(8, "Many remarks", "feature/busy");
        for (var i = 0; i < 120; i++)
        {
            pr.ReviewThread($"src/File{i:D3}.cs", line: 1).Comment(GitHubSample.Luca, GitHubSample.At(8, 0).AddSeconds(i), $"PAGED-REMARK-{i:D3}");
            pr.Review(GitHubSample.Anna, "COMMENTED", GitHubSample.At(9, 0).AddSeconds(i), $"PAGED-REVIEW-{i:D3}");
        }

        var texts = Excerpts(await Feed().PollAsync(Nothing, [], Ct), GitHubPullRequestFeed.SourceOf(Owner, "busy", 8)).Select(e => e.Text).ToList();

        Assert.Equal(120, texts.Sum(t => Regex.Count(t, @"PAGED-REMARK-\d{3}")));
        Assert.Equal(120, texts.Sum(t => Regex.Count(t, @"PAGED-REVIEW-\d{3}")));
    }

    [Fact]
    public async Task Every_request_is_a_read_on_the_github_api_with_the_token_as_a_bearer_token_and_the_pinned_version()
    {
        await Feed().PollAsync(Nothing, [], Ct);

        Assert.NotEmpty(_github.Requests);
        Assert.All(_github.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("Bearer " + FakeGitHub.DefaultToken, r.Authorization);
            Assert.Equal("2022-11-28", r.ApiVersion);
            Assert.Equal("https", r.Uri.Scheme);
            Assert.Equal("api.github.com", r.Uri.Host);
        });
    }

    // ---- Failures ----

    [Fact]
    public async Task Without_a_token_every_read_is_not_available_naming_the_setting_and_github_is_never_called()
    {
        var feed = Feed(token: null);

        var poll = await feed.PollAsync(Nothing, [], Ct);
        var baseline = await feed.BaselineAsync([], Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, poll.Failure?.Kind);
        Assert.Equal(SourceFailureKind.NotAvailable, baseline.Failure?.Kind);
        Assert.Contains("GitHubTokens:example-gh", poll.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(_github.Requests);
    }

    [Theory]
    [InlineData("/user", HttpStatusCode.Unauthorized)]
    [InlineData("/search/issues", HttpStatusCode.Forbidden)]
    public async Task A_refusal_of_the_user_or_of_a_search_fails_the_whole_feed_on_credentials_without_the_token_in_the_detail(string path, HttpStatusCode status)
    {
        _github.Fail(path, status);

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
        Assert.DoesNotContain(FakeGitHub.DefaultToken, poll.Failure!.Detail, StringComparison.Ordinal);
        Assert.Contains("GitHubTokens:example-gh", poll.Failure.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_token_fails_the_whole_feed_on_credentials()
    {
        const string wrong = "github_pat_wrong111111111111111111111111111111111111111";

        var poll = await Feed(token: wrong).PollAsync(Nothing, [], Ct);

        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
        Assert.DoesNotContain(wrong, poll.Failure!.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_failing_search_is_asked_twice_then_the_whole_feed_is_unreachable(HttpStatusCode status)
    {
        _github.Fail("/search/issues", status);

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.Unreachable, poll.Failure?.Kind);
        Assert.Equal(2, _github.RequestsTo("/search/issues").Count);
    }

    [Fact]
    public async Task A_search_answer_of_an_unknown_shape_fails_the_whole_feed_as_format_not_understood()
    {
        _github.Answer("/search/issues", """{"total_count":1,"items":[{"number":"not a number"}]}""");

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, poll.Failure?.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, SourceFailureKind.NotFound)]
    [InlineData(HttpStatusCode.Forbidden, SourceFailureKind.Credentials)]
    public async Task One_pr_that_cannot_be_read_fails_alone_and_the_others_are_read(HttpStatusCode status, SourceFailureKind kind)
    {
        _github.Fail("/billing-service/pulls/21/comments", status);

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Null(poll.Failure);
        var failed = Read(poll, Key21);
        Assert.Equal(kind, failed.Failure?.Kind);
        Assert.Null(failed.Watermark);
        Assert.Single(Excerpts(poll, Key7));
    }

    [Fact]
    public async Task Review_comments_of_an_unknown_shape_fail_their_pr_as_format_not_understood()
    {
        _github.Answer("/billing-service/pulls/21/comments", """[{"id":1,"body":42,"created_at":"yesterday"}]""");

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, Read(poll, Key21).Failure?.Kind);
        Assert.Single(Excerpts(poll, Key7));
    }

    [Fact]
    public async Task A_busy_service_is_asked_twice_then_the_pr_is_unreachable_and_the_others_are_read()
    {
        _github.Fail("/billing-service/pulls/21/reviews", HttpStatusCode.BadGateway);

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        Assert.Equal(SourceFailureKind.Unreachable, Read(poll, Key21).Failure?.Kind);
        Assert.Equal(2, _github.RequestsTo("/billing-service/pulls/21/reviews").Count);
        Assert.Single(Excerpts(poll, Key7));
    }

    [Fact]
    public async Task A_baseline_whose_search_fails_fails_whole_and_places_no_pr()
    {
        _github.Fail("/search/issues", HttpStatusCode.InternalServerError);

        var baseline = await Feed().BaselineAsync([], Ct);

        Assert.Empty(baseline.Sources);
        Assert.Equal(SourceFailureKind.Unreachable, baseline.Failure?.Kind);
    }

    [Fact]
    public void The_web_page_of_a_pr_this_feed_reports_is_its_github_page_and_a_key_it_did_not_write_has_none()
    {
        var feed = Feed();

        Assert.Equal("https://github.com/example-gh/billing-service/pull/21", feed.WebUrl(Key21));
        Assert.Null(feed.WebUrl(GitHubPullRequestFeed.SourceOf("someone-else", "billing-service", 21)));
        Assert.Null(feed.WebUrl(feed.Name));
    }

    [Fact]
    public void The_folder_of_a_pr_this_feed_reports_is_its_owner_and_repository_and_a_key_it_did_not_write_has_none()
    {
        var feed = Feed();

        Assert.Equal("example-gh/billing-service", feed.Folder(Key21, string.Empty));
        Assert.Null(feed.Folder(GitHubPullRequestFeed.SourceOf("someone-else", "billing-service", 21), string.Empty));
        Assert.Null(feed.Folder(feed.Name, string.Empty));
    }

    /// <summary>
    /// The fake GitHub with something that happens on GitHub while loom reads: the action given to <see cref="Before"/> runs
    /// once, just before the first request whose path ends with its fragment is answered, as a reviewer acting between two
    /// of the calls that read one PR.
    /// </summary>
    private sealed class DuringRead(FakeGitHub github) : DelegatingHandler(github)
    {
        private (string PathEnd, Action Act)? _next;

        public void Before(string pathEnd, Action act) => _next = (pathEnd, act);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_next is { } next && Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).EndsWith(next.PathEnd, StringComparison.OrdinalIgnoreCase))
            {
                _next = null;
                next.Act();
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
