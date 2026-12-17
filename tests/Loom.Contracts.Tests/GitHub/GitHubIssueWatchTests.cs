using System.Net;
using System.Text;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.GitHub;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The contract of the GitHub tracker's read of a watched issue: an issue can only
/// close, so its one state is <c>closed</c>; closed as completed it has reached it, closed for any other reason it blocks
/// the steps waiting on it with that reason, reopened it no longer does. One call per watched issue. The shape cases run
/// recorded and against the fake GitHub. The fixtures under <c>GitHub/Fixtures</c> were written from GitHub's documented
/// shape of <c>GET /repos/{owner}/{repo}/issues/{number}</c>, and leave out its URL
/// fields, which no reserved host can stand for, and <c>author_association</c>, which a scan for personal names reads as a name. No case
/// calls GitHub.
/// </summary>
public sealed class GitHubIssueWatchTests : IDisposable
{
    private const string Owner = "example-gh";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new();
    private readonly FakeGitHubRepository _planning;
    private readonly FakeGitHubItem _study;

    public GitHubIssueWatchTests()
    {
        _planning = _github.Repository(Owner, "planning");
        _study = _planning.Issue(14, "Plan the Q1 study");
        _planning.PullRequest(12, "Draft the roadmap", "feature/q1-study");
    }

    public enum Mode
    {
        Recorded,
        Fake,
    }

    public void Dispose() => _github.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GitHubWorkTracker Tracker(HttpMessageHandler handler) =>
        new(new GitHubOptions(Owner, FakeGitHub.DefaultToken), () => new HttpClient(handler, disposeHandler: false), _time);

    private static string Locator(int number) => $$"""{"owner":"example-gh","repository":"planning","number":{{number}}}""";

    private static WatchedItem Issue(int number) =>
        new(ReferenceKind.WorkItem, Locator(number), null, new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero));

    private static ResolvedReference Study =>
        new("github:example-gh", ReferenceKind.WorkItem, Locator(14), "example-gh/planning#14", "Plan the Q1 study");

    /// <summary>Issue 14 in the state of the fixture <paramref name="fixture"/>, recorded or in the fake.</summary>
    private HttpMessageHandler World(Mode mode, string fixture, string state, string? reason)
    {
        if (mode == Mode.Recorded)
        {
            return new RecordedIssue(fixture);
        }

        _study.State = state;
        _study.StateReason = reason;
        return _github;
    }

    // ---- Shape cases, recorded and against the fake ----

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task An_issue_closed_as_completed_has_reached_closed(Mode mode)
    {
        var read = await Tracker(World(mode, "issue-14-closed-completed.json", "closed", "completed")).ReadWatchedAsync([Issue(14)], Ct);

        Assert.Null(read.Failure);
        var item = Assert.Single(read.Items);
        Assert.Equal(["closed"], item.Reached);
        Assert.Equal((false, (string?)null), (item.Completed, item.Blocked));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task An_issue_closed_as_not_planned_blocks_its_steps_with_the_reason_and_has_reached_nothing(Mode mode)
    {
        var read = await Tracker(World(mode, "issue-14-closed-not-planned.json", "closed", "not_planned")).ReadWatchedAsync([Issue(14)], Ct);

        var item = Assert.Single(read.Items);
        Assert.Empty(item.Reached);
        Assert.Contains("example-gh/planning#14", item.Blocked, StringComparison.Ordinal);
        Assert.Contains("not_planned", item.Blocked, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_reopened_issue_has_reached_nothing_and_blocks_nothing(Mode mode)
    {
        var read = await Tracker(World(mode, "issue-14-reopened.json", "open", "reopened")).ReadWatchedAsync([Issue(14)], Ct);

        var item = Assert.Single(read.Items);
        Assert.Equal((0, (string?)null), (item.Reached.Count, item.Blocked));
    }

    // ---- Against the fake ----

    [Theory]
    [InlineData("duplicate")]
    [InlineData("a_reason_loom_does_not_know")]
    public async Task An_issue_closed_for_any_other_reason_blocks_its_steps_with_that_reason(string reason)
    {
        var item = Assert.Single((await Tracker(World(Mode.Fake, "", "closed", reason)).ReadWatchedAsync([Issue(14)], Ct)).Items);

        Assert.Empty(item.Reached);
        Assert.Contains(reason, item.Blocked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_issue_closed_with_no_reason_recorded_counts_as_closed_as_completed()
    {
        var item = Assert.Single((await Tracker(World(Mode.Fake, "", "closed", null)).ReadWatchedAsync([Issue(14)], Ct)).Items);

        Assert.Equal(["closed"], item.Reached);
        Assert.Null(item.Blocked);
    }

    [Fact]
    public async Task An_issue_its_readable_repository_does_not_have_blocks_its_steps_and_is_no_failure()
    {
        var read = await Tracker(_github).ReadWatchedAsync([Issue(99)], Ct);

        Assert.Null(read.Failure);
        Assert.Contains("not found", Assert.Single(read.Items).Blocked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_watched_issue_and_pr_costs_one_call_per_read_however_many_items_name_it()
    {
        List<WatchedItem> items =
        [
            Issue(14),
            Issue(14) with { Since = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero) },
            new(ReferenceKind.PullRequest, Locator(12), null, new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero)),
        ];

        var read = await Tracker(_github).ReadWatchedAsync(items, Ct);

        Assert.Equal(3, read.Items.Count);
        Assert.Single(_github.RequestsTo("/issues/14"));
        Assert.Single(_github.RequestsTo("/pulls/12"));
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task The_states_of_an_issue_are_its_closing_alone_and_cost_no_call()
    {
        var states = await Tracker(_github).StatesAsync(Study, Ct);

        Assert.Null(states.Failure);
        Assert.Equal([new WorkItemTypeState("closed", "Completed")], states.States);
        Assert.Empty(_github.Requests);
    }

    /// <summary>The recorded mode: answers the read of issue 14 with one fixture file, any other read 404.</summary>
    private sealed class RecordedIssue(string fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            var path = Path.Combine(AppContext.BaseDirectory, "GitHub", "Fixtures", fixture);
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/repos/example-gh/planning/issues/14", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(File.ReadAllText(path, Encoding.UTF8), Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not Found","status":"404"}""", Encoding.UTF8, "application/json") });
        }
    }
}
