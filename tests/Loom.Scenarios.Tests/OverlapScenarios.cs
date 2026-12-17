using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end through MCP: a PR comment that moves the date of a confirmed step asks
/// "change this step?" and the step moves only on yes; the user's copy, posted on the PR, of a message drafted in a
/// session asks "mark this step done?" and the step is done only on yes. Azure DevOps is the fake the contract tests
/// use, read by the daemon's own PR feed; polls run on the fake clock and the scenario waits for each.
/// </summary>
public sealed class OverlapScenarios : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private DaemonFactory Daemon() =>
        new(_root.Path, settings: new Dictionary<string, string?>
        {
            ["Sources:Ado:Organization"] = "example",
            ["AdoPat"] = FakeAdo.DefaultPat,
        });

    /// <summary>Pastes a text the extraction reads as <paramref name="steps"/>, confirms the candidate, and returns its plan and first step.</summary>
    private static async Task<(string PlanId, string StepId)> ConfirmedAsync(DaemonFactory daemon, LoomMcp mcp, string text, params ExtractedStep[] steps)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(steps));
        var planId = (await mcp.CallAsync("add_source_text", new { text })).GetProperty("candidate").GetString()!;
        var plan = await mcp.CallAsync("confirm_candidate", new { planId });
        return (planId, plan.GetProperty("steps")[0].GetProperty("id").GetString()!);
    }

    private static async Task<JsonElement> StepAsync(LoomMcp mcp, string planId) =>
        (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0];

    private static async Task<JsonElement[]> DecisionsAsync(LoomMcp mcp, string kind) =>
        [.. (await mcp.CallAsync("list_decisions")).EnumerateArray().Where(d => d.GetProperty("kind").GetString() == kind)];

    [Fact]
    public async Task A_pr_comment_moving_a_review_deadline_asks_change_this_step_and_yes_moves_the_step_with_no_second_step()
    {
        using var daemon = Daemon();
        var adr = daemon.Ado.PullRequest(1402, "Platform", "platform-docs", "ADR-021: tenant isolation", AdoPerson.Anna, T0.AddDays(-2))
            .Reviewer(AdoPerson.Dario);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, stepId) = await ConfirmedAsync(
            daemon, mcp, "Anna asked me to review PR 1402 by Tuesday 10 November.",
            new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Time, [], ["PR 1402"], new DateOnly(2026, 11, 10), "Review the isolation section"));

        adr.Thread(T0.AddMinutes(5)).Comment(AdoPerson.Anna, T0.AddMinutes(5), "Dario, no rush: the review window now ends on 12 November.");
        daemon.Extraction.Yields(Extracted.Plan(
            new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Time, [], ["PR 1402"], new DateOnly(2026, 11, 12), "Review the isolation section by 12 November")));
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        Assert.Empty((await mcp.CallAsync("list_candidates")).EnumerateArray());
        var change = Assert.Single(await DecisionsAsync(mcp, "change_step"));
        Assert.Equal(stepId, Assert.Single(change.GetProperty("steps").EnumerateArray()).GetString());
        Assert.Equal(new DateTimeOffset(2026, 11, 12, 9, 0, 0, TimeSpan.Zero), change.GetProperty("newValue").GetProperty("dueAt").GetDateTimeOffset());
        Assert.Equal(new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero), Assert.Single((await StepAsync(mcp, planId)).GetProperty("triggers").EnumerateArray()).GetProperty("at").GetDateTimeOffset());

        await mcp.CallAsync("answer_decision", new { decisionId = change.GetProperty("id").GetString(), answers = new[] { new { stepId, option = "yes" } } });

        var trigger = Assert.Single((await StepAsync(mcp, planId)).GetProperty("triggers").EnumerateArray());
        Assert.Equal(("time", new DateTimeOffset(2026, 11, 12, 9, 0, 0, TimeSpan.Zero)), (trigger.GetProperty("kind").GetString(), trigger.GetProperty("at").GetDateTimeOffset()));
        Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
    }

    [Fact]
    public async Task The_users_copy_of_a_drafted_message_posted_on_the_pr_asks_mark_this_step_done_and_yes_marks_it()
    {
        const string line1 = "Thanks Luca, the cleanup of LEDGER_OLD moves to a separate work item.";
        const string line2 = "I will open it as soon as the migration is merged and link it here.";
        using var daemon = Daemon();
        var ledger = daemon.Ado.PullRequest(1301, "Billing", "billing-service", "Migrate the ledger tables", AdoPerson.Dario, T0.AddDays(-1))
            .Reviewer(AdoPerson.Luca);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, stepId) = await ConfirmedAsync(
            daemon, mcp, "USER: Draft my reply to Luca on PR 1301.\nASSISTANT: Here it is:\n> " + line1 + "\n> " + line2 + "\nUSER: Good, I will post it.",
            new ExtractedStep(ExtractedAction.SendMessage, ExtractedTrigger.Manual, [], ["PR 1301"], null, "Post the reply to Luca on PR 1301"));
        Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());

        ledger.Thread(T0.AddMinutes(5)).Comment(AdoPerson.Dario, T0.AddMinutes(5), line1 + "\n" + line2);
        daemon.Extraction.Yields(Extracted.Nothing());
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        var asked = Assert.Single(await DecisionsAsync(mcp, "mark_step_done"));
        Assert.Equal(stepId, Assert.Single(asked.GetProperty("steps").EnumerateArray()).GetString());
        Assert.Equal(["yes", "no"], asked.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
        Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());

        await mcp.CallAsync("answer_decision", new { decisionId = asked.GetProperty("id").GetString(), answers = new[] { new { stepId, option = "yes" } } });

        Assert.Equal("done", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        Assert.Empty(await DecisionsAsync(mcp, "mark_step_done"));
    }
}
