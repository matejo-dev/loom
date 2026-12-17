using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Everything stored survives a restart of the daemon, the extraction's answers and the
/// provider calls included.
/// </summary>
public sealed class RestartScenarios : IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task Plans_candidates_rejected_ones_excerpts_suggestions_and_noise_counts_survive_a_restart()
    {
        string[] reads = ["list_plans", "list_candidates", "list_excerpts", "list_suggestions"];
        Dictionary<string, string> before;
        string rejected;
        JsonElement noiseBefore;
        JsonElement callsBefore;

        using (var first = new DaemonFactory(_root.Path))
        {
            first.Extraction
                .Yields(Extracted.Plan(Extracted.Manual("Write the ADR")))
                .Yields(Extracted.Plan(Extracted.Manual("Book the room")))
                .Yields(Extracted.With(steps: [Extracted.Manual("Rerun the load test")], suggestions: ["A retention dashboard"]))
                .Fails(ExtractionStatus.Refused);
            await using var mcp = await first.ConnectAsync();
            var confirmed = await CandidateAsync(mcp, "I will write the ADR.");
            rejected = await CandidateAsync(mcp, "Maybe book the room.");
            await CandidateAsync(mcp, "I rerun the load test; a dashboard would be nice.");
            await mcp.CallAsync("add_source_text", new { text = "unreadable" });
            await mcp.CallAsync("list_candidates");
            await mcp.CallAsync("confirm_candidate", new { planId = confirmed });
            await mcp.CallAsync("reject_candidate", new { planId = rejected, reason = "not_a_commitment" });

            before = await ReadAllAsync(mcp, reads);
            Assert.Equal(3, before.Keys.Count(k => k.StartsWith("list_analyses", StringComparison.Ordinal)
                && JsonDocument.Parse(before[k]).RootElement.GetProperty("analyses").GetArrayLength() == 1));
            noiseBefore = (await mcp.CallAsync("get_status")).GetProperty("noise");

            // Four extractions, one provider call each: three ok and the refused one.
            callsBefore = (await mcp.CallAsync("get_status")).GetProperty("providerCalls");
            Assert.Equal(4, callsBefore.GetProperty("last30Days").EnumerateArray().Sum(t => t.GetProperty("calls").GetInt32()));
        }

        using var second = new DaemonFactory(_root.Path);
        await using var again = await second.ConnectAsync();

        Assert.Equal(before, await ReadAllAsync(again, reads));
        Assert.Equal(noiseBefore.GetRawText(), (await again.CallAsync("get_status")).GetProperty("noise").GetRawText());
        Assert.Equal(callsBefore.GetRawText(), (await again.CallAsync("get_status")).GetProperty("providerCalls").GetRawText());
        var rejectedPlan = await again.CallAsync("get_plan", new { planId = rejected });
        Assert.Equal("rejected", rejectedPlan.GetProperty("plan").GetProperty("status").GetString());
        Assert.Equal(
            ["proposed", "rejected"],
            rejectedPlan.GetProperty("history").EnumerateArray().Select(e => e.GetProperty("kind").GetString()));
        Assert.Empty(second.Extraction.Requests);
    }

    [Fact]
    public async Task Due_steps_latched_triggers_snoozes_recurrences_and_open_and_deferred_decisions_survive_a_restart()
    {
        string plans;
        string decisions;
        DateTimeOffset stoppedAt;
        using (var first = new DaemonFactory(_root.Path))
        {
            first.Extraction
                .Yields(Extracted.Plan(Extracted.Manual("Write the ADR"), Extracted.AfterPrevious("Share it")))
                .Yields(Extracted.Plan(Extracted.OnDate("Chase Luca", new DateOnly(2026, 11, 5)), Extracted.OnConditions("Review it", "Anna is back")));
            await using var mcp = await first.ConnectAsync();
            await Polls.StartedAsync(mcp);
            var adr = await CandidateAsync(mcp, "I write the ADR, then share it.");
            var chase = await CandidateAsync(mcp, "I chase Luca on Thursday and review once Anna is back.");
            await mcp.CallAsync("confirm_candidate", new { planId = adr });
            await mcp.CallAsync("confirm_candidate", new { planId = chase });
            var chaseStep = (await mcp.CallAsync("get_plan", new { planId = chase })).GetProperty("plan").GetProperty("steps")[0].GetProperty("id").GetString();
            await mcp.CallAsync("edit_step", new { stepId = chaseStep, recurrenceMinutes = 240 });
            var adrStep = (await mcp.CallAsync("get_plan", new { planId = adr })).GetProperty("plan").GetProperty("steps")[0].GetProperty("id").GetString();
            await mcp.CallAsync("mark_step_done", new { stepId = adrStep });
            await Polls.AtAsync(first, mcp, new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero));
            var due = (await mcp.CallAsync("list_decisions")).EnumerateArray()
                .Single(d => d.GetProperty("steps")[0].GetString() == chaseStep && d.GetProperty("kind").GetString() == "steps_due");
            await mcp.CallAsync("answer_decision", new
            {
                decisionId = due.GetProperty("id").GetString(),
                answers = new[] { new { stepId = chaseStep, option = "snooze_one_hour" } },
            });

            plans = (await mcp.CallAsync("list_plans")).GetRawText();
            decisions = (await mcp.CallAsync("list_decisions")).GetRawText();

            // "Share it", due when the ADR was marked done, and "it happened?" for Anna's return.
            Assert.Equal(2, (await mcp.CallAsync("list_decisions")).GetArrayLength());
            stoppedAt = first.Time.GetUtcNow();
        }

        // Started again before the snooze ends: the poll at start changes nothing.
        using var second = new DaemonFactory(_root.Path);
        second.Time.SetUtcNow(stoppedAt.AddMinutes(1));
        await using var again = await second.ConnectAsync();
        await Polls.StartedAsync(again);

        Assert.Equal(plans, (await again.CallAsync("list_plans")).GetRawText());
        Assert.Equal(decisions, (await again.CallAsync("list_decisions")).GetRawText());
    }

    private static async Task<string> CandidateAsync(LoomMcp mcp, string text) =>
        (await mcp.CallAsync("add_source_text", new { text })).GetProperty("candidate").GetString()!;

    private static async Task<Dictionary<string, string>> ReadAllAsync(LoomMcp mcp, string[] tools)
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            answers[tool] = (await mcp.CallAsync(tool)).GetRawText();
        }

        // One read of the analyses per excerpt, with its provider calls: three ok answers, and none for the refused one.
        foreach (var excerpt in (await mcp.CallAsync("list_excerpts")).EnumerateArray())
        {
            var excerptId = excerpt.GetProperty("id").GetString();
            answers[$"list_analyses {excerptId}"] = (await mcp.CallAsync("list_analyses", new { excerptId })).GetRawText();
        }

        return answers;
    }
}
