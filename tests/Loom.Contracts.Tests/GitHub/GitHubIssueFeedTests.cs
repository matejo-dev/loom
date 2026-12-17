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
/// The contract of the GitHub issue feed: it reads GitHub issues
/// as the work item feed reads Azure DevOps work items, with the GitHub PR feed's token, calls and failures. The
/// shape cases run in two modes: over the fixtures under <c>GitHub/Fixtures</c>, hand-written in the shape GitHub
/// documents, and against the fake GitHub
/// the scenario tests use, seeded with the same issues (<see cref="GitHubIssueSample"/>), so that the fake cannot drift from
/// the fixtures. The other cases, failures included, run against the fake. No case calls GitHub.
/// </summary>
public sealed class GitHubIssueFeedTests : IDisposable
{
    private const string Owner = GitHubIssueSample.Owner;
    private const string Repository = GitHubIssueSample.Repository;
    private const string User = GitHubIssueSample.User;

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key2 = GitHubIssueFeed.SourceOf(Owner, Repository, 2);
    private static readonly SourceKey Key3 = GitHubIssueFeed.SourceOf(Owner, Repository, 3);
    private static readonly SourceKey Key4 = GitHubIssueFeed.SourceOf(Owner, Repository, 4);
    private static readonly SourceKey Key5 = GitHubIssueFeed.SourceOf(Owner, Repository, 5);

    /// <summary>The comments of issue 2 as the text writes them: in the user's zone, the bot's left out, markdown kept.</summary>
    private const string Comments2 =
        "[2026-11-04 09:00 +01:00] anna-ferri: The vault path is `secret/export`. Can you also update the runbook once the keys are rotated?\n"
        + "[2026-11-04 09:20 +01:00] example-gh: Yes, I will update the runbook once the keys are rotated, after #1 is merged.";

    private const string Text2 = "Description of the work item:\n" + GitHubIssueSample.Description2Text + "\n\n" + Comments2;

    private const string Text3 =
        "[2026-11-04 09:40 +01:00] luca-moretti: Reproduced on the staging ledger.\nThe fix is in review; Dario, can you confirm the rounding rule?";

    private const string Text4 =
        "Description of the work item:\nPublish ADR-021 on the wiki once it is merged.\n\n[2026-11-04 09:50 +01:00] luca-moretti: The ADR is merged; the wiki page is up.";

    private const string Grown2 = "[2026-11-04 10:00 +01:00] anna-ferri: The keys are rotated. Can the runbook be done by Friday?";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new(GitHubIssueSample.User);
    private readonly GitHubIssueSample.Seeded _seeded;

    public GitHubIssueFeedTests()
    {
        _seeded = GitHubIssueSample.Seed(_github);
    }

    public enum Mode
    {
        Recorded,
        Fake,
    }

    public void Dispose() => _github.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<SourceKey, Watermark> Nothing => [];

    private static IReadOnlyCollection<ResolvedReference> NoReferences => [];

    private GitHubIssueFeed Feed(HttpMessageHandler? handler = null, string? token = FakeGitHub.DefaultToken) =>
        new(new GitHubOptions(Owner, token), Zone, () => new HttpClient(handler ?? _github, disposeHandler: false), _time);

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

    /// <summary>An issue as the GitHub tracker of <paramref name="owner"/> resolves it: the reference a plan hands the feed.</summary>
    private static ResolvedReference Issue(int number, string title, string owner = Owner, string repository = Repository) =>
        new(
            "github:" + owner,
            ReferenceKind.WorkItem,
            string.Create(CultureInfo.InvariantCulture, $$"""{"owner":"{{owner}}","repository":"{{repository}}","number":{{number}}}"""),
            string.Create(CultureInfo.InvariantCulture, $"{owner}/{repository}#{number}"),
            title);

    private static string Q(FakeGitHubRequest request) =>
        Uri.UnescapeDataString(Regex.Match(request.Uri.Query, "[?&]q=([^&]*)").Groups[1].Value.Replace('+', ' '));

    /// <summary>Whether a request reads issue <paramref name="number"/> of the sample's repository: by number or its comments.</summary>
    private static bool Reads(Uri uri, int number)
    {
        var issue = $"/repos/{Owner}/{Repository}/issues/{number.ToString(CultureInfo.InvariantCulture)}";
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        return string.Equals(path, issue, StringComparison.OrdinalIgnoreCase) || path.StartsWith(issue + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<Uri> Requests(HttpMessageHandler handler) =>
        handler switch
        {
            RecordedGitHub recorded => recorded.Requests,
            FakeGitHub fake => [.. fake.Requests.Select(r => r.Uri)],
            _ => throw new ArgumentException("an unknown handler", nameof(handler)),
        };

    /// <summary>The issue world of a shape case, in the mode asked: its handler, and how issue 2 grows.</summary>
    private (HttpMessageHandler Handler, Action Grow) World(Mode mode)
    {
        if (mode == Mode.Recorded)
        {
            var recorded = new RecordedGitHub();
            return (recorded, () => recorded
                .Use("search-issues-assignee.json", "search-issues-assignee-grown.json")
                .Use("issue-2-comments.json", "issue-2-comments-grown.json"));
        }

        return (_github, () => GitHubIssueSample.Grow(_seeded.Issue2));
    }

    // ---- The feed and its sources in plain words ----

    [Fact]
    public void The_feed_is_named_after_its_owner_and_a_notice_names_it_github_issues_of_its_owner()
    {
        var feed = Feed();

        Assert.Equal(("github-issues:example-gh", "GitHub issues of example-gh"), (feed.Name.Value, feed.DisplayName));
        Assert.Equal("github-issue:example-gh/bar/2", Key2.Value);
    }

    [Fact]
    public async Task Each_issue_read_is_named_in_plain_words_by_its_repository_and_number()
    {
        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal("GitHub issue bar#2", Read(poll, Key2).DisplayName);
    }

    // ---- Shape cases, recorded and against the fake ----

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Only_open_issues_of_the_owner_assigned_to_or_opened_by_the_user_are_read(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(Nothing, NoReferences, Ct);

        Assert.Null(poll.Failure);
        Assert.Equal([Key2.Value, Key3.Value], poll.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        var texts = poll.Sources.SelectMany(s => s.Excerpts).Select(e => e.Text).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("NOT-MINE", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("CLOSED-ISSUE", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("PR-NOT-ISSUE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task An_issue_read_from_its_start_is_its_description_then_its_comments_oldest_first_without_the_bots(Mode mode)
    {
        var (handler, _) = World(mode);

        var excerpt = Assert.Single(Excerpts(await Feed(handler).PollAsync(Nothing, NoReferences, Ct), Key2));

        // The description's CRLF become LF; markdown and logins are kept as GitHub gives them; the bot's comment is dropped.
        Assert.Equal(Text2, excerpt.Text);
        Assert.DoesNotContain("BOT-COMMENT", excerpt.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task An_issue_with_no_description_sends_its_comments_alone_each_line_break_kept(Mode mode)
    {
        var (handler, _) = World(mode);

        var excerpt = Assert.Single(Excerpts(await Feed(handler).PollAsync(Nothing, NoReferences, Ct), Key3));

        Assert.Equal(Text3, excerpt.Text);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_excerpt_is_a_work_item_dated_by_its_latest_comment_naming_the_issue_its_state_and_the_users_part_with_the_repository_as_its_origin(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(Nothing, NoReferences, Ct);

        var assigned = Assert.Single(Excerpts(poll, Key2));
        Assert.Equal(SourceKind.WorkItem, assigned.Kind);
        Assert.Equal(GitHubIssueSample.At(8, 20), assigned.Timestamp);
        Assert.Equal(TimeSpan.FromHours(1), assigned.Timestamp.Offset);
        Assert.Equal("Issue example-gh/bar#2 'Rotate the export signing keys' (open), the user (login example-gh) is the assignee", assigned.Context);
        Assert.Equal(new GitOrigin("https://github.com/example-gh/bar", null), assigned.Origin);

        var opened = Assert.Single(Excerpts(poll, Key3));
        Assert.Equal(SourceKind.WorkItem, opened.Kind);
        Assert.Equal(GitHubIssueSample.At(8, 40), opened.Timestamp);
        Assert.Equal("Issue example-gh/bar#3 'Ledger totals off by one cent' (open), the user (login example-gh) is the author", opened.Context);
        Assert.Equal(new GitOrigin("https://github.com/example-gh/bar", null), opened.Origin);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Each_excerpt_names_the_issue_as_its_tracker_resolves_it_and_the_comments_the_user_wrote_in_it_as_written(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(Nothing, NoReferences, Ct);

        var assigned = Assert.Single(Excerpts(poll, Key2));
        Assert.Equal(Issue(2, "Rotate the export signing keys"), assigned.Item);
        Assert.Equal(["Yes, I will update the runbook once the keys are rotated, after #1 is merged."], assigned.UserComments);
        var opened = Assert.Single(Excerpts(poll, Key3));
        Assert.Equal(Issue(3, "Ledger totals off by one cent"), opened.Item);
        Assert.Empty(opened.UserComments ?? []);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task An_issue_an_open_plan_references_is_read_whatever_its_state_though_it_is_not_the_users(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(Nothing, [Issue(4, "Publish the ledger ADR")], Ct);

        Assert.Equal([Key2.Value, Key3.Value, Key4.Value], poll.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        var excerpt = Assert.Single(Excerpts(poll, Key4));
        Assert.Equal(Text4, excerpt.Text);
        Assert.Equal("Issue example-gh/bar#4 'Publish the ledger ADR' (closed), a plan of the user (login example-gh) references it", excerpt.Context);
        Assert.Equal(Issue(4, "Publish the ledger ADR"), excerpt.Item);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task An_issue_whose_updated_at_did_not_move_is_absent_and_its_comments_are_not_read_again(Mode mode)
    {
        var (handler, _) = World(mode);
        var feed = Feed(handler);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));
        var asked = Requests(handler).Count;

        var poll = await feed.PollAsync(since, NoReferences, Ct);

        Assert.Null(poll.Failure);
        Assert.Empty(poll.Sources);
        Assert.DoesNotContain(Requests(handler).Skip(asked), r => r.AbsolutePath.EndsWith("/comments", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_baseline_places_every_issue_at_its_current_position_with_no_excerpt_and_only_what_follows_is_read(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);

        var baseline = await feed.BaselineAsync(NoReferences, Ct);

        Assert.Null(baseline.Failure);
        Assert.Equal([Key2.Value, Key3.Value], baseline.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.All(baseline.Sources, s =>
        {
            Assert.Empty(s.Excerpts);
            Assert.Null(s.Failure);
            Assert.NotNull(s.Watermark);
        });

        var since = After(baseline);
        Assert.Empty((await feed.PollAsync(since, NoReferences, Ct)).Sources);

        grow();
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, NoReferences, Ct), Key2));
        Assert.DoesNotContain("Description of the work item", excerpt.Text, StringComparison.Ordinal);
        Assert.EndsWith(Grown2, excerpt.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Only_comments_written_after_the_watermark_are_new_and_the_earlier_ones_come_before_them_as_context(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        grow();
        var poll = await feed.PollAsync(since, NoReferences, Ct);

        Assert.Equal([Key2], poll.Sources.Select(s => s.Source));
        var excerpt = Assert.Single(Excerpts(poll, Key2));
        Assert.Equal(Comments2 + "\n" + Grown2, excerpt.Text);
        Assert.Equal(GitHubIssueSample.At(9, 0), excerpt.Timestamp);
        Assert.NotEqual(since[Key2], Read(poll, Key2).Watermark);
    }

    // ---- The calls, against the fake ----

    [Fact]
    public async Task A_poll_asks_who_the_user_is_once_and_runs_two_searches_for_the_open_issues_assigned_to_and_opened_by_the_user()
    {
        await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Single(_github.Requests, r => r.Uri.AbsolutePath == "/user");
        var searches = _github.RequestsTo("/search/issues");
        Assert.Equal(
            ["is:issue is:open org:example-gh assignee:@me", "is:issue is:open org:example-gh author:@me"],
            searches.Select(Q).Order(StringComparer.Ordinal));
        Assert.All(searches, r => Assert.Contains("per_page=100", r.Uri.Query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_request_is_a_read_on_the_github_api_with_the_token_as_a_bearer_token_and_the_pinned_version()
    {
        await Feed().PollAsync(Nothing, [Issue(4, "Publish the ledger ADR")], Ct);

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

    [Fact]
    public async Task An_issue_the_searches_return_is_not_read_again_by_number_and_only_this_owners_issue_references_count()
    {
        ResolvedReference[] references =
        [
            Issue(2, "Rotate the export signing keys"),
            Issue(9, "Another owner's issue", owner: "other-gh", repository: "tools"),
            new("github:example-gh", ReferenceKind.PullRequest, """{"owner":"example-gh","repository":"bar","number":1}""", "example-gh/bar#1", "Test pull request"),
            new("ado:example", ReferenceKind.WorkItem, Resolved.WorkItemLocator("Platform", 5), "work item 5", "A work item whose number an issue shares"),
        ];

        var poll = await Feed().PollAsync(Nothing, references, Ct);

        Assert.Equal([Key2.Value, Key3.Value], poll.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        var byNumber = $"/repos/{Owner}/{Repository}/issues/";
        Assert.DoesNotContain(_github.Requests, r => r.Uri.AbsolutePath == byNumber + "2");
        Assert.DoesNotContain(_github.Requests, r => Reads(r.Uri, 1) || Reads(r.Uri, 5));
        Assert.DoesNotContain(_github.Requests, r => r.Uri.AbsolutePath.Contains("/pulls/", StringComparison.Ordinal));
        Assert.DoesNotContain(_github.Requests, r => r.Uri.AbsolutePath.Contains("other-gh", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_referenced_number_github_answers_as_a_pull_request_is_left_to_the_pr_feed()
    {
        var poll = await Feed().PollAsync(Nothing, [Issue(1, "Test pull request")], Ct);

        Assert.Null(poll.Failure);
        Assert.DoesNotContain(poll.Sources, s => s.Source == GitHubIssueFeed.SourceOf(Owner, Repository, 1));
        Assert.DoesNotContain(_github.Requests, r => r.Uri.AbsolutePath.EndsWith("/issues/1/comments", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Comments_are_asked_since_the_watermark_once_the_issue_has_been_read()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));
        Assert.DoesNotContain(_github.RequestsTo("/bar/issues/2/comments"), r => r.Uri.Query.Contains("since=", StringComparison.Ordinal));

        GitHubIssueSample.Grow(_seeded.Issue2);
        var asked = _github.Requests.Count;
        await feed.PollAsync(since, NoReferences, Ct);

        Assert.Contains(_github.Requests.Skip(asked), r => r.Uri.AbsolutePath.EndsWith("/bar/issues/2/comments", StringComparison.Ordinal)
            && r.Uri.Query.Contains("since=", StringComparison.Ordinal));
    }

    // ---- What changed since the watermark ----

    [Fact]
    public async Task An_updated_at_that_moved_with_no_new_comment_and_the_same_description_moves_only_the_watermark()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        // A label added, say: GitHub moves updated_at.
        _seeded.Issue2.Changed(GitHubIssueSample.At(9, 0));
        var poll = await feed.PollAsync(since, NoReferences, Ct);

        var read = Read(poll, Key2);
        Assert.Empty(read.Excerpts);
        Assert.Null(read.Failure);
        Assert.NotEqual(since[Key2], read.Watermark);
        Assert.Empty((await feed.PollAsync(After(poll, since), NoReferences, Ct)).Sources);
    }

    [Fact]
    public async Task A_changed_description_is_sent_alone_once_dated_by_the_poll_and_an_unchanged_one_never_again()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        _seeded.Issue2.Describe("Rotate the export signing keys before the audit.\n\nThe audit moved to **27 November**.", GitHubIssueSample.At(9, 0));
        var changed = await feed.PollAsync(since, NoReferences, Ct);
        var excerpt = Assert.Single(Excerpts(changed, Key2));
        since = After(changed, since);

        Assert.Equal("Description of the work item:\nRotate the export signing keys before the audit.\n\nThe audit moved to **27 November**.", excerpt.Text);
        Assert.Equal("Issue example-gh/bar#2 'Rotate the export signing keys' (open), the user (login example-gh) is the assignee", excerpt.Context);
        Assert.Equal(_time.GetUtcNow(), excerpt.Timestamp);
        Assert.Empty((await feed.PollAsync(since, NoReferences, Ct)).Sources);
    }

    [Fact]
    public async Task A_long_discussion_is_sent_as_several_excerpts_none_over_the_budget_the_description_only_in_the_first_and_no_comment_lost()
    {
        var issue = _seeded.Repository.Issue(9, "Rewrite the invoice engine", author: GitHubIssueSample.Luca);
        issue.Describe("Rewrites the invoice engine.", GitHubIssueSample.At(7, 0));
        issue.AssignTo(User, GitHubIssueSample.At(7, 0));
        for (var i = 0; i < 40; i++)
        {
            issue.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(8, i), $"REMARK-{i:D2} " + new string('r', 2000));
        }

        var budget = GitHubIssueFeed.ExcerptTokenBudget * GitHubIssueFeed.CharactersPerToken;
        var excerpts = Excerpts(await Feed().PollAsync(Nothing, NoReferences, Ct), GitHubIssueFeed.SourceOf(Owner, Repository, 9));

        Assert.True(excerpts.Count >= 3, $"expected several excerpts, got {excerpts.Count}");
        Assert.StartsWith("Description of the work item:\nRewrites the invoice engine.", excerpts[0].Text, StringComparison.Ordinal);
        Assert.Single(excerpts, e => e.Text.Contains("Description of the work item", StringComparison.Ordinal));
        Assert.All(excerpts, e => Assert.True(e.Text.Length <= budget, $"an excerpt of {e.Text.Length} characters"));
        var remarks = excerpts.SelectMany(e => Regex.Matches(e.Text, @"REMARK-\d\d").Select(m => m.Value)).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(Enumerable.Range(0, 40).Select(i => $"REMARK-{i:D2}"), remarks);
    }

    [Fact]
    public async Task Every_issue_of_a_search_longer_than_one_page_is_read()
    {
        for (var n = 1000; n < 1150; n++)
        {
            _seeded.Repository.Issue(n, $"Change {n}", author: User).Describe($"PAGED-{n}", GitHubIssueSample.At(7, 0));
        }

        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal(150, poll.Sources.Count(s => s.Excerpts.Any(e => e.Text.Contains("PAGED-", StringComparison.Ordinal))));
    }

    // ---- GitHub's search ceiling ----

    [Fact]
    public async Task A_search_finding_more_than_githubs_1000_gives_the_1000_most_recently_updated_and_never_asks_a_page_past_them()
    {
        // 1,050 open issues the user opened, the lowest numbers the most recently updated: the 1,000 most recently updated
        // are not the first 1,000 of the fake's order when no sort is asked (the highest numbers first).
        var at = new DateTimeOffset(2026, 11, 4, 10, 0, 0, TimeSpan.Zero);
        for (var n = 2000; n < 3050; n++)
        {
            _seeded.Repository.Issue(n, $"Change {n}", author: User).Describe($"PAGED-{n}", at.AddSeconds(3050 - n));
        }

        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Null(poll.Failure);
        var read = poll.Sources
            .Where(s => s.Excerpts.Any(e => e.Text.Contains("PAGED-", StringComparison.Ordinal)))
            .Select(s => s.Source.Value)
            .Order(StringComparer.Ordinal);
        Assert.Equal(Enumerable.Range(2000, 1000).Select(n => GitHubIssueFeed.SourceOf(Owner, Repository, n).Value).Order(StringComparer.Ordinal), read);
        Assert.All(_github.RequestsTo("/search/issues"), r => Assert.True(Page(r) <= 10, $"A page past GitHub's 1,000 results was asked: {r.Uri}"));
    }

    [Fact]
    public async Task Each_search_asks_the_most_recently_updated_first()
    {
        await Feed().PollAsync(Nothing, NoReferences, Ct);

        var searches = _github.RequestsTo("/search/issues");
        Assert.Equal(2, searches.Select(Q).Distinct(StringComparer.Ordinal).Count());
        Assert.All(searches, r =>
        {
            Assert.Equal("updated", Param(r, "sort"));
            Assert.Equal("desc", Param(r, "order"));
        });
    }

    [Fact]
    public async Task A_search_of_exactly_one_full_page_asks_the_next_page_and_stops_on_its_short_answer()
    {
        // With the sample's issue 3, the open issues the user opened are exactly 100: one full page.
        for (var n = 2000; n < 2099; n++)
        {
            _seeded.Repository.Issue(n, $"Change {n}", author: User).Describe($"PAGED-{n}", GitHubIssueSample.At(7, 0));
        }

        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Null(poll.Failure);
        Assert.Equal(99, poll.Sources.Count(s => s.Excerpts.Any(e => e.Text.Contains("PAGED-", StringComparison.Ordinal))));
        var opened = _github.RequestsTo("/search/issues").Where(r => Q(r).Contains("author:", StringComparison.Ordinal));
        Assert.Equal("1, 2", string.Join(", ", opened.Select(Page).Order()));
    }

    private static int Page(FakeGitHubRequest request) =>
        int.Parse(Param(request, "page") ?? "1", CultureInfo.InvariantCulture);

    private static string? Param(FakeGitHubRequest request, string name) =>
        Regex.Match(request.Uri.Query, $"[?&]{name}=([^&]*)") is { Success: true } match ? Uri.UnescapeDataString(match.Groups[1].Value) : null;


    [Fact]
    public async Task Every_comment_of_an_issue_with_more_than_one_page_of_them_is_read()
    {
        var issue = _seeded.Repository.Issue(9, "Many remarks", author: User);
        for (var i = 0; i < 120; i++)
        {
            issue.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(8, 0).AddSeconds(i), $"PAGED-REMARK-{i:D3}");
        }

        var texts = Excerpts(await Feed().PollAsync(Nothing, NoReferences, Ct), GitHubIssueFeed.SourceOf(Owner, Repository, 9)).Select(e => e.Text).ToList();

        Assert.Equal(120, texts.Sum(t => Regex.Count(t, @"PAGED-REMARK-\d{3}")));
    }

    // ---- Where reading starts, entry and leaving ----

    [Fact]
    public async Task An_issue_assigned_to_the_user_after_the_baseline_is_read_from_its_start()
    {
        var issue5 = _seeded.Issue5;
        issue5.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(8, 0), "The cache numbers are in the wiki.");
        var feed = Feed();
        var since = After(await feed.BaselineAsync(NoReferences, Ct));

        issue5.AssignTo(User, GitHubIssueSample.At(12, 30));
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, NoReferences, Ct), Key5));

        Assert.Equal(
            "Description of the work item:\nNOT-MINE tune the cache.\n\n[2026-11-04 09:00 +01:00] luca-moretti: The cache numbers are in the wiki.",
            excerpt.Text);
        Assert.Equal("Issue example-gh/bar#5 'Tune the pricing cache' (open), the user (login example-gh) is the assignee", excerpt.Context);
    }

    [Fact]
    public async Task An_issue_the_user_opens_after_the_baseline_is_read_from_its_start()
    {
        var feed = Feed();
        var since = After(await feed.BaselineAsync(NoReferences, Ct));

        var issue = _seeded.Repository.Issue(9, "Archive the old invoices", author: User, created: GitHubIssueSample.At(12, 10));
        issue.Describe("Move the invoices older than two years to cold storage.", GitHubIssueSample.At(12, 10));
        issue.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(12, 20), "Can it wait until after the audit?");
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, NoReferences, Ct), GitHubIssueFeed.SourceOf(Owner, Repository, 9)));

        Assert.Equal(
            "Description of the work item:\nMove the invoices older than two years to cold storage.\n\n[2026-11-04 13:20 +01:00] anna-ferri: Can it wait until after the audit?",
            excerpt.Text);
        Assert.Equal("Issue example-gh/bar#9 'Archive the old invoices' (open), the user (login example-gh) is the author", excerpt.Context);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("unassigned")]
    public async Task An_issue_that_leaves_the_set_is_read_once_more_then_never_again(string how)
    {
        var issue2 = _seeded.Issue2;
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        // Follow-ups are often written when an issue is closed or handed over.
        issue2.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(11, 0), "Handing this over. Dario, please send me the rotation log.");
        _ = how == "closed" ? issue2.Close(GitHubIssueSample.At(11, 1)) : issue2.Unassign(User, GitHubIssueSample.At(11, 1));
        var last = await feed.PollAsync(since, NoReferences, Ct);
        since = After(last, since);

        Assert.Contains("Dario, please send me the rotation log.", Assert.Single(Excerpts(last, Key2)).Text, StringComparison.Ordinal);
        var asked = _github.Requests.Count;
        issue2.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(11, 30), "AFTER-THE-LAST-READ one more thing.");
        var after = await feed.PollAsync(since, NoReferences, Ct);

        Assert.DoesNotContain(after.Sources, s => s.Source == Key2);
        Assert.DoesNotContain(_github.Requests.Skip(asked), r => Reads(r.Uri, 2));
    }

    [Fact]
    public async Task An_issue_back_in_the_set_is_read_from_where_its_last_read_stopped()
    {
        var issue2 = _seeded.Issue2;
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));
        issue2.Unassign(User, GitHubIssueSample.At(11, 0));
        since = After(await feed.PollAsync(since, NoReferences, Ct), since);
        since = After(await feed.PollAsync(since, NoReferences, Ct), since);

        issue2.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(11, 20), "WHILE-AWAY the keys need a second look.");
        issue2.AssignTo(User, GitHubIssueSample.At(11, 30));
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, NoReferences, Ct), Key2));

        Assert.EndsWith("[2026-11-04 12:20 +01:00] anna-ferri: WHILE-AWAY the keys need a second look.", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Description of the work item", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_issue_no_longer_referenced_by_an_open_plan_is_read_once_more_then_never_again()
    {
        var issue5 = _seeded.Issue5;
        ResolvedReference[] referenced = [Issue(5, "Tune the pricing cache")];
        var feed = Feed();
        var first = await feed.PollAsync(Nothing, referenced, Ct);
        var since = After(first);
        Assert.Equal(
            "Issue example-gh/bar#5 'Tune the pricing cache' (open), a plan of the user (login example-gh) references it",
            Assert.Single(Excerpts(first, Key5)).Context);

        issue5.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(12, 10), "LAST-WORDS the cache is tuned.");
        var last = await feed.PollAsync(since, NoReferences, Ct);
        since = After(last, since);
        Assert.Contains("LAST-WORDS", Assert.Single(Excerpts(last, Key5)).Text, StringComparison.Ordinal);

        var asked = _github.Requests.Count;
        issue5.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(12, 40), "AFTER-THE-LAST-READ one more thing.");
        Assert.DoesNotContain((await feed.PollAsync(since, NoReferences, Ct)).Sources, s => s.Source == Key5);
        Assert.DoesNotContain(_github.Requests.Skip(asked), r => Reads(r.Uri, 5));
    }

    [Fact]
    public async Task A_referenced_issue_answering_not_found_is_closed_as_one_leaving_the_set_with_no_excerpt_and_no_failure()
    {
        ResolvedReference[] referenced = [Issue(5, "Tune the pricing cache")];
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, referenced, Ct));

        _seeded.Repository.Remove(5);
        var last = await feed.PollAsync(since, referenced, Ct);
        var read = Read(last, Key5);
        since = After(last, since);

        Assert.Null(last.Failure);
        Assert.Null(read.Failure);
        Assert.Empty(read.Excerpts);
        Assert.NotNull(read.Watermark);

        // Still referenced, it may be asked for again, to see whether it came back; gone, it yields nothing and no failure.
        var next = await feed.PollAsync(since, referenced, Ct);
        Assert.Null(next.Failure);
        Assert.DoesNotContain(next.Sources, s => s.Source == Key5 && (s.Excerpts.Count > 0 || s.Failure is not null));
    }

    [Fact]
    public async Task A_baseline_places_the_issues_open_plans_reference_too()
    {
        ResolvedReference[] referenced = [Issue(4, "Publish the ledger ADR")];
        var feed = Feed();

        var baseline = await feed.BaselineAsync(referenced, Ct);

        var read = Read(baseline, Key4);
        Assert.Empty(read.Excerpts);
        Assert.NotNull(read.Watermark);
        Assert.Empty((await feed.PollAsync(After(baseline), referenced, Ct)).Sources);
    }

    [Fact]
    public async Task A_referenced_issue_unreadable_at_the_baseline_is_placed_at_the_baseline_time_then_its_later_comments_are_read_and_its_description_only_once_it_changes()
    {
        ResolvedReference[] referenced = [Issue(4, "Publish the ledger ADR")];
        _github.Fail($"/repos/{Owner}/{Repository}/issues/4", HttpStatusCode.InternalServerError, times: 2);
        var feed = Feed();

        var baseline = await feed.BaselineAsync(referenced, Ct);
        var placed = Read(baseline, Key4);
        Assert.Null(baseline.Failure);
        Assert.Null(placed.Failure);
        Assert.Empty(placed.Excerpts);
        Assert.NotNull(placed.Watermark);
        var since = After(baseline);

        // The baseline ran at 12:00; Luca's comment of 08:50 is before it, the one of 12:30 after.
        _seeded.Issue4.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(12, 30), "AFTER-THE-BASELINE the wiki link is fixed.");
        var first = await feed.PollAsync(since, referenced, Ct);
        since = After(first, since);

        var later = Assert.Single(Excerpts(first, Key4)).Text;
        Assert.EndsWith("[2026-11-04 13:30 +01:00] luca-moretti: AFTER-THE-BASELINE the wiki link is fixed.", later, StringComparison.Ordinal);
        Assert.DoesNotContain("Description of the work item", later, StringComparison.Ordinal);
        _seeded.Issue4.Describe("NEW-DESCRIPTION publish ADR-021 and ADR-022 on the wiki.", GitHubIssueSample.At(13, 0));
        var changed = Assert.Single(Excerpts(await feed.PollAsync(since, referenced, Ct), Key4));
        Assert.Equal("Description of the work item:\nNEW-DESCRIPTION publish ADR-021 and ADR-022 on the wiki.", changed.Text);
    }

    // ---- Failures, against the fake ----

    [Fact]
    public async Task Without_a_token_every_read_is_not_available_naming_the_setting_and_github_is_never_called()
    {
        var feed = Feed(token: null);

        var poll = await feed.PollAsync(Nothing, NoReferences, Ct);
        var baseline = await feed.BaselineAsync(NoReferences, Ct);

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

        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
        Assert.DoesNotContain(FakeGitHub.DefaultToken, poll.Failure!.Detail, StringComparison.Ordinal);
        Assert.Contains("GitHubTokens:example-gh", poll.Failure.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_token_fails_the_whole_feed_on_credentials()
    {
        const string wrong = "github_pat_wrong111111111111111111111111111111111111111";

        var poll = await Feed(token: wrong).PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
        Assert.DoesNotContain(wrong, poll.Failure!.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_failing_search_is_asked_twice_then_the_whole_feed_is_unreachable(HttpStatusCode status)
    {
        _github.Fail("/search/issues", status);

        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.Unreachable, poll.Failure?.Kind);
        Assert.Equal(2, _github.RequestsTo("/search/issues").Count);
    }

    [Fact]
    public async Task A_search_answer_of_an_unknown_shape_fails_the_whole_feed_as_format_not_understood()
    {
        _github.Answer("/search/issues", """{"total_count":1,"items":[{"number":"not a number"}]}""");

        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, poll.Failure?.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, SourceFailureKind.Unreachable)]
    [InlineData(HttpStatusCode.Forbidden, SourceFailureKind.Credentials)]
    public async Task One_issue_whose_comments_cannot_be_read_fails_alone_and_the_others_are_read(HttpStatusCode status, SourceFailureKind kind)
    {
        _github.Fail("/bar/issues/2/comments", status);

        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);

        Assert.Null(poll.Failure);
        var failed = Read(poll, Key2);
        Assert.Equal(kind, failed.Failure?.Kind);
        Assert.Null(failed.Watermark);
        Assert.Single(Excerpts(poll, Key3));
    }

    [Fact]
    public async Task A_referenced_issue_that_cannot_be_read_fails_alone_and_the_others_are_read()
    {
        _github.Fail("/bar/issues/4", HttpStatusCode.BadGateway);

        var poll = await Feed().PollAsync(Nothing, [Issue(4, "Publish the ledger ADR")], Ct);

        Assert.Null(poll.Failure);
        var failed = Read(poll, Key4);
        Assert.Equal(SourceFailureKind.Unreachable, failed.Failure?.Kind);
        Assert.Null(failed.Watermark);
        Assert.Single(Excerpts(poll, Key2));
        Assert.Single(Excerpts(poll, Key3));
    }

    [Fact]
    public async Task A_baseline_whose_search_fails_fails_whole_and_places_no_issue()
    {
        _github.Fail("/search/issues", HttpStatusCode.InternalServerError);

        var baseline = await Feed().BaselineAsync(NoReferences, Ct);

        Assert.Empty(baseline.Sources);
        Assert.Equal(SourceFailureKind.Unreachable, baseline.Failure?.Kind);
    }

    // ---- What a key stands for ----

    [Fact]
    public void The_web_page_of_an_issue_this_feed_reports_is_its_github_page_and_a_key_it_did_not_write_has_none()
    {
        var feed = Feed();

        Assert.Equal("https://github.com/example-gh/bar/issues/2", feed.WebUrl(Key2));
        Assert.Null(feed.WebUrl(GitHubIssueFeed.SourceOf("someone-else", Repository, 2)));
        Assert.Null(feed.WebUrl(GitHubPullRequestFeed.SourceOf(Owner, Repository, 1)));
        Assert.Null(feed.WebUrl(feed.Name));
    }

    [Fact]
    public void The_folder_of_an_issue_this_feed_reports_is_its_owner_and_repository_and_a_key_it_did_not_write_has_none()
    {
        var feed = Feed();

        Assert.Equal("example-gh/bar", feed.Folder(Key2, string.Empty));
        Assert.Null(feed.Folder(GitHubIssueFeed.SourceOf("someone-else", Repository, 2), string.Empty));
        Assert.Null(feed.Folder(GitHubPullRequestFeed.SourceOf(Owner, Repository, 1), string.Empty));
        Assert.Null(feed.Folder(feed.Name, string.Empty));
    }

    [Fact]
    public async Task The_issue_an_excerpt_names_is_the_one_the_work_tracker_resolves_from_its_number()
    {
        var poll = await Feed().PollAsync(Nothing, NoReferences, Ct);
        var tracker = new GitHubWorkTracker(new GitHubOptions(Owner, FakeGitHub.DefaultToken), () => new HttpClient(_github, disposeHandler: false), _time);

        var lookup = await tracker.LookUpAsync(Assert.IsType<WorkClaim>(tracker.Claim("example-gh/bar#2", null)), Ct);

        Assert.Equal(Assert.Single(lookup.Found), Assert.Single(Excerpts(poll, Key2)).Item);
    }
}
