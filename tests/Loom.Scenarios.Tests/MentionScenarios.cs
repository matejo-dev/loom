using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end through MCP: a condition bound to mentions when the plan is confirmed, or later with
/// <c>bind_condition</c>; a reply in a PR thread that names the user, read by the daemon's own PR feed from the fake Azure
/// DevOps or the fake GitHub; one <c>mention_match</c> decision quoting it; the step due only on the user's yes. The match
/// operation is stubbed at the level of its meaning; polls run on the fake clock and the scenario waits for each.
/// </summary>
public sealed class MentionScenarios : IDisposable
{
    private const string Files = "Files 04, 05 and 22 are in PR 1301";
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private DaemonFactory AdoDaemon() =>
        new(_root.Path, settings: new Dictionary<string, string?>
        {
            ["Sources:Ado:Organization"] = "example",
            ["AdoPat"] = FakeAdo.DefaultPat,
        });

    private DaemonFactory GitHubDaemon() =>
        new(_root.Path, settings: new Dictionary<string, string?>
        {
            ["Sources:GitHub:Organizations:0"] = "example-gh",
            ["GitHubTokens:example-gh"] = FakeGitHub.DefaultToken,
        });

    /// <summary>Pastes a text whose one step waits on <see cref="Files"/>, and returns the candidate and its step.</summary>
    private static async Task<(string PlanId, string StepId)> CandidateAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnConditions("Review the migration files", Files)));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Luca will add files 04, 05 and 22 to PR 1301; then I review them." }))
            .GetProperty("candidate").GetString()!;
        var plan = await mcp.CallAsync("get_plan", new { planId });
        return (planId, plan.GetProperty("plan").GetProperty("steps")[0].GetProperty("id").GetString()!);
    }

    private static async Task<JsonElement> StepAsync(LoomMcp mcp, string planId) =>
        (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0];

    private static async Task<JsonElement[]> MatchesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("list_decisions")).EnumerateArray().Where(d => d.GetProperty("kind").GetString() == "mention_match")];

    [Fact]
    public async Task A_reply_naming_the_user_in_the_pr_thread_is_proposed_as_the_condition_met_and_the_step_is_due_on_yes()
    {
        using var daemon = AdoDaemon();
        var ledger = daemon.Ado.PullRequest(1301, "Billing", "billing-service", "Migrate the ledger tables", AdoPerson.Dario, T0.AddDays(-1))
            .Reviewer(AdoPerson.Luca);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, stepId) = await CandidateAsync(daemon, mcp);
        var confirmed = await mcp.CallAsync("confirm_candidate", new { planId, bindings = new[] { new { stepId, condition = Files, mentions = true } } });
        var trigger = Assert.Single(confirmed.GetProperty("steps")[0].GetProperty("triggers").EnumerateArray());
        Assert.Equal(("user_asserted", true), (trigger.GetProperty("kind").GetString(), trigger.GetProperty("mentions").GetBoolean()));

        // Two days later Luca replies in the PR thread, naming the user.
        ledger.Thread(T0.AddDays(2)).Comment(AdoPerson.Luca, T0.AddDays(2), $"@<{AdoPerson.Dario.Id}> added the three files.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        daemon.MentionMatch.Pairs(Files, "added the three files");
        await Polls.AtAsync(daemon, mcp, T0.AddDays(2).AddMinutes(15));

        var match = Assert.Single(await MatchesAsync(mcp));
        Assert.Equal(stepId, Assert.Single(match.GetProperty("steps").EnumerateArray()).GetString());
        Assert.Equal(["yes", "no"], match.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
        var evidence = Assert.Single(match.GetProperty("evidence").EnumerateArray());
        Assert.Equal(("added the three files", "Luca Moretti"), (evidence.GetProperty("quote").GetString(), evidence.GetProperty("author").GetString()));
        Assert.Equal("pending", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        Assert.Single(daemon.MentionMatch.Requests);

        await mcp.CallAsync("answer_decision", new { decisionId = match.GetProperty("id").GetString(), answers = new[] { new { stepId, option = "yes" } } });

        Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        Assert.Empty(await MatchesAsync(mcp));
    }

    [Fact]
    public async Task On_github_a_condition_bound_later_with_bind_condition_is_checked_against_a_reply_naming_the_users_login()
    {
        using var daemon = GitHubDaemon();
        var pr = daemon.GitHub.Repository("example-gh", "billing-service").PullRequest(21, "Migrate the ledger tables", "feature/ledger");
        pr.Body = "Moves LEDGER to the new schema.";
        await using var mcp = await daemon.ConnectAsync();
        var (planId, stepId) = await CandidateAsync(daemon, mcp);
        await mcp.CallAsync("confirm_candidate", new { planId });

        var bound = await mcp.CallAsync("bind_condition", new { stepId, condition = Files, mentions = true });

        Assert.True(Assert.Single(bound.GetProperty("steps")[0].GetProperty("triggers").EnumerateArray()).GetProperty("mentions").GetBoolean());
        pr.Comment("luca-moretti", T0.AddHours(3), "@dario-conti added the three files.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        daemon.MentionMatch.Pairs(Files, "added the three files");
        await Polls.AtAsync(daemon, mcp, T0.AddHours(3).AddMinutes(15));

        var match = Assert.Single(await MatchesAsync(mcp));
        Assert.Equal("luca-moretti", Assert.Single(match.GetProperty("evidence").EnumerateArray()).GetProperty("author").GetString());
        var mentions = await mcp.CallAsync("list_mentions");
        Assert.Equal(
            "@dario-conti added the three files.",
            Assert.Single(mentions.GetProperty("mentions").EnumerateArray()).GetProperty("text").GetString());
        Assert.Equal(0, (await mcp.CallAsync("get_status")).GetProperty("mentionsNotAnalysed").GetInt32());
    }

    [Fact]
    public async Task Mentions_left_not_analysed_by_bad_output_are_counted_by_get_status_and_retried_with_retry_mentions()
    {
        using var daemon = AdoDaemon();
        var ledger = daemon.Ado.PullRequest(1301, "Billing", "billing-service", "Migrate the ledger tables", AdoPerson.Dario, T0.AddDays(-1))
            .Reviewer(AdoPerson.Luca);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, stepId) = await CandidateAsync(daemon, mcp);
        await mcp.CallAsync("confirm_candidate", new { planId, bindings = new[] { new { stepId, condition = Files, mentions = true } } });
        ledger.Thread(T0.AddHours(1)).Comment(AdoPerson.Luca, T0.AddHours(1), $"@<{AdoPerson.Dario.Id}> added the three files.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        daemon.MentionMatch.Fails(ExtractionStatus.Malformed);
        await Polls.AtAsync(daemon, mcp, T0.AddHours(1).AddMinutes(15));
        Assert.Equal(1, (await mcp.CallAsync("get_status")).GetProperty("mentionsNotAnalysed").GetInt32());

        daemon.MentionMatch.Pairs(Files, "added the three files");
        var retried = await mcp.CallAsync("retry_mentions");

        Assert.Equal("kept", Assert.Single(retried.EnumerateArray()).GetProperty("status").GetString());
        Assert.Single(await MatchesAsync(mcp));
        Assert.Equal(0, (await mcp.CallAsync("get_status")).GetProperty("mentionsNotAnalysed").GetInt32());
    }
}
