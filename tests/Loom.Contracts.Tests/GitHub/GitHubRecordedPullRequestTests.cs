using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.GitHub;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The GitHub PR feed and tracker on one PR in GitHub's response shape, under <c>GitHub/Fixtures</c> (see
/// <see cref="RecordedGitHub"/> for what the files hold). Every case runs on the files, and against the fake GitHub
/// seeded with the same PR, so that the fake the other cases use answers as the files do. No case calls GitHub.
/// </summary>
/// <remarks>
/// The PR, on an account whose owner and user are one login: its description; a review whose only content is one
/// line comment on <c>docs/test-pr.md</c>, line 7, so with an empty body; a conversation comment; a review with a
/// summary body. The user is its author and, through the two reviews, a reviewer too: the <c>author:@me</c> and
/// <c>reviewed-by:@me</c> searches both find it, <c>user-review-requested:@me</c> finds nothing.
/// </remarks>
public sealed class GitHubRecordedPullRequestTests : IDisposable
{
    private const string Owner = RecordedGitHub.Owner;
    private const string Title = "Test pull request for the feed read";
    private const string Branch = "test-pr";

    private const string Description =
        "A test pull request for loom's GitHub pull request feed. It adds one file and will be closed without merging.\n\n"
        + "Its branch is removed once it is closed.";

    private const string LineComment = "The second line needs a better example: I will write one before Friday.";
    private const string ConversationComment = "Conversation comment: I will check that the review thread is reported whole.";
    private const string ReviewSummary = "Review summary: looks good. I will open a follow-up issue for the fixtures.";

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key = GitHubPullRequestFeed.SourceOf(Owner, RecordedGitHub.Repository, 1);

    private static readonly ResolvedReference Pr1 = new(
        "github:example-gh", ReferenceKind.PullRequest, """{"owner":"example-gh","repository":"bar","number":1}""", "example-gh/bar#1", Title);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 11, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new(user: Owner);
    private readonly RecordedGitHub _recorded = new();

    public GitHubRecordedPullRequestTests()
    {
        // The recorded PR, in the fake: same logins, texts and times (UTC, to the second).
        var pr = _github.Repository(Owner, RecordedGitHub.Repository).PullRequest(1, Title, Branch, author: Owner);
        pr.Body = Description;
        pr.Review(Owner, "COMMENTED", At(4));
        pr.ReviewThread("docs/test-pr.md", line: 7).Comment(Owner, At(5), LineComment);
        pr.Comment(Owner, At(6), ConversationComment);
        pr.Review(Owner, "COMMENTED", At(7), ReviewSummary);
    }

    public enum Mode
    {
        Recorded,
        Fake,
    }

    public void Dispose()
    {
        _github.Dispose();
        _recorded.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int step) => new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero).AddMinutes(8 * step);

    private HttpMessageHandler World(Mode mode) => mode == Mode.Recorded ? _recorded : _github;

    private GitHubPullRequestFeed Feed(Mode mode) =>
        new(new GitHubOptions(Owner, FakeGitHub.DefaultToken), Zone, () => new HttpClient(World(mode), disposeHandler: false), _time);

    private GitHubWorkTracker Tracker(Mode mode) =>
        new(new GitHubOptions(Owner, FakeGitHub.DefaultToken), () => new HttpClient(World(mode), disposeHandler: false), _time);

    private static Dictionary<SourceKey, Watermark> After(FeedPoll poll)
    {
        var after = new Dictionary<SourceKey, Watermark>();
        foreach (var source in poll.Sources)
        {
            if (source.Watermark is { } watermark)
            {
                after[source.Source] = watermark;
            }
        }

        return after;
    }

    // ---- The PR feed ----

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_users_pr_found_by_two_of_the_three_searches_is_read_once(Mode mode)
    {
        var poll = await Feed(mode).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        Assert.Null(poll.Failure);
        var read = Assert.Single(poll.Sources);
        Assert.Equal("github-pr:example-gh/bar/1", read.Source.Value);
        Assert.Null(read.Failure);
        Assert.Single(read.Excerpts);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_pr_read_from_its_start_is_its_description_its_review_thread_its_conversation_and_its_review_summary(Mode mode)
    {
        var excerpt = Assert.Single(Assert.Single((await Feed(mode).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct)).Sources).Excerpts);

        // The review that holds the line comment has an empty body, as GitHub writes every review submitted with only
        // comments: it is left out, and its comment is read in its thread.
        Assert.Equal(
            "Description of the pull request:\n" + Description + "\n\n"
            + "Thread on docs/test-pr.md, line 7\n[2026-11-05 11:40 +01:00] example-gh: " + LineComment + "\n\n"
            + "Conversation on the pull request\n[2026-11-05 11:48 +01:00] example-gh: " + ConversationComment + "\n\n"
            + "Review by example-gh (commented)\n[2026-11-05 11:56 +01:00] example-gh: " + ReviewSummary,
            excerpt.Text);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_excerpt_is_a_pr_review_dated_by_its_review_summary_with_the_user_as_author_and_the_repository_as_its_origin(Mode mode)
    {
        var excerpt = Assert.Single(Assert.Single((await Feed(mode).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct)).Sources).Excerpts);

        Assert.Equal(SourceKind.PrReview, excerpt.Kind);
        Assert.Equal(At(7), excerpt.Timestamp);
        Assert.Equal(TimeSpan.FromHours(1), excerpt.Timestamp.Offset);
        Assert.Equal($"Pull request example-gh/bar#1 '{Title}', author example-gh, the user (login example-gh) is the author", excerpt.Context);
        Assert.Equal(new GitOrigin("https://github.com/example-gh/bar", null), excerpt.Origin);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_excerpt_names_the_pr_as_the_tracker_resolves_it_and_every_comment_and_review_body_as_the_users(Mode mode)
    {
        var excerpt = Assert.Single(Assert.Single((await Feed(mode).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct)).Sources).Excerpts);
        var tracker = Tracker(mode);
        var lookup = await tracker.LookUpAsync(Assert.IsType<WorkClaim>(tracker.Claim("example-gh/bar#1", null)), Ct);

        Assert.Equal(Pr1, excerpt.Item);
        Assert.Equal(Assert.Single(lookup.Found), excerpt.Item);
        Assert.Equal([LineComment, ConversationComment, ReviewSummary], excerpt.UserComments);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<ReportedMention>>(excerpt.Mentions));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_pr_unchanged_since_its_read_is_absent_from_the_next_poll(Mode mode)
    {
        var feed = Feed(mode);
        var since = After(await feed.PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct));

        Assert.Empty((await feed.PollAsync(since, [], Ct)).Sources);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_baseline_places_the_pr_at_its_current_position_with_no_excerpt_and_the_next_poll_finds_nothing_new(Mode mode)
    {
        var feed = Feed(mode);

        var baseline = await feed.BaselineAsync([], Ct);

        Assert.Null(baseline.Failure);
        var placed = Assert.Single(baseline.Sources);
        Assert.Equal(Key, placed.Source);
        Assert.Empty(placed.Excerpts);
        Assert.NotNull(placed.Watermark);
        Assert.Empty((await feed.PollAsync(After(baseline), [], Ct)).Sources);
    }

    [Fact]
    public async Task A_poll_of_the_recording_sends_the_three_searches_and_reads_the_pr_once()
    {
        await Feed(Mode.Recorded).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);

        var paths = _recorded.Requests.Select(r => r.AbsolutePath).ToList();
        Assert.Equal(3, paths.Count(p => p == "/search/issues"));
        Assert.Equal(
            ["/user", "/repos/example-gh/bar/pulls/1", "/repos/example-gh/bar/pulls/1/comments", "/repos/example-gh/bar/issues/1/comments", "/repos/example-gh/bar/pulls/1/reviews"],
            paths.Where(p => p != "/search/issues"));
    }

    // ---- The tracker ----

    [Theory]
    [InlineData(Mode.Recorded, "#1")]
    [InlineData(Mode.Recorded, "PR 1")]
    [InlineData(Mode.Recorded, "https://github.com/example-gh/bar/pull/1")]
    [InlineData(Mode.Fake, "#1")]
    public async Task A_number_that_is_a_pr_is_found_as_a_pr(Mode mode, string text)
    {
        var tracker = Tracker(mode);
        var claim = Assert.IsType<WorkClaim>(tracker.Claim(text, new GitOrigin("https://github.com/example-gh/bar.git", Branch)));

        Assert.Equal([Pr1], (await tracker.LookUpAsync(claim, Ct)).Found);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_pr_named_without_a_number_finds_the_open_pr_of_the_origins_branch(Mode mode)
    {
        var tracker = Tracker(mode);
        var claim = Assert.IsType<WorkClaim>(tracker.Claim("the PR", new GitOrigin("https://github.com/example-gh/bar.git", Branch)));

        Assert.Equal([Pr1], (await tracker.LookUpAsync(claim, Ct)).Found);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task An_open_pr_watched_is_neither_completed_nor_blocked(Mode mode)
    {
        var read = await Tracker(mode).ReadWatchedAsync(
            [new WatchedItem(ReferenceKind.PullRequest, Pr1.Locator, null, At(0))], Ct);

        Assert.Null(read.Failure);
        var item = Assert.Single(read.Items);
        Assert.Equal((false, (string?)null), (item.Completed, item.Blocked));
        Assert.Empty(item.Reached);
    }
}
