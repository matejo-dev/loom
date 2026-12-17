using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// GitHub pull request reviews read by the daemon's own poll, from the fake GitHub every daemon of the
/// tests talks to, on the daemon's fake clock. As for Azure DevOps, the daemon's first poll records the PRs read then at
/// their current position, so a scenario changes its PRs after that poll unless it is about it.
/// </summary>
public sealed class GitHubPrReviewScenarios : IDisposable
{
    private const string Owner = "example-gh";
    private const string Anna = "anna-ferri";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    /// <summary>A daemon that reads <see cref="Owner"/> with the token the fake accepts, and more owners when given.</summary>
    private DaemonFactory Daemon(params (string Owner, string? Token)[] more)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Sources:GitHub:Organizations:0"] = Owner,
            ["GitHubTokens:" + Owner] = FakeGitHub.DefaultToken,
        };
        for (var i = 0; i < more.Length; i++)
        {
            settings[$"Sources:GitHub:Organizations:{i + 1}"] = more[i].Owner;
            if (more[i].Token is { } token)
            {
                settings["GitHubTokens:" + more[i].Owner] = token;
            }
        }

        return new DaemonFactory(_root.Path, settings: settings);
    }

    private static Task PollEndedAsync(LoomMcp mcp, DateTimeOffset at) =>
        Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt") is { ValueKind: JsonValueKind.String } ended
                && ended.GetDateTimeOffset() == at,
            $"the poll of {at:O} ended");

    /// <summary>Connects and waits for the daemon's first poll, which records where reading starts.</summary>
    private static async Task<LoomMcp> StartedAsync(DaemonFactory daemon)
    {
        Directory.CreateDirectory(daemon.ProjectsDir);
        var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, daemon.Time.GetUtcNow());
        return mcp;
    }

    /// <summary>Moves the clock to the next poll and waits for it to end.</summary>
    private static async Task NextPollAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, daemon.Time.GetUtcNow());
    }

    private static async Task<JsonElement[]> CandidatesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("list_candidates")).EnumerateArray()];

    private static async Task<JsonElement[]> FailingSourcesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray()];

    private static FakeGitHubItem Release(FakeGitHub github)
    {
        var pr = github.Repository(Owner, "planning").PullRequest(12, "Release 2.4", "release/2.4");
        pr.Body = "Prepares release 2.4.";
        pr.RequestReview(Anna);
        return pr;
    }

    [Fact]
    public async Task A_follow_up_agreed_in_a_github_review_thread_becomes_a_candidate_whose_step_references_the_pr_resolved_on_github()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var pr = Release(daemon.GitHub);
        pr.ReviewThread("tests/RetryTests.cs", line: 30)
            .Comment(Anna, t0.AddMinutes(1), "This retry test is flaky. Open an issue for it, we fix it after the release.")
            .Comment(FakeGitHub.DefaultUser, t0.AddMinutes(2), "Agreed, I will open an issue after the release.");
        daemon.Extraction.Yields(Extracted.Plan(
            Extracted.When(ExtractedTrigger.PrCompleted, "Open an issue for the flaky retry test", "#12")));

        await NextPollAsync(daemon, mcp);

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal(SourceKind.PrReview, request.SourceKind);
        Assert.Equal("Pull request example-gh/planning#12 'Release 2.4', author dario-conti, the user (login dario-conti) is the author", request.Context);
        Assert.Contains("Thread on tests/RetryTests.cs, line 30", request.Text, StringComparison.Ordinal);
        Assert.Contains("dario-conti: Agreed, I will open an issue after the release.", request.Text, StringComparison.Ordinal);
        var candidate = Assert.Single(await CandidatesAsync(mcp));
        Assert.Equal("github-pr:example-gh/planning/12", candidate.GetProperty("source").GetString());
        var step = Assert.Single(candidate.GetProperty("steps").EnumerateArray());
        var reference = Assert.Single(step.GetProperty("references").EnumerateArray());
        Assert.Equal("#12", reference.GetProperty("text").GetString());

        // The PR's repository is the excerpt's origin, so "#12" is that repository's PR.
        var resolved = reference.GetProperty("resolved");
        Assert.Equal("github:example-gh", resolved.GetProperty("tracker").GetString());
        Assert.Equal("pull_request", resolved.GetProperty("kind").GetString());
        Assert.Equal("example-gh/planning#12", resolved.GetProperty("display").GetString());
        Assert.Equal("Release 2.4", resolved.GetProperty("title").GetString());
    }

    [Fact]
    public async Task What_a_github_pr_held_before_the_daemons_first_poll_is_never_analysed_what_follows_is_and_a_later_pr_is_read_whole()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        var old = Release(daemon.GitHub);
        old.Body = "OLD-DESCRIPTION Prepares release 2.4.";
        var thread = old.ReviewThread("src/Release.cs", line: 3)
            .Comment(Anna, t0.AddDays(-2), "OLD-COMMENT Bump the version in the changelog too?")
            .Comment(FakeGitHub.DefaultUser, t0.AddDays(-2).AddMinutes(5), "OLD-COMMENT Agreed.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await using var mcp = await StartedAsync(daemon);
        Assert.Empty(daemon.Extraction.Requests);

        thread.Comment(Anna, t0.AddMinutes(5), "NEW-REPLY And the release notes, please.");
        var later = daemon.GitHub.Repository(Owner, "platform-docs").PullRequest(7, "ADR-021: tenant isolation", "adr/021", author: Anna);
        later.Body = "LATER-DESCRIPTION";
        later.RequestReview(FakeGitHub.DefaultUser);
        later.Comment(Anna, t0.AddMinutes(7), "LATER-PR Can you review the isolation section?");
        await NextPollAsync(daemon, mcp);

        var texts = daemon.Extraction.Requests.Select(r => r.Text).ToList();
        Assert.Equal(2, texts.Count);
        Assert.Contains(texts, t => t.Contains("NEW-REPLY", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("LATER-DESCRIPTION", StringComparison.Ordinal) && t.Contains("LATER-PR", StringComparison.Ordinal));
        // The thread is sent whole, so its old comments come along as what the reply answers, never alone.
        Assert.DoesNotContain(texts, t => t.Contains("OLD-COMMENT", StringComparison.Ordinal) && !t.Contains("NEW-REPLY", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("OLD-DESCRIPTION", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_github_pr_with_nothing_new_costs_no_extraction_and_a_new_reply_sends_only_its_thread()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var pr = Release(daemon.GitHub);
        var remark = pr.ReviewThread("src/Release.cs", line: 3).Comment(Anna, t0.AddMinutes(1), "Rename tmp to version.");
        pr.ReviewThread("src/Notes.cs", line: 8).Comment(Anna, t0.AddMinutes(2), "OTHER-THREAD Is the rollback tested?");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await NextPollAsync(daemon, mcp);
        Assert.Single(daemon.Extraction.Requests);

        await NextPollAsync(daemon, mcp);
        Assert.Single(daemon.Extraction.Requests);

        remark.Comment(FakeGitHub.DefaultUser, daemon.Time.GetUtcNow(), "Done.");
        await NextPollAsync(daemon, mcp);

        Assert.Equal(2, daemon.Extraction.Requests.Count);
        var text = daemon.Extraction.Requests[1].Text;
        Assert.Contains("Rename tmp to version.", text, StringComparison.Ordinal);
        Assert.Contains("dario-conti: Done.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("OTHER-THREAD", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_github_owner_without_a_token_is_listed_as_failing_while_the_other_owners_prs_are_analysed()
    {
        using var daemon = Daemon(("other-gh", null));
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        Release(daemon.GitHub).Comment(Anna, t0.AddMinutes(1), "TOKEN-OWNER Can you tag the release tomorrow?");
        daemon.GitHub.Repository("other-gh", "tools").PullRequest(4, "Pin the formatter", "feature/pin").Body = "NO-TOKEN-OWNER";
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        await NextPollAsync(daemon, mcp);

        // The issue feed of the same owner, registered with the PR feed, fails beside it.
        var failing = Assert.Single(await FailingSourcesAsync(mcp), f => f.GetProperty("source").GetString() == "github-prs:other-gh");
        Assert.Equal("not_available", failing.GetProperty("kind").GetString());
        Assert.Contains("GitHubTokens:other-gh", failing.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("TOKEN-OWNER", Assert.Single(daemon.Extraction.Requests).Text, StringComparison.Ordinal);
        Assert.DoesNotContain(daemon.GitHub.Requests, r => r.Uri.ToString().Contains("other-gh", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_merged_github_pr_is_read_once_more_for_what_was_written_at_merge_time_then_never_again()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        var pr = Release(daemon.GitHub);
        pr.Comment(Anna, t0.AddHours(-1), "Looks good.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await using var mcp = await StartedAsync(daemon);

        pr.Comment(FakeGitHub.DefaultUser, t0.AddMinutes(5), "MERGE-TIME Merged. I will open the release-notes issue tomorrow.");
        pr.State = "closed";
        pr.MergedAt = t0.AddMinutes(6);
        await NextPollAsync(daemon, mcp);
        var asked = daemon.GitHub.Requests.Count;
        await NextPollAsync(daemon, mcp);

        Assert.Contains("MERGE-TIME", Assert.Single(daemon.Extraction.Requests).Text, StringComparison.Ordinal);
        Assert.DoesNotContain(daemon.GitHub.Requests.Skip(asked), r => r.Uri.AbsolutePath.Contains("/planning/", StringComparison.OrdinalIgnoreCase));
    }
}
