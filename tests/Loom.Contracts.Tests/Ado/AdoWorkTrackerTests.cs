using System.Net;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.Ado;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The contract of the work tracker over Azure DevOps, against the fake ADO the scenario tests use: the tracker id, the remotes it tracks, the reference
/// forms it claims at an origin, and what a claim's lookup finds, with its locator and display form. The PR shape is the
/// one the PR feed's fixtures were written in; the work item shape follows Learn ("Work Items - Get Work Item" with a
/// fields list). No case calls ADO.
/// </summary>
public sealed class AdoWorkTrackerTests : IDisposable
{
    private const string Org = "example";
    private const string Branch = "feature/migrate-ledger";
    private const string OrdersRemote = "https://dev.azure.com/example/Platform/_git/orders";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeAdo _ado = new(Org);

    public AdoWorkTrackerTests()
    {
        _ado.PullRequest(1301, "Platform", "orders", "Migrate the ledger", AdoPerson.Dario, new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero))
            .SourceBranch = Branch;
        // An earlier PR from the same branch, abandoned: not active, so not "the PR of the branch".
        var earlier = _ado.PullRequest(1302, "Platform", "orders", "Old ledger attempt", AdoPerson.Dario, new DateTimeOffset(2026, 10, 2, 9, 0, 0, TimeSpan.Zero));
        earlier.SourceBranch = Branch;
        earlier.Status = "abandoned";
        _ado.PullRequest(7001, "Architecture Board", "platform docs", "ADR streams", AdoPerson.Anna, new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero))
            .Status = "completed";
        _ado.WorkItem(4512, "Platform", "Split the export job");
    }

    public void Dispose() => _ado.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AdoWorkTracker Tracker(string? pat = FakeAdo.DefaultPat) =>
        new(new AdoPullRequestOptions(Org, pat, TimeZoneInfo.Utc), () => new HttpClient(_ado, disposeHandler: false), _time);

    private static GitOrigin InOrders(string? branch = Branch) => new(OrdersRemote, branch);

    private static GitOrigin OnGitHub() => new("https://github.com/example/tools.git", Branch);

    /// <summary>What the tracker finds for <paramref name="text"/> written at <paramref name="origin"/>, which it must claim.</summary>
    private static Task<WorkLookup> LookUpAsync(AdoWorkTracker tracker, string text, GitOrigin? origin = null) =>
        tracker.LookUpAsync(Assert.IsType<WorkClaim>(tracker.Claim(text, origin)), Ct);

    // ---- The tracker id ----

    [Fact]
    public void The_tracker_id_is_ado_and_the_organisation() =>
        Assert.Equal("ado:example", Tracker().Id);

    [Fact]
    public void A_notice_names_the_tracker_azure_devops_and_its_organisation() =>
        Assert.Equal("Azure DevOps (example)", Tracker().DisplayName);

    // ---- Is this remote ours ----

    [Theory]
    [InlineData("https://dev.azure.com/example/Platform/_git/orders")]
    [InlineData("https://dexter@dev.azure.com/example/Platform/_git/orders")]
    [InlineData("https://dev.azure.com/EXAMPLE/Platform/_git/orders")]
    [InlineData("https://example.visualstudio.com/Platform/_git/orders")]
    [InlineData("https://example.visualstudio.com/DefaultCollection/Platform/_git/orders")]
    [InlineData("git@ssh.dev.azure.com:v3/example/Platform/orders")]
    [InlineData("example@vs-ssh.visualstudio.com:v3/example/Platform/orders")]
    [InlineData("https://dev.azure.com/example/Architecture%20Board/_git/platform%20docs")]
    public void A_remote_of_the_organisation_in_any_of_its_url_forms_is_tracked(string url) =>
        Assert.True(Tracker().Tracks(url));

    [Theory]
    [InlineData("https://github.com/example/tools.git")]
    [InlineData("git@github.com:example/tools.git")]
    [InlineData("https://dev.azure.com/other/Platform/_git/orders")]
    [InlineData("https://other.visualstudio.com/Platform/_git/orders")]
    [InlineData("https://dev.azure.com/example/Platform")]
    [InlineData("C:/repos/orders")]
    [InlineData("not a url")]
    public void Any_other_remote_is_not_tracked(string url) =>
        Assert.False(Tracker().Tracks(url));

    [Fact]
    public void Telling_a_remote_makes_no_call()
    {
        Tracker().Tracks("https://dev.azure.com/example/Platform/_git/orders");

        Assert.Empty(_ado.Requests);
    }

    // ---- What it claims ----

    [Theory]
    [InlineData("PR 7001")]
    [InlineData("PR #7001")]
    [InlineData("pr 7001")]
    [InlineData("pull request 7001")]
    [InlineData("Pull Request #7001")]
    [InlineData("!7001")]
    [InlineData("la PR 7001")]
    public void A_pr_named_by_its_number_is_claimed_as_that_pr_even_in_text_with_no_origin(string text) =>
        Assert.Equal(new WorkClaim("pr 7001"), Tracker().Claim(text, null));

    [Theory]
    [InlineData("work item 4512")]
    [InlineData("Work Item #4512")]
    [InlineData("WI 4512")]
    [InlineData("#4512")]
    [InlineData("AB#4512")]
    [InlineData("Bug 4512")]
    [InlineData("task 4512")]
    [InlineData("User Story 4512")]
    [InlineData("Feature 4512")]
    [InlineData("Epic 4512")]
    public void A_work_item_named_by_its_number_is_claimed_as_that_work_item(string text) =>
        Assert.Equal(new WorkClaim("wi 4512"), Tracker().Claim(text, null));

    [Theory]
    [InlineData("7001")] // a bare number: a PR or a work item?
    [InlineData("PR 7001 and PR 7002")] // two numbers in one reference
    [InlineData("Luca Moretti")]
    [InlineData("the architecture sync")]
    [InlineData("the migration PR")] // no number, and text with no origin has no branch
    public void Any_other_reference_is_not_claimed(string text) =>
        Assert.Null(Tracker().Claim(text, null));

    [Theory]
    [InlineData("PR 7001", "pr 7001")]
    [InlineData("!7001", "pr 7001")]
    [InlineData("work item 4512", "wi 4512")]
    [InlineData("AB#4512", "wi 4512")]
    public void In_a_repository_outside_the_organisation_a_pr_or_work_item_named_in_full_is_still_claimed(string text, string claim) =>
        Assert.Equal(new WorkClaim(claim), Tracker().Claim(text, OnGitHub()));

    [Theory]
    [InlineData("#12", "https://github.com/example/tools.git")] // most likely an issue of that repository
    [InlineData("#4512", "https://github.com/example/tools.git")] // the organisation has this one, but the text does not say it is the organisation's
    [InlineData("#4512", "https://dev.azure.com/other/Platform/_git/orders")] // another organisation's 4512
    public void In_a_repository_outside_the_organisation_a_bare_number_sign_is_someone_elses_and_is_not_claimed(string text, string remote) =>
        Assert.Null(Tracker().Claim(text, new GitOrigin(remote, Branch)));

    [Fact]
    public void In_a_repository_of_the_organisation_a_bare_number_sign_is_its_work_item() =>
        Assert.Equal(new WorkClaim("wi 4512"), Tracker().Claim("#4512", InOrders()));

    [Theory]
    [InlineData("the migration PR")]
    [InlineData("the PR")]
    [InlineData("this pull request")]
    [InlineData("la PR")]
    public void A_pr_named_without_a_number_in_a_repository_of_the_organisation_is_claimed_as_the_pr_of_its_branch(string text) =>
        Assert.Equal(new WorkClaim("branch Platform/orders/feature/migrate-ledger"), Tracker().Claim(text, InOrders()));

    [Fact]
    public void The_branch_claim_names_the_repository_whatever_url_form_its_remote_is_written_in() =>
        Assert.Equal(
            Tracker().Claim("the PR", InOrders()),
            Tracker().Claim("the PR", new GitOrigin("git@ssh.dev.azure.com:v3/example/Platform/orders", Branch)));

    [Fact]
    public void A_number_named_in_a_session_wins_over_the_sessions_branch() =>
        Assert.Equal(new WorkClaim("pr 7001"), Tracker().Claim("the PR 7001", InOrders()));

    [Fact]
    public void A_pr_named_without_a_number_is_not_claimed_on_several_branches_without_an_origin_or_outside_the_organisation()
    {
        var tracker = Tracker();

        Assert.Null(tracker.Claim("the PR", InOrders(branch: null)));
        Assert.Null(tracker.Claim("the PR", null));
        Assert.Null(tracker.Claim("the PR", OnGitHub()));
    }

    [Fact]
    public void Claiming_makes_no_call()
    {
        var tracker = Tracker();

        tracker.Claim("PR 7001", null);
        tracker.Claim("work item 4512", OnGitHub());
        tracker.Claim("the PR", InOrders());

        Assert.Empty(_ado.Requests);
    }

    // ---- Lookups ----

    [Fact]
    public async Task A_pr_is_found_by_id_in_the_organisation_whatever_its_status_and_project()
    {
        var lookup = await LookUpAsync(Tracker(), "PR 7001");

        Assert.Null(lookup.Failure);
        Assert.Equal(
            new ResolvedReference(
                "ado:example", ReferenceKind.PullRequest, """{"project":"Architecture Board","repository":"platform docs","id":7001}""",
                "PR 7001", "ADR streams"),
            Assert.Single(lookup.Found));
        Assert.Equal("/example/_apis/git/pullrequests/7001", Assert.Single(_ado.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task A_work_item_is_found_by_id_with_its_project_and_title()
    {
        var lookup = await LookUpAsync(Tracker(), "AB#4512");

        Assert.Null(lookup.Failure);
        Assert.Equal(
            new ResolvedReference("ado:example", ReferenceKind.WorkItem, """{"project":"Platform","id":4512}""", "work item 4512", "Split the export job"),
            Assert.Single(lookup.Found));
    }

    [Fact]
    public async Task The_active_prs_of_a_branch_are_those_of_that_repository_from_that_branch()
    {
        _ado.PullRequest(1303, "Platform", "billing", "Same branch name, other repository", AdoPerson.Dario, new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero))
            .SourceBranch = Branch;
        _ado.PullRequest(1304, "Platform", "orders", "Another branch", AdoPerson.Dario, new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero));

        var lookup = await LookUpAsync(Tracker(), "the migration PR", new GitOrigin("git@ssh.dev.azure.com:v3/example/Platform/orders", Branch));

        Assert.Null(lookup.Failure);
        Assert.Equal(["PR 1301"], lookup.Found.Select(r => r.Display));
        var request = Assert.Single(_ado.Requests).Uri;
        Assert.Equal("/example/Platform/_apis/git/repositories/orders/pullrequests", request.AbsolutePath);
        Assert.Contains("searchCriteria.sourceRefName=refs%2Fheads%2Ffeature%2Fmigrate-ledger", request.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("searchCriteria.status=active", request.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_pr_found_by_id_and_by_branch_carries_an_equal_tracker_and_locator()
    {
        var tracker = Tracker();

        var byId = Assert.Single((await LookUpAsync(tracker, "PR 1301")).Found);
        var byBranch = Assert.Single((await LookUpAsync(tracker, "the PR", InOrders())).Found);

        Assert.Equal(byId, byBranch);
        Assert.Equal(("ado:example", """{"project":"Platform","repository":"orders","id":1301}"""), (byBranch.Tracker, byBranch.Locator));
    }

    [Fact]
    public async Task Every_lookup_is_a_get_with_the_pat_and_the_header_that_stops_the_sign_in_redirect()
    {
        var tracker = Tracker();
        await LookUpAsync(tracker, "PR 1301");
        await LookUpAsync(tracker, "work item 4512");
        await LookUpAsync(tracker, "the PR", InOrders());

        Assert.Equal(3, _ado.Requests.Count);
        Assert.All(_ado.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("Suppress", r.FedAuthRedirect);
            Assert.NotNull(r.Authorization);
        });
    }

    [Theory]
    [InlineData("PR 99999")]
    [InlineData("work item 99999")]
    public async Task An_id_that_does_not_exist_is_found_nowhere_and_is_not_a_failure(string text)
    {
        var lookup = await LookUpAsync(Tracker(), text);

        Assert.Null(lookup.Failure);
        Assert.Empty(lookup.Found);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Any_other_failure_is_a_lookup_that_could_not_be_asked_and_never_carries_the_pat(HttpStatusCode status)
    {
        _ado.Fail("pullrequests", status);

        var lookup = await LookUpAsync(Tracker(), "PR 1301");

        Assert.Empty(lookup.Found);
        Assert.False(string.IsNullOrWhiteSpace(lookup.Failure));
        Assert.DoesNotContain(FakeAdo.DefaultPat, lookup.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_pat_answered_with_the_sign_in_page_could_not_be_asked()
    {
        _ado.Pat = "another-pat";

        var lookup = await LookUpAsync(Tracker(), "work item 4512");

        Assert.Empty(lookup.Found);
        Assert.NotNull(lookup.Failure);
    }

    [Fact]
    public async Task Without_a_pat_no_lookup_is_sent_and_each_could_not_be_asked()
    {
        var tracker = Tracker(pat: null);

        Assert.NotNull((await LookUpAsync(tracker, "PR 1301")).Failure);
        Assert.NotNull((await LookUpAsync(tracker, "work item 4512")).Failure);
        Assert.NotNull((await LookUpAsync(tracker, "the PR", InOrders())).Failure);
        Assert.Empty(_ado.Requests);
    }

    // ---- Web pages ----

    [Fact]
    public async Task The_web_page_of_a_pr_or_work_item_it_resolved_is_written_from_the_locator_with_names_escaped_and_no_call()
    {
        var tracker = Tracker();
        var pr = Assert.Single((await LookUpAsync(tracker, "PR 7001")).Found);
        var item = Assert.Single((await LookUpAsync(tracker, "work item 4512")).Found);
        var calls = _ado.Requests.Count;

        Assert.Equal("https://dev.azure.com/example/Architecture%20Board/_git/platform%20docs/pullrequest/7001", tracker.WebUrl(pr));
        Assert.Equal("https://dev.azure.com/example/Platform/_workitems/edit/4512", tracker.WebUrl(item));
        Assert.Equal(calls, _ado.Requests.Count);
    }
}
