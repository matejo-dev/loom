using System.Net;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.GitHub;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The contract of the GitHub tracker's watched reads, against the fake GitHub the
/// scenario tests use, whose shapes follow GitHub's documentation: a watched PR merged is completed, closed without merging blocks its steps, open again
/// unblocks them; one call per watched PR. A watched issue's closing is in <c>GitHubIssueWatchTests</c>. No case calls
/// GitHub.
/// </summary>
public sealed class GitHubWatchedReadTests : IDisposable
{
    private const string Owner = "example-gh";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new();
    private readonly FakeGitHubRepository _planning;
    private readonly FakeGitHubItem _roadmap;

    public GitHubWatchedReadTests()
    {
        _planning = _github.Repository(Owner, "planning");
        _roadmap = _planning.PullRequest(12, "Draft the roadmap", "feature/q1-study");
        _planning.Issue(14, "Plan the Q1 study");
    }

    public void Dispose() => _github.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GitHubWorkTracker Tracker(string? token = FakeGitHub.DefaultToken) =>
        new(new GitHubOptions(Owner, token), () => new HttpClient(_github, disposeHandler: false), _time);

    private static string Locator(string repository, int number) =>
        $$"""{"owner":"example-gh","repository":"{{repository}}","number":{{number}}}""";

    private static WatchedItem Pr(string repository, int number) =>
        new(ReferenceKind.PullRequest, Locator(repository, number), null, new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData("open", false, false, false)]
    [InlineData("closed", true, true, false)]
    [InlineData("closed", false, false, true)]
    public async Task A_pr_merged_is_completed_closed_without_merging_blocks_and_open_is_nothing(string state, bool merged, bool completed, bool blocked)
    {
        _roadmap.State = state;
        _roadmap.MergedAt = merged ? _time.GetUtcNow().AddHours(-1) : null;

        var read = await Tracker().ReadWatchedAsync([Pr("planning", 12)], Ct);

        Assert.Null(read.Failure);
        var item = Assert.Single(read.Items);
        Assert.Equal((completed, blocked), (item.Completed, item.Blocked is not null));
        if (blocked)
        {
            Assert.Contains("example-gh/planning#12", item.Blocked, StringComparison.Ordinal);
            Assert.Contains("closed without merging", item.Blocked, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_pr_reopened_after_it_was_closed_is_open_again_and_no_longer_blocks()
    {
        _roadmap.State = "closed";
        var tracker = Tracker();
        Assert.NotNull(Assert.Single((await tracker.ReadWatchedAsync([Pr("planning", 12)], Ct)).Items).Blocked);

        _roadmap.State = "open";
        var item = Assert.Single((await tracker.ReadWatchedAsync([Pr("planning", 12)], Ct)).Items);

        Assert.Equal((false, (string?)null), (item.Completed, item.Blocked));
    }

    [Fact]
    public async Task Each_watched_pr_costs_one_call()
    {
        _planning.PullRequest(13, "Publish the roadmap", "feature/publish");

        var read = await Tracker().ReadWatchedAsync([Pr("planning", 12), Pr("planning", 13)], Ct);

        Assert.Equal(2, read.Items.Count);
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task A_pr_its_readable_repository_does_not_have_blocks_its_steps_and_is_no_failure()
    {
        var read = await Tracker().ReadWatchedAsync([Pr("planning", 99)], Ct);

        Assert.Null(read.Failure);
        Assert.Contains("not found", Assert.Single(read.Items).Blocked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pr_in_a_repository_the_token_does_not_reach_fails_the_read_instead_of_blocking()
    {
        var read = await Tracker().ReadWatchedAsync([Pr("secret", 1)], Ct);

        Assert.Empty(read.Items);
        Assert.NotNull(read.Failure);
    }

    [Fact]
    public async Task A_refused_token_fails_the_whole_read_on_credentials_without_the_token_in_the_detail()
    {
        var read = await Tracker(token: "github_pat_wrong").ReadWatchedAsync([Pr("planning", 12)], Ct);

        Assert.Empty(read.Items);
        Assert.Equal(SourceFailureKind.Credentials, read.Failure!.Kind);
        Assert.DoesNotContain("github_pat_wrong", read.Failure.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_token_the_read_fails_as_not_available_and_makes_no_call()
    {
        var read = await Tracker(token: null).ReadWatchedAsync([Pr("planning", 12)], Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, read.Failure!.Kind);
        Assert.Empty(_github.Requests);
    }

    [Fact]
    public async Task A_service_failing_twice_fails_the_read_as_unreachable()
    {
        _github.Fail("/pulls/12", HttpStatusCode.BadGateway);

        var read = await Tracker().ReadWatchedAsync([Pr("planning", 12)], Ct);

        Assert.Equal(SourceFailureKind.Unreachable, read.Failure!.Kind);
    }
}
