using System.Net;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end through MCP: a confirmed step waiting on a PR or a work item
/// becomes due on the daemon's own poll after its tracker reports the PR completed or the state reached; an abandoned PR
/// blocks its step; a tracker that cannot be read is one notice naming it, and on recovery what happened meanwhile fires
/// once; another tracker goes on meanwhile. Azure DevOps and GitHub are the fakes the contract tests use; polls run on the
/// fake clock and the scenario waits for each.
/// </summary>
public sealed class WatchedItemScenarios : IDisposable
{
    private const string Owner = "example-gh";
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private DaemonFactory Daemon(bool github = false, string adoPat = FakeAdo.DefaultPat)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Sources:Ado:Organization"] = "example",
            ["AdoPat"] = adoPat,
        };
        if (github)
        {
            settings["Sources:GitHub:Organizations:0"] = Owner;
            settings["GitHubTokens:" + Owner] = FakeGitHub.DefaultToken;
        }

        return new DaemonFactory(_root.Path, settings: settings);
    }

    /// <summary>PR 1301 of Anna's, which the user neither authored nor reviews: only the tracker reads it, never the PR feed.</summary>
    private static FakePullRequest Ledger(DaemonFactory daemon) =>
        daemon.Ado.PullRequest(1301, "Billing", "billing-service", "Migrate the ledger tables", AdoPerson.Anna, T0.AddDays(-1));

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

    private static async Task<JsonElement[]> DecisionsAsync(LoomMcp mcp) => [.. (await mcp.CallAsync("list_decisions")).EnumerateArray()];

    [Fact]
    public async Task A_step_waiting_on_a_pr_is_watched_from_confirmation_and_due_at_the_first_poll_after_the_pr_is_completed()
    {
        using var daemon = Daemon();
        var pr = Ledger(daemon);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, _, step) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        var trigger = Assert.Single(step.GetProperty("triggers").EnumerateArray());
        Assert.Equal("pr_completed", trigger.GetProperty("kind").GetString());
        Assert.Equal(
            ("ado:example", "PR 1301", "Migrate the ledger tables"),
            (trigger.GetProperty("reference").GetProperty("tracker").GetString(), trigger.GetProperty("reference").GetProperty("display").GetString(),
                trigger.GetProperty("reference").GetProperty("title").GetString()));
        Assert.False(trigger.GetProperty("reference").TryGetProperty("locator", out _));
        Assert.False(trigger.TryGetProperty("watermark", out _));
        await mcp.CallAsync("confirm_candidate", new { planId });

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));
        Assert.Equal("pending", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        pr.Status = "completed";
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));

        Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        var decision = Assert.Single(await DecisionsAsync(mcp));
        Assert.Equal(("steps_due", "pr_completed"), (decision.GetProperty("kind").GetString(), decision.GetProperty("trigger").GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task A_step_bound_to_a_work_item_reaching_resolved_is_due_even_when_it_moved_on_to_closed_between_two_polls()
    {
        using var daemon = Daemon();
        var item = daemon.Ado.WorkItem(4512, "Platform", "Split the export job", "Bug", "Active", T0.AddDays(-3));
        await using var mcp = await daemon.ConnectAsync();
        var (planId, stepId, step) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));
        var preselected = Assert.Single(step.GetProperty("triggers").EnumerateArray());
        Assert.Equal(("work_item_state", "Closed"), (preselected.GetProperty("kind").GetString(), preselected.GetProperty("state").GetString()));
        Assert.Equal(["New", "Active", "Resolved", "Closed", "Removed"], preselected.GetProperty("states").EnumerateArray().Select(s => s.GetString()));
        await mcp.CallAsync("confirm_candidate", new
        {
            planId,
            bindings = new[] { new { stepId, condition = preselected.GetProperty("condition").GetString(), workItem = "work item 4512", state = "Resolved" } },
        });
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        item.MoveTo("Resolved", T0.AddMinutes(20)).MoveTo("Closed", T0.AddMinutes(25));
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));

        Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        var decision = Assert.Single(await DecisionsAsync(mcp));
        Assert.Equal("Resolved", decision.GetProperty("trigger").GetProperty("state").GetString());
    }

    [Fact]
    public async Task An_abandoned_pr_leaves_its_step_pending_and_blocked_with_the_reason_and_raises_no_flyout()
    {
        using var daemon = Daemon();
        var pr = Ledger(daemon);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, _, _) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        await mcp.CallAsync("confirm_candidate", new { planId });
        pr.Status = "abandoned";

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        var step = await StepAsync(mcp, planId);
        Assert.Equal("pending", step.GetProperty("state").GetString());
        Assert.Contains("abandoned", step.GetProperty("blocked").GetString(), StringComparison.Ordinal);
        Assert.Empty(await DecisionsAsync(mcp));
    }

    [Fact]
    public async Task Azure_devops_unreachable_at_three_polls_is_one_notice_naming_it_and_the_pr_completed_meanwhile_fires_once_on_recovery()
    {
        using var daemon = Daemon();
        var pr = Ledger(daemon);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, _, _) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        await mcp.CallAsync("confirm_candidate", new { planId });

        // Three polls, each trying twice: the read and its one retry.
        daemon.Ado.Fail("/pullRequests/1301", HttpStatusCode.ServiceUnavailable, times: 6);
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));
        pr.Status = "completed";
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(45));

        var notice = Assert.Single(await DecisionsAsync(mcp));
        Assert.Equal(("source_unreachable", "ado:example"), (notice.GetProperty("kind").GetString(), notice.GetProperty("source").GetString()));
        Assert.Equal("pending", (await StepAsync(mcp, planId)).GetProperty("state").GetString());

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(60));
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(75));

        Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        var decision = Assert.Single(await DecisionsAsync(mcp));
        Assert.Equal("steps_due", decision.GetProperty("kind").GetString());
        var history = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("history").EnumerateArray();
        Assert.Single(history, e => e.GetProperty("kind").GetString() == "step_due");
    }

    [Fact]
    public async Task While_azure_devops_refuses_its_pat_a_github_pr_merged_still_makes_its_step_due()
    {
        using var daemon = Daemon(github: true);
        Ledger(daemon);
        var roadmap = daemon.GitHub.Repository(Owner, "planning").PullRequest(12, "Draft the roadmap", "feature/q1-study", author: "anna-ferri");
        await using var mcp = await daemon.ConnectAsync();
        var (onAdo, _, _) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        var (onGitHub, _, _) = await CandidateAsync(daemon, mcp, Extracted.When(ExtractedTrigger.PrCompleted, "Publish the roadmap", "example-gh/planning#12"));
        await mcp.CallAsync("confirm_candidate", new { planId = onAdo });
        await mcp.CallAsync("confirm_candidate", new { planId = onGitHub });
        daemon.Ado.Pat = "a-pat-that-expired";
        roadmap.State = "closed";
        roadmap.MergedAt = T0.AddMinutes(5);

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        Assert.Equal("due", (await StepAsync(mcp, onGitHub)).GetProperty("state").GetString());
        Assert.Equal("pending", (await StepAsync(mcp, onAdo)).GetProperty("state").GetString());
        var failing = (await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray().Select(s => s.GetProperty("source").GetString());
        Assert.Contains("ado:example", failing);
    }

    [Fact]
    public async Task A_condition_bound_at_confirmation_to_a_pr_is_looked_up_then_and_one_that_does_not_exist_is_refused_with_the_reason()
    {
        using var daemon = Daemon();
        daemon.Ado.PullRequest(7101, "Architecture Board", "platform docs", "ADR streams", AdoPerson.Anna, T0.AddDays(-2));
        await using var mcp = await daemon.ConnectAsync();
        var (planId, stepId, _) = await CandidateAsync(daemon, mcp, Extracted.OnConditions("Review the ADR streams", "PR 7101 is merged"));

        var refused = await mcp.CallFailingAsync("confirm_candidate", new
        {
            planId,
            bindings = new[] { new { stepId, condition = "PR 7101 is merged", pullRequest = "PR 99999" } },
        });
        Assert.Contains("PR 99999", refused, StringComparison.Ordinal);

        var plan = await mcp.CallAsync("confirm_candidate", new
        {
            planId,
            bindings = new[] { new { stepId, condition = "PR 7101 is merged", pullRequest = "PR 7101" } },
        });

        var trigger = Assert.Single(Assert.Single(plan.GetProperty("steps").EnumerateArray()).GetProperty("triggers").EnumerateArray());
        Assert.Equal(("pr_completed", "PR 7101 is merged", "PR 7101"), (
            trigger.GetProperty("kind").GetString(), trigger.GetProperty("condition").GetString(),
            trigger.GetProperty("reference").GetProperty("display").GetString()));
        Assert.Empty(await DecisionsAsync(mcp));
    }

    [Fact]
    public async Task A_pr_trigger_that_fired_before_a_restart_never_fires_again_and_its_pr_is_not_read_again()
    {
        string planId;
        using (var first = Daemon())
        {
            var pr = Ledger(first);
            await using var mcp = await first.ConnectAsync();
            (planId, _, _) = await CandidateAsync(first, mcp, Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
            await mcp.CallAsync("confirm_candidate", new { planId });
            pr.Status = "completed";
            await Polls.AtAsync(first, mcp, T0.AddMinutes(15));
            Assert.Equal("due", (await StepAsync(mcp, planId)).GetProperty("state").GetString());
        }

        using var second = Daemon();
        Ledger(second).Status = "completed";
        second.Time.SetUtcNow(T0.AddMinutes(30));
        await using var again = await second.ConnectAsync();
        await Polls.StartedAsync(again);
        await Polls.AtAsync(second, again, T0.AddMinutes(45));

        Assert.Single(await DecisionsAsync(again));
        Assert.Empty(second.Ado.RequestsTo("/pullRequests/1301"));
        var history = (await again.CallAsync("get_plan", new { planId })).GetProperty("history").EnumerateArray();
        Assert.Single(history, e => e.GetProperty("kind").GetString() == "step_due");
    }
}
