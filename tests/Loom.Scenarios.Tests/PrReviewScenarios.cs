using System.Net;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Pull request reviews read by the daemon's own poll, from the fake Azure DevOps every daemon of the
/// tests talks to, on the daemon's fake clock. The daemon's first poll records the PRs read then at their current
/// threads and description, so a scenario changes its PRs after that poll unless it is about it.
/// </summary>
public sealed class PrReviewScenarios : IDisposable
{
    private const string Billing = "Billing";
    private const string BillingService = "billing-service";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    /// <summary>A daemon that reads the fake ADO's organisation with the PAT the fake accepts.</summary>
    private DaemonFactory Daemon(string? pat = FakeAdo.DefaultPat, string organization = "example") =>
        new(_root.Path, settings: new Dictionary<string, string?>
        {
            ["Sources:Ado:Organization"] = organization,
            ["AdoPat"] = pat,
        });

    /// <summary>Waits until the poll that started at <paramref name="at"/> has ended.</summary>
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

    private static FakePullRequest Migration(FakeAdo ado, DateTimeOffset created) =>
        ado.PullRequest(1301, Billing, BillingService, "Migrate the ledger tables", AdoPerson.Dario, created, "Moves LEDGER to the new schema.")
            .Reviewer(AdoPerson.Luca);

    private static ExtractedStep Cleanup() => Extracted.When(ExtractedTrigger.PrCompleted, "Open a work item to drop LEDGER_OLD", "PR 1301");

    [Fact]
    public async Task A_follow_up_agreed_in_a_review_thread_becomes_a_candidate_whose_step_references_the_pr()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var pr = Migration(daemon.Ado, t0);
        pr.Thread(t0.AddMinutes(1))
            .Comment(AdoPerson.Luca, t0.AddMinutes(1), "The cleanup of LEDGER_OLD does not belong here. Open a work item for it after the merge?")
            .Comment(AdoPerson.Dario, t0.AddMinutes(2), "Agreed, I will open the work item once this is merged.");
        daemon.Extraction.Yields(Extracted.Plan(Cleanup()));

        await NextPollAsync(daemon, mcp);

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal(SourceKind.PrReview, request.SourceKind);
        Assert.Contains("Pull request 1301 'Migrate the ledger tables'", request.Context, StringComparison.Ordinal);
        Assert.Contains("Dario Conti: Agreed, I will open the work item once this is merged.", request.Text, StringComparison.Ordinal);
        var candidate = Assert.Single(await CandidatesAsync(mcp));
        Assert.Equal(pr.SourceKey, candidate.GetProperty("source").GetString());
        var step = Assert.Single(candidate.GetProperty("steps").EnumerateArray());
        Assert.Contains("PR 1301", step.GetProperty("references").EnumerateArray().Select(r => r.GetProperty("text").GetString()));
    }

    [Fact]
    public async Task A_pr_with_no_new_comment_costs_no_llm_call_and_a_new_reply_sends_only_its_thread()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var pr = Migration(daemon.Ado, t0);
        var remark = pr.Thread(t0.AddMinutes(1), "/src/Ledger/LedgerMigration.cs", 42)
            .Comment(AdoPerson.Luca, t0.AddMinutes(1), "Rename tmp to subtotal.");
        pr.Thread(t0.AddMinutes(2)).Comment(AdoPerson.Luca, t0.AddMinutes(2), "OTHER-THREAD Is the rollback script tested?");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await NextPollAsync(daemon, mcp);
        Assert.Single(daemon.Extraction.Requests);

        await NextPollAsync(daemon, mcp);
        Assert.Single(daemon.Extraction.Requests);

        remark.Comment(AdoPerson.Dario, daemon.Time.GetUtcNow(), "Done.");
        await NextPollAsync(daemon, mcp);

        Assert.Equal(2, daemon.Extraction.Requests.Count);
        var text = daemon.Extraction.Requests[1].Text;
        Assert.Contains("Rename tmp to subtotal.", text, StringComparison.Ordinal);
        Assert.Contains("Dario Conti: Done.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("OTHER-THREAD", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_description_is_analysed_when_it_changed_and_not_otherwise()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        var pr = Migration(daemon.Ado, t0.AddDays(-1));
        await using var mcp = await StartedAsync(daemon);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        pr.Description = "Moves LEDGER to the new schema. After the merge I will open a work item to drop LEDGER_OLD.";
        await NextPollAsync(daemon, mcp);
        await NextPollAsync(daemon, mcp);

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal("Description of the pull request:\n" + pr.Description, request.Text);
    }

    [Fact]
    public async Task What_a_pr_held_before_the_daemons_first_poll_is_never_analysed_what_follows_is_and_a_later_pr_is_read_whole()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        var old = Migration(daemon.Ado, t0.AddDays(-3));
        var thread = old.Thread(t0.AddDays(-2))
            .Comment(AdoPerson.Luca, t0.AddDays(-2), "OLD-COMMENT Open a work item for the views after the merge?")
            .Comment(AdoPerson.Dario, t0.AddDays(-2).AddMinutes(5), "OLD-COMMENT Agreed.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await using var mcp = await StartedAsync(daemon);
        Assert.Empty(daemon.Extraction.Requests);

        thread.Comment(AdoPerson.Luca, t0.AddMinutes(5), "NEW-REPLY And the runbook too, please.");
        var later = daemon.Ado.PullRequest(1402, "Platform", "platform-docs", "ADR-021: tenant isolation", AdoPerson.Anna, t0.AddMinutes(6), "LATER-DESCRIPTION")
            .Reviewer(AdoPerson.Dario);
        later.Thread(t0.AddMinutes(7)).Comment(AdoPerson.Anna, t0.AddMinutes(7), "LATER-PR Can you review the isolation section?");
        await NextPollAsync(daemon, mcp);

        var texts = daemon.Extraction.Requests.Select(r => r.Text).ToList();
        Assert.Equal(2, texts.Count);
        Assert.Contains(texts, t => t.Contains("NEW-REPLY", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("LATER-DESCRIPTION", StringComparison.Ordinal) && t.Contains("LATER-PR", StringComparison.Ordinal));
        // The thread is sent whole, so its old comments come along as what the reply answers, never alone.
        Assert.DoesNotContain(texts, t => t.Contains("OLD-COMMENT", StringComparison.Ordinal) && !t.Contains("NEW-REPLY", StringComparison.Ordinal));
        Assert.DoesNotContain(texts, t => t.Contains("Moves LEDGER to the new schema.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_completed_pr_is_read_once_more_for_what_was_written_at_merge_time_then_never_again()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        var pr = Migration(daemon.Ado, t0.AddDays(-1));
        var thread = pr.Thread(t0.AddHours(-1)).Comment(AdoPerson.Luca, t0.AddHours(-1), "Looks good.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await using var mcp = await StartedAsync(daemon);

        thread.Comment(AdoPerson.Dario, t0.AddMinutes(5), "MERGE-TIME Merged. I will open the LEDGER_OLD work item tomorrow.");
        pr.Status = "completed";
        await NextPollAsync(daemon, mcp);
        var asked = daemon.Ado.Requests.Count;
        await NextPollAsync(daemon, mcp);

        Assert.Contains("MERGE-TIME", Assert.Single(daemon.Extraction.Requests).Text, StringComparison.Ordinal);
        Assert.DoesNotContain(daemon.Ado.Requests.Skip(asked), r => r.Uri.AbsolutePath.Contains("/pullRequests/1301", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_pr_whose_threads_cannot_be_read_is_listed_as_failing_while_the_other_prs_are_analysed()
    {
        using var daemon = Daemon();
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var broken = Migration(daemon.Ado, t0);
        broken.Thread(t0.AddMinutes(1)).Comment(AdoPerson.Luca, t0.AddMinutes(1), "BROKEN-PR a remark.");
        var fine = daemon.Ado.PullRequest(1402, "Platform", "platform-docs", "ADR-021: tenant isolation", AdoPerson.Anna, t0, "")
            .Reviewer(AdoPerson.Dario);
        fine.Thread(t0.AddMinutes(2)).Comment(AdoPerson.Anna, t0.AddMinutes(2), "FINE-PR Can you review it by Friday?");
        daemon.Ado.Fail("/pullRequests/1301/threads", HttpStatusCode.InternalServerError);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        await NextPollAsync(daemon, mcp);

        Assert.Contains("FINE-PR", Assert.Single(daemon.Extraction.Requests).Text, StringComparison.Ordinal);
        var failing = Assert.Single(await FailingSourcesAsync(mcp));
        Assert.Equal(broken.SourceKey, failing.GetProperty("source").GetString());
        Assert.Equal("unreachable", failing.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Without_a_pat_the_pr_feed_is_listed_as_not_available_and_sessions_are_still_read()
    {
        using var daemon = Daemon(pat: null);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        new ClaudeSessionFile(daemon.ProjectsDir, "3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f")
            .User(t0, "I will write the ADR.")
            .Write(t0);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        await NextPollAsync(daemon, mcp);

        // The work item feed, registered with the same organisation, is listed too (WorkItemScenarios).
        var failing = Assert.Single(await FailingSourcesAsync(mcp), f => f.GetProperty("source").GetString() == "ado-prs");
        Assert.Equal("ado-prs", failing.GetProperty("source").GetString());
        Assert.Equal("not_available", failing.GetProperty("kind").GetString());
        Assert.Contains("AdoPat", failing.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, failing.GetProperty("consecutiveFailures").GetInt32());
        Assert.Equal(SourceKind.ClaudeSession, Assert.Single(daemon.Extraction.Requests).SourceKind);
        Assert.Empty(daemon.Ado.Requests);
    }

    [Fact]
    public async Task Without_an_organisation_no_pr_is_read_and_nothing_is_reported_failing()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["AdoPat"] = FakeAdo.DefaultPat });
        var t0 = daemon.Time.GetUtcNow();
        Migration(daemon.Ado, t0.AddDays(-1));
        await using var mcp = await StartedAsync(daemon);

        await NextPollAsync(daemon, mcp);

        Assert.Empty(daemon.Ado.Requests);
        Assert.Empty(await FailingSourcesAsync(mcp));
    }
}
