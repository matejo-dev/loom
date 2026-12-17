using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// A GitHub issue's closing through MCP: a step waiting on an issue waits on it
/// closing, the only state GitHub gives an issue to reach; closed as completed it is due at the next poll, closed for any
/// other reason it is blocked with the reason, reopened it is not. GitHub is the fake the contract tests use; polls run on
/// the fake clock.
/// </summary>
public sealed class GitHubIssueScenarios : IDisposable
{
    private const string Owner = "example-gh";
    private const string Study = "example-gh/planning#14";
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private DaemonFactory Daemon() => new(_root.Path, settings: new Dictionary<string, string?>
    {
        ["Sources:GitHub:Organizations:0"] = Owner,
        ["GitHubTokens:" + Owner] = FakeGitHub.DefaultToken,
    });

    private static FakeGitHubItem StudyIssue(DaemonFactory daemon) => daemon.GitHub.Repository(Owner, "planning").Issue(14, "Plan the Q1 study");

    private static async Task<(string PlanId, string StepId, JsonElement Step)> CandidateAsync(DaemonFactory daemon, LoomMcp mcp, ExtractedStep step)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(step));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        var only = Assert.Single((await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps").EnumerateArray());
        return (planId, only.GetProperty("id").GetString()!, only);
    }

    private static async Task<JsonElement> StepAsync(LoomMcp mcp, string planId) =>
        Assert.Single((await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps").EnumerateArray());

    [Fact]
    public async Task A_step_waiting_on_a_github_issue_waits_on_its_closing_and_is_due_at_the_first_poll_after_it_is_closed_as_completed()
    {
        using var daemon = Daemon();
        var issue = StudyIssue(daemon);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, _, step) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.WorkItemState, "Share the study results", Study));
        var trigger = Assert.Single(step.GetProperty("triggers").EnumerateArray());
        Assert.Equal(("work_item_state", "closed"), (trigger.GetProperty("kind").GetString(), trigger.GetProperty("state").GetString()));
        Assert.Equal(["closed"], trigger.GetProperty("states").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(("github:example-gh", Study), (
            trigger.GetProperty("reference").GetProperty("tracker").GetString(), trigger.GetProperty("reference").GetProperty("display").GetString()));
        await mcp.CallAsync("confirm_candidate", new { planId });

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));
        Assert.Equal("pending", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        issue.State = "closed";
        issue.StateReason = "completed";
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));

        Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal("closed", decision.GetProperty("trigger").GetProperty("state").GetString());
    }

    [Fact]
    public async Task An_issue_closed_as_not_planned_blocks_its_step_with_the_reason_and_reopened_it_no_longer_does()
    {
        using var daemon = Daemon();
        var issue = StudyIssue(daemon);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, _, _) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.WorkItemState, "Share the study results", Study));
        await mcp.CallAsync("confirm_candidate", new { planId });
        issue.State = "closed";
        issue.StateReason = "not_planned";

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        var blocked = await StepAsync(mcp, planId);
        Assert.Equal("pending", blocked.GetProperty("state").GetString());
        Assert.Contains("not_planned", blocked.GetProperty("blocked").GetString(), StringComparison.Ordinal);
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());

        issue.State = "open";
        issue.StateReason = "reopened";
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));

        var reopened = await StepAsync(mcp, planId);
        Assert.Equal(("pending", JsonValueKind.Null), (reopened.GetProperty("state").GetString(), reopened.GetProperty("blocked").ValueKind));
    }

    [Fact]
    public async Task An_issue_closed_between_its_source_and_the_confirmation_makes_the_step_due_at_the_first_poll_after_it()
    {
        using var daemon = Daemon();
        var issue = StudyIssue(daemon);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, _, _) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.WorkItemState, "Share the study results", Study));
        issue.State = "closed";
        issue.StateReason = "completed";
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));
        await mcp.CallAsync("confirm_candidate", new { planId });

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));

        Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_condition_bound_at_confirmation_to_a_github_issue_is_looked_up_then_and_waits_on_its_closing()
    {
        using var daemon = Daemon();
        StudyIssue(daemon);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, stepId, _) = await CandidateAsync(daemon, mcp, Extracted.OnConditions("Share the study results", "the study is done"));

        var plan = await mcp.CallAsync("confirm_candidate", new
        {
            planId,
            bindings = new[] { new { stepId, condition = "the study is done", workItem = Study } },
        });

        var trigger = Assert.Single(Assert.Single(plan.GetProperty("steps").EnumerateArray()).GetProperty("triggers").EnumerateArray());
        Assert.Equal(("work_item_state", "closed", "the study is done"), (
            trigger.GetProperty("kind").GetString(), trigger.GetProperty("state").GetString(), trigger.GetProperty("condition").GetString()));
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
    }
}
