using System.Net;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.GitHub;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The contract of the work tracker over GitHub, against the fake GitHub the scenario tests use: the tracker id, the remotes it tracks, the
/// reference forms it claims at an origin, and what a claim's lookup finds, with its locator and display form. The
/// shapes follow GitHub's documentation; no case calls GitHub.
/// </summary>
public sealed class GitHubWorkTrackerTests : IDisposable
{
    private const string Owner = "example-gh";
    private const string PlanningRemote = "https://github.com/example-gh/planning.git";
    private const string Branch = "feature/q1-study";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new();

    public GitHubWorkTrackerTests()
    {
        var planning = _github.Repository(Owner, "planning");
        planning.Issue(14, "Plan the Q1 study");
        planning.PullRequest(12, "Draft the roadmap", Branch);
        // An earlier PR from the same branch, closed: not open, so not "the PR of the branch".
        planning.PullRequest(9, "Old roadmap attempt", Branch).State = "closed";
        _github.Repository(Owner, "tools").Issue(3, "Pin the formatter");
    }

    public void Dispose() => _github.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GitHubWorkTracker Tracker(string? token = FakeGitHub.DefaultToken) =>
        new(new GitHubOptions(Owner, token), () => new HttpClient(_github, disposeHandler: false), _time);

    private static GitOrigin InPlanning(string? branch = Branch) => new(PlanningRemote, branch);

    private static GitOrigin OnAdo() => new("https://dev.azure.com/example/Platform/_git/orders", Branch);

    private static Task<WorkLookup> LookUpAsync(GitHubWorkTracker tracker, string text, GitOrigin? origin = null) =>
        tracker.LookUpAsync(Assert.IsType<WorkClaim>(tracker.Claim(text, origin)), Ct);

    private static ResolvedReference Issue14 => new(
        "github:example-gh", ReferenceKind.WorkItem, """{"owner":"example-gh","repository":"planning","number":14}""", "example-gh/planning#14", "Plan the Q1 study");

    private static ResolvedReference Pr12 => new(
        "github:example-gh", ReferenceKind.PullRequest, """{"owner":"example-gh","repository":"planning","number":12}""", "example-gh/planning#12", "Draft the roadmap");

    // ---- The tracker id ----

    [Fact]
    public void The_tracker_id_is_github_and_the_owner() =>
        Assert.Equal("github:example-gh", Tracker().Id);

    [Fact]
    public void A_notice_names_the_tracker_github_and_its_owner() =>
        Assert.Equal("GitHub (example-gh)", Tracker().DisplayName);

    // ---- Is this remote ours ----

    [Theory]
    [InlineData("https://github.com/example-gh/planning")]
    [InlineData("https://github.com/example-gh/planning.git")]
    [InlineData("https://github.com/example-gh/planning/")]
    [InlineData("https://github.com/Example-GH/planning.git")]
    [InlineData("https://dario@github.com/example-gh/planning.git")]
    [InlineData("git@github.com:example-gh/planning.git")]
    [InlineData("ssh://git@github.com/example-gh/planning.git")]
    public void A_remote_of_the_owner_in_any_of_its_url_forms_is_tracked(string url) =>
        Assert.True(Tracker().Tracks(url));

    [Theory]
    [InlineData("https://github.com/other-owner/planning.git")]
    [InlineData("git@github.com:other-owner/planning.git")]
    [InlineData("https://dev.azure.com/example/Platform/_git/orders")]
    [InlineData("https://gitlab.com/example-gh/planning.git")]
    [InlineData("https://github.com/example-gh")]
    [InlineData("https://github.example.org/example-gh/planning.git")]
    public void Any_other_remote_is_not_tracked(string url) =>
        Assert.False(Tracker().Tracks(url));

    // ---- What it claims, and where ----

    [Theory]
    [InlineData("#14")]
    [InlineData("issue #14")]
    [InlineData("PR 12")]
    [InlineData("PR #12")]
    [InlineData("pull request 12")]
    [InlineData("pr#12")]
    public void In_a_repository_of_the_owner_a_number_sign_or_a_pr_word_with_one_number_is_claimed(string text) =>
        Assert.NotNull(Tracker().Claim(text, InPlanning()));

    [Theory]
    [InlineData("#14")]
    [InlineData("PR 12")]
    [InlineData("pull request 12")]
    public void Outside_a_repository_of_the_owner_a_number_sign_or_a_pr_word_is_not_claimed(string text)
    {
        var tracker = Tracker();

        Assert.Null(tracker.Claim(text, null));
        Assert.Null(tracker.Claim(text, OnAdo()));
        Assert.Null(tracker.Claim(text, new GitOrigin("https://github.com/other-owner/planning.git", Branch)));
    }

    [Theory]
    [InlineData("work item 14")]
    [InlineData("AB#14")]
    [InlineData("!12")]
    [InlineData("bug 14")]
    [InlineData("14")]
    [InlineData("#14 and #15")]
    [InlineData("PR 12, see also #14")]
    public void Azure_devops_forms_a_bare_number_and_a_text_with_several_numbers_are_never_claimed(string text) =>
        Assert.Null(Tracker().Claim(text, InPlanning()));

    [Theory]
    [InlineData("example-gh/planning#14")]
    [InlineData("Example-GH/Planning#14")]
    [InlineData("https://github.com/example-gh/planning/issues/14")]
    [InlineData("https://github.com/example-gh/planning/pull/14")]
    [InlineData("https://github.com/example-gh/planning/pull/14/files")]
    [InlineData("see https://github.com/example-gh/planning/issues/14#issuecomment-1")]
    public async Task A_url_or_owner_repo_number_of_the_owner_is_claimed_anywhere_and_finds_the_same_item(string text)
    {
        var tracker = Tracker();

        foreach (var origin in new GitOrigin?[] { null, OnAdo(), InPlanning() })
        {
            Assert.Equal([Issue14], (await LookUpAsync(tracker, text, origin)).Found);
        }
    }

    [Theory]
    [InlineData("other-owner/planning#14")]
    [InlineData("https://github.com/other-owner/planning/issues/14")]
    public void A_url_or_owner_repo_number_of_another_owner_is_not_claimed(string text) =>
        Assert.Null(Tracker().Claim(text, InPlanning()));

    [Fact]
    public void The_same_number_in_two_repositories_of_the_owner_makes_two_claims()
    {
        var tracker = Tracker();

        Assert.NotEqual(
            tracker.Claim("#3", InPlanning()),
            tracker.Claim("#3", new GitOrigin("https://github.com/example-gh/tools.git", Branch)));
        Assert.Equal(tracker.Claim("#14", InPlanning()), tracker.Claim("example-gh/planning#14", null));
    }

    // ---- What a lookup finds ----

    [Fact]
    public async Task A_number_sign_finds_the_issue_with_its_tracker_kind_locator_display_and_title() =>
        Assert.Equal([Issue14], (await LookUpAsync(Tracker(), "#14", InPlanning())).Found);

    [Theory]
    [InlineData("#12")]
    [InlineData("PR 12")]
    [InlineData("https://github.com/example-gh/planning/pull/12")]
    public async Task A_number_that_is_a_pr_is_found_as_a_pr(string text) =>
        Assert.Equal([Pr12], (await LookUpAsync(Tracker(), text, InPlanning())).Found);

    [Fact]
    public async Task A_pr_word_on_an_issue_number_finds_the_issue_because_the_number_space_is_shared() =>
        Assert.Equal([Issue14], (await LookUpAsync(Tracker(), "PR 14", InPlanning())).Found);

    [Fact]
    public async Task Owner_and_repository_are_written_as_github_spells_them_whatever_the_case_of_the_text()
    {
        var found = Assert.Single((await LookUpAsync(Tracker(), "#14", new GitOrigin("https://github.com/EXAMPLE-GH/Planning", Branch))).Found);

        Assert.Equal(Issue14, found);
    }

    [Fact]
    public async Task A_number_the_repository_does_not_have_finds_nothing()
    {
        var lookup = await LookUpAsync(Tracker(), "#77", InPlanning());

        Assert.Empty(lookup.Found);
        Assert.Null(lookup.Failure);
    }

    [Fact]
    public async Task A_number_in_a_repository_the_token_does_not_reach_could_not_be_asked_rather_than_not_found()
    {
        // GitHub answers 404 both for a missing number and for a repository the token cannot see; only the second must
        // stop another tracker from binding the text (rule 3).
        var lookup = await LookUpAsync(Tracker(), "#14", new GitOrigin("https://github.com/example-gh/secret.git", Branch));

        Assert.Empty(lookup.Found);
        Assert.NotNull(lookup.Failure);
    }

    // ---- The branch route ----

    [Theory]
    [InlineData("the PR")]
    [InlineData("the roadmap pull request")]
    public async Task A_pr_named_without_a_number_finds_the_open_pr_of_the_origins_branch(string text) =>
        Assert.Equal([Pr12], (await LookUpAsync(Tracker(), text, InPlanning())).Found);

    [Fact]
    public async Task A_branch_with_no_open_pr_finds_nothing() =>
        Assert.Empty((await LookUpAsync(Tracker(), "the PR", InPlanning("feature/nothing-yet"))).Found);

    [Fact]
    public void The_branch_route_needs_an_origin_of_the_owner_with_a_branch()
    {
        var tracker = Tracker();

        Assert.Null(tracker.Claim("the PR", InPlanning(branch: null)));
        Assert.Null(tracker.Claim("the PR", OnAdo()));
        Assert.Null(tracker.Claim("the PR", null));
        Assert.Null(tracker.Claim("the architecture sync", InPlanning()));
    }

    // ---- Failures and what every call carries ----

    [Fact]
    public async Task Without_a_token_a_lookup_could_not_ask_and_github_is_not_called()
    {
        var lookup = await LookUpAsync(Tracker(token: null), "#14", InPlanning());

        Assert.NotNull(lookup.Failure);
        Assert.Contains("GitHubTokens:example-gh", lookup.Failure, StringComparison.Ordinal);
        Assert.Empty(_github.Requests);
    }

    [Fact]
    public async Task A_refused_token_could_not_ask_and_the_detail_never_carries_the_token()
    {
        var lookup = await LookUpAsync(Tracker(token: "github_pat_wrong"), "#14", InPlanning());

        Assert.NotNull(lookup.Failure);
        Assert.DoesNotContain("github_pat_wrong", lookup.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_busy_service_is_asked_once_more_after_retry_after_then_answers()
    {
        _github.Fail("/issues/14", HttpStatusCode.TooManyRequests, times: 1, ("Retry-After", "0"));

        Assert.Equal([Issue14], (await LookUpAsync(Tracker(), "#14", InPlanning())).Found);
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task A_rate_limit_answered_as_403_with_no_requests_left_is_not_a_refused_token_and_is_retried()
    {
        var reset = _time.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        _github.Fail("/issues/14", HttpStatusCode.Forbidden, times: 1, ("x-ratelimit-remaining", "0"), ("x-ratelimit-reset", reset));

        Assert.Equal([Issue14], (await LookUpAsync(Tracker(), "#14", InPlanning())).Found);
    }

    [Fact]
    public async Task A_service_failing_twice_could_not_be_asked()
    {
        _github.Fail("/issues/14", HttpStatusCode.BadGateway);

        var lookup = await LookUpAsync(Tracker(), "#14", InPlanning());

        Assert.Empty(lookup.Found);
        Assert.NotNull(lookup.Failure);
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task Every_call_is_a_get_with_the_token_as_bearer_and_the_pinned_api_version()
    {
        await LookUpAsync(Tracker(), "#14", InPlanning());
        await LookUpAsync(Tracker(), "the PR", InPlanning());
        await LookUpAsync(Tracker(), "#14", new GitOrigin("https://github.com/example-gh/secret.git", Branch));

        Assert.NotEmpty(_github.Requests);
        Assert.All(_github.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("Bearer " + FakeGitHub.DefaultToken, r.Authorization);
            Assert.Equal("2022-11-28", r.ApiVersion);
            Assert.Equal("api.github.com", r.Uri.Host);
        });
    }

    [Fact]
    public void The_options_never_print_the_token() =>
        Assert.DoesNotContain(FakeGitHub.DefaultToken, new GitHubOptions(Owner, FakeGitHub.DefaultToken).ToString(), StringComparison.Ordinal);

    // ---- Web pages ----

    [Fact]
    public void The_web_page_of_a_pr_or_an_issue_it_resolved_is_its_github_page_written_from_the_locator()
    {
        var tracker = Tracker();

        Assert.Equal("https://github.com/example-gh/planning/pull/12", tracker.WebUrl(Pr12));
        Assert.Equal("https://github.com/example-gh/planning/issues/14", tracker.WebUrl(Issue14));
        Assert.Empty(_github.Requests);
    }
}
