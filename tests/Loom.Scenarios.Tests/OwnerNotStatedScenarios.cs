using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end through MCP: a meeting's notes hold work whose
/// owner nobody states. The candidate shows those steps marked owner not stated; <c>confirm_candidate</c> takes the
/// answers to "yours, someone else's (who?), or nobody's?", and a step left unanswered waits, never the user's, until
/// <c>answer_decision</c> answers its question. The extraction is stubbed at its typed result.
/// </summary>
public sealed class OwnerNotStatedScenarios : IDisposable
{
    private const string Runbook = "Update the runbook for the new queue";
    private const string Rollback = "Try the rollback script on staging";
    private const string Notes = "Send the release notes to Marco";
    private const string Meeting =
        "Release 2.3 readiness. Luca: the runbook has to be updated for the new queue by Friday. Anna: someone has to try the "
        + "rollback script on staging. Dario: I send the release notes to Marco tomorrow morning.";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ExtractionResult ReadinessNotes() => Extracted.Plan(
        new ExtractedStep(ExtractedAction.WriteDocument, ExtractedTrigger.Time, [], [], new DateOnly(2026, 11, 6), Runbook, OwnerStated: false),
        new ExtractedStep(ExtractedAction.Investigate, ExtractedTrigger.Manual, [], [], null, Rollback, OwnerStated: false),
        new ExtractedStep(ExtractedAction.SendMessage, ExtractedTrigger.Time, [], ["Marco"], new DateOnly(2026, 11, 5), Notes));

    private static string Id(JsonElement element) => element.GetProperty("id").GetString()!;

    [Fact]
    public async Task Steps_whose_owner_is_not_stated_are_asked_about_at_confirmation_someone_elses_moves_to_context_and_nobodys_is_dropped()
    {
        using var daemon = new DaemonFactory(_root.Path);
        daemon.Extraction.Yields(ReadinessNotes());
        await using var mcp = await daemon.ConnectAsync();

        var planId = (await mcp.CallAsync("add_source_text", new { text = Meeting })).GetProperty("candidate").GetString();
        var candidate = Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        var steps = candidate.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(
            [(Runbook, true), (Rollback, true), (Notes, false)],
            steps.Select(s => (s.GetProperty("description").GetString(), s.GetProperty("ownerNotStated").GetBoolean())));

        await mcp.CallAsync("confirm_candidate", new
        {
            planId,
            owners = new[]
            {
                new { stepId = Id(steps[0]), option = "someone_else", person = (string?)"Luca Moretti" },
                new { stepId = Id(steps[1]), option = "nobody", person = (string?)null },
            },
        });

        var detail = await mcp.CallAsync("get_plan", new { planId });
        var plan = detail.GetProperty("plan");
        Assert.Equal(("confirmed", false), (plan.GetProperty("status").GetString(), plan.GetProperty("edited").GetBoolean()));
        Assert.Equal(
            [(Rollback, "dropped"), (Notes, "pending")],
            plan.GetProperty("steps").EnumerateArray().Select(s => (s.GetProperty("description").GetString(), s.GetProperty("state").GetString())));
        var other = Assert.Single(plan.GetProperty("commitmentsByOthers").EnumerateArray());
        Assert.Equal(("Luca Moretti", Runbook), (other.GetProperty("person").GetString(), other.GetProperty("text").GetString()));
        Assert.Contains(
            detail.GetProperty("history").EnumerateArray(),
            e => e.GetProperty("kind").GetString() == "step_dropped" && e.GetProperty("step").GetString() == Id(steps[1]));
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
    }

    [Fact]
    public async Task A_step_confirmed_with_its_owner_unanswered_waits_on_its_question_across_a_restart_and_mine_makes_it_the_users()
    {
        string planId, stepId;
        using (var first = new DaemonFactory(_root.Path))
        {
            first.Extraction.Yields(ReadinessNotes());
            await using var mcp = await first.ConnectAsync();
            planId = (await mcp.CallAsync("add_source_text", new { text = Meeting })).GetProperty("candidate").GetString()!;

            var plan = await mcp.CallAsync("confirm_candidate", new { planId });

            var rollback = plan.GetProperty("steps")[1];
            stepId = Id(rollback);
            Assert.Equal(("pending", true), (rollback.GetProperty("state").GetString(), rollback.GetProperty("ownerNotStated").GetBoolean()));
        }

        using var again = new DaemonFactory(_root.Path);
        await using var after = await again.ConnectAsync();
        var questions = (await after.CallAsync("list_decisions")).EnumerateArray()
            .Where(d => d.GetProperty("kind").GetString() == "owner_not_stated").ToArray();
        Assert.Equal(2, questions.Length);
        var asked = Assert.Single(questions, d => d.GetProperty("steps")[0].GetString() == stepId);
        Assert.Equal(
            ["mine", "someone_else", "nobody"],
            asked.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));

        await after.CallAsync("answer_decision", new { decisionId = Id(asked), answers = new[] { new { stepId, option = "mine" } } });

        var step = (await after.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[1];
        Assert.Equal((Rollback, false, "due"), (step.GetProperty("description").GetString(), step.GetProperty("ownerNotStated").GetBoolean(), step.GetProperty("state").GetString()));
    }
}
