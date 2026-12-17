using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Postpone and merging candidates through MCP: the same commands as
/// the tray's, a refused one a tool error with the core's reason. The daemon's zone is UTC and its start of day 09:00.
/// </summary>
public sealed class PostponeAndMergeScenarios : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task Answer_decision_postpones_a_reminder_by_a_number_and_a_unit_and_refuses_one_without_them()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Send the retention ADR", Thursday)));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        var stepId = (await mcp.CallAsync("confirm_candidate", new { planId })).GetProperty("steps")[0].GetProperty("id").GetString()!;
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var decisionId = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("id").GetString()!;

        var withoutUnit = await mcp.CallFailingAsync("answer_decision", new { decisionId, answers = new[] { new { stepId, option = "postpone", amount = 2 } } });
        var tooMany = await mcp.CallFailingAsync("answer_decision", new { decisionId, answers = new[] { new { stepId, option = "postpone", amount = 120, unit = "hours" } } });
        var answered = await mcp.CallAsync("answer_decision", new { decisionId, answers = new[] { new { stepId, option = "postpone", amount = 2, unit = "months" } } });

        Assert.All(new[] { withoutUnit, tooMany }, m => Assert.Contains("from 1 to 99", m, StringComparison.Ordinal));
        var answer = Assert.Single(answered.GetProperty("answer").EnumerateArray());
        Assert.Equal(
            ("postpone", 2, "months"),
            (answer.GetProperty("option").GetString(), answer.GetProperty("postpone").GetProperty("amount").GetInt32(), answer.GetProperty("postpone").GetProperty("unit").GetString()));
        var step = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0];
        Assert.Equal(ThursdayNine.AddMonths(2), step.GetProperty("nextPromptAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Merge_candidates_keeps_the_oldest_with_the_others_steps_and_refuses_a_plan_already_confirmed()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var first = await ProposedAsync(daemon, mcp, "Write the ADR");
        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await ProposedAsync(daemon, mcp, "Send it to Anna");
        var confirmed = await ProposedAsync(daemon, mcp, "Book the room");
        await mcp.CallAsync("confirm_candidate", new { planId = confirmed });

        var refused = await mcp.CallFailingAsync("merge_candidates", new { planIds = new[] { first, confirmed } });
        var merged = await mcp.CallAsync("merge_candidates", new { planIds = new[] { second, first } });

        Assert.Contains("nothing was changed", refused, StringComparison.Ordinal);
        Assert.Equal((first, true), (merged.GetProperty("id").GetString(), merged.GetProperty("edited").GetBoolean()));
        Assert.Equal(
            ["Write the ADR", "Send it to Anna"],
            merged.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("description").GetString()));
        var gone = await mcp.CallAsync("get_plan", new { planId = second });
        Assert.Equal(("rejected", first), (gone.GetProperty("plan").GetProperty("status").GetString(), gone.GetProperty("plan").GetProperty("mergedInto").GetString()));
        Assert.Equal("merged", gone.GetProperty("history").EnumerateArray().Single(e => e.GetProperty("kind").GetString() == "rejected").GetProperty("reason").GetString());
        Assert.Equal(1, (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days").GetProperty("merged").GetInt32());
        Assert.Equal([first], (await mcp.CallAsync("list_candidates")).EnumerateArray().Select(c => c.GetProperty("id").GetString()));
    }

    private static async Task<string> ProposedAsync(DaemonFactory daemon, LoomMcp mcp, string description)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual(description)));
        return (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
    }
}
