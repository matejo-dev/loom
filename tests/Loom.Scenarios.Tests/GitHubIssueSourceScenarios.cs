using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// GitHub issues read by the daemon's own poll, from the
/// fake GitHub every daemon of the tests talks to, on the daemon's fake clock: the open issues assigned to the user or
/// opened by the user, and those an open plan references, their description and comments analysed when they change and
/// their mentions checked against the conditions bound to mentions. The daemon's first poll records the issues read then
/// at their current position, so a scenario changes its issues after that poll, and waits for it first. The
/// extraction and the match operation are stubbed at the level of their meaning.
/// </summary>
public sealed class GitHubIssueSourceScenarios : IDisposable
{
    private const string Owner = "example-gh";
    private const string Anna = "anna-ferri";
    private const string Luca = "luca-moretti";
    private const string Decided = "the retention period is decided";
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    /// <summary>A daemon that reads <see cref="Owner"/>, with the token the fake accepts unless told otherwise.</summary>
    private DaemonFactory Daemon(string? token = FakeGitHub.DefaultToken)
    {
        var settings = new Dictionary<string, string?> { ["Sources:GitHub:Organizations:0"] = Owner };
        if (token is not null)
        {
            settings["GitHubTokens:" + Owner] = token;
        }

        return new DaemonFactory(_root.Path, settings: settings);
    }

    /// <summary>Issue 31 of the planning repository, opened by Anna and assigned to the user before the daemon starts.</summary>
    private static FakeGitHubItem KeysIssue(DaemonFactory daemon)
    {
        var issue = daemon.GitHub.Repository(Owner, "planning").Issue(31, "Rotate the export keys", author: Anna, created: T0.AddDays(-2));
        issue.Describe("Rotate the export keys before the audit.", T0.AddDays(-2));
        issue.AssignTo(FakeGitHub.DefaultUser, T0.AddDays(-2));
        return issue;
    }

    private static async Task<JsonElement[]> CandidatesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("list_candidates")).EnumerateArray()];

    private static async Task<JsonElement[]> FailingSourcesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray()];

    [Fact]
    public async Task On_github_an_issue_assigned_to_the_user_whose_description_changes_becomes_a_candidate_whose_plan_source_is_the_issue()
    {
        using var daemon = Daemon();
        var planning = daemon.GitHub.Repository(Owner, "planning");
        planning.PullRequest(12, "Release 2.4", "release/2.4", author: Anna);
        var issue = planning.Issue(31, "Rotate the export keys", author: Anna, created: T0.AddDays(-2))
            .Describe("Rotate the export keys before the audit.", T0.AddDays(-2))
            .AssignTo(FakeGitHub.DefaultUser, T0.AddDays(-2));
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);

        issue.Describe("Rotate the export keys before the audit.\n\nOnce #12 is merged I will update the export runbook.", T0.AddMinutes(5));
        daemon.Extraction.Yields(Extracted.Plan(Extracted.When(ExtractedTrigger.PrCompleted, "Update the export runbook", "#12")));
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal(SourceKind.WorkItem, request.SourceKind);
        Assert.Equal("Issue example-gh/planning#31 'Rotate the export keys' (open), the user (login dario-conti) is the assignee", request.Context);
        Assert.Equal("Description of the work item:\nRotate the export keys before the audit.\n\nOnce #12 is merged I will update the export runbook.", request.Text);
        var candidate = Assert.Single(await CandidatesAsync(mcp));
        Assert.Equal("github-issue:example-gh/planning/31", candidate.GetProperty("source").GetString());

        // The issue's repository is the excerpt's origin, so "#12" is that repository's PR.
        var reference = Assert.Single(Assert.Single(candidate.GetProperty("steps").EnumerateArray()).GetProperty("references").EnumerateArray());
        var resolved = reference.GetProperty("resolved");
        Assert.Equal(
            ("github:example-gh", "pull_request", "example-gh/planning#12"),
            (resolved.GetProperty("tracker").GetString(), resolved.GetProperty("kind").GetString(), resolved.GetProperty("display").GetString()));
    }

    [Fact]
    public async Task On_github_a_new_issue_comment_naming_the_users_login_is_proposed_as_the_condition_met_with_the_issue_as_its_source()
    {
        using var daemon = Daemon();
        var issue = KeysIssue(daemon);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnConditions("Configure the event store retention", Decided)));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Once the retention period is decided, I configure the event store." }))
            .GetProperty("candidate").GetString()!;
        var stepId = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("id").GetString()!;
        await mcp.CallAsync("confirm_candidate", new { planId, bindings = new[] { new { stepId, condition = Decided, mentions = true } } });

        // Two hours later Luca writes on the issue, naming the user by login.
        issue.Comment(Luca, T0.AddHours(2), "@dario-conti the retention period is decided: 90 days.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        daemon.MentionMatch.Pairs(Decided, "the retention period is decided: 90 days");
        await Polls.AtAsync(daemon, mcp, T0.AddHours(2).AddMinutes(15));

        var match = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray(), d => d.GetProperty("kind").GetString() == "mention_match");
        var evidence = Assert.Single(match.GetProperty("evidence").EnumerateArray());
        Assert.Equal(
            (Luca, "example-gh/planning#31 \"Rotate the export keys\""),
            (evidence.GetProperty("author").GetString(), evidence.GetProperty("source").GetString()));
        var mention = Assert.Single((await mcp.CallAsync("list_mentions")).GetProperty("mentions").EnumerateArray());
        Assert.Equal("@dario-conti the retention period is decided: 90 days.", mention.GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_github_issue_with_nothing_new_costs_no_extraction_call_and_no_comment_read_nor_does_a_change_of_its_labels()
    {
        using var daemon = Daemon();
        var issue = KeysIssue(daemon);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        issue.Comment(Anna, T0.AddMinutes(5), "The vault path changed, see the wiki.");
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));
        Assert.Contains("anna-ferri: The vault path changed, see the wiki.", Assert.Single(daemon.Extraction.Requests).Text, StringComparison.Ordinal);

        var asked = daemon.GitHub.Requests.Count;
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));
        Assert.DoesNotContain(daemon.GitHub.Requests.Skip(asked), r => r.Uri.AbsolutePath.EndsWith("/comments", StringComparison.Ordinal));

        issue.Changed(T0.AddMinutes(35));
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(45));

        Assert.Single(daemon.Extraction.Requests);
    }

    [Fact]
    public async Task A_github_issue_a_confirmed_plan_references_is_read_though_it_is_neither_assigned_to_nor_opened_by_the_user()
    {
        using var daemon = Daemon();
        var cache = daemon.GitHub.Repository(Owner, "planning").Issue(40, "Tune the pricing cache", author: Luca, created: T0.AddDays(-5))
            .AssignTo(Anna, T0.AddDays(-5));
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(new ExtractedStep(
            ExtractedAction.Remind, ExtractedTrigger.Condition, ["Anna is back"], ["example-gh/planning#40"], null, "Ask Anna about the pricing cache")));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "When Anna is back I ask her about example-gh/planning#40." }))
            .GetProperty("candidate").GetString()!;
        await mcp.CallAsync("confirm_candidate", new { planId });
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        cache.Comment(Anna, T0.AddMinutes(20), "The cache is tuned; Dario, the numbers are in the wiki.");
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));

        var request = Assert.Single(daemon.Extraction.Requests, r => r.SourceKind == SourceKind.WorkItem);
        Assert.Equal("Issue example-gh/planning#40 'Tune the pricing cache' (open), a plan of the user (login dario-conti) references it", request.Context);
        Assert.Contains("anna-ferri: The cache is tuned; Dario, the numbers are in the wiki.", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_token_the_github_issue_feed_is_listed_as_not_available_beside_the_pr_feed_and_github_is_never_called()
    {
        using var daemon = Daemon(token: null);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        var failing = await FailingSourcesAsync(mcp);
        var issues = Assert.Single(failing, f => f.GetProperty("source").GetString() == "github-issues:example-gh");
        Assert.Equal("not_available", issues.GetProperty("kind").GetString());
        Assert.Contains("GitHubTokens:example-gh", issues.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Single(failing, f => f.GetProperty("source").GetString() == "github-prs:example-gh");
        Assert.Empty(daemon.GitHub.Requests);
    }
}
