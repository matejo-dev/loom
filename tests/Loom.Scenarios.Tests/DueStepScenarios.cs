using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end through MCP: steps of confirmed plans become due, decisions ask about them, and the
/// user answers, snoozes, edits, drops and binds. Polls are the daemon's own, run by its tick
/// on the fake clock; the daemon's zone is UTC and its start of day 09:00.
/// </summary>
public sealed class DueStepScenarios : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task A_step_due_tomorrow_becomes_due_at_the_first_poll_at_its_time_with_an_open_decision_listing_it()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));

        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddMinutes(-1));
        Assert.Equal("pending", (await StepAsync(mcp, planId, steps[0])).GetProperty("state").GetString());
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());

        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddMinutes(14));

        var step = await StepAsync(mcp, planId, steps[0]);
        Assert.Equal("due", step.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, step.GetProperty("late").ValueKind);
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal(("steps_due", "open"), (decision.GetProperty("kind").GetString(), decision.GetProperty("disposition").GetString()));
        Assert.Equal([steps[0]], decision.GetProperty("steps").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("time", decision.GetProperty("trigger").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_step_whose_time_passed_while_the_daemon_was_stopped_is_due_late_at_the_poll_at_start_with_its_original_time()
    {
        string planId;
        string stepId;
        using (var first = new DaemonFactory(_root.Path))
        {
            await using var mcp = await first.ConnectAsync();
            (planId, var steps) = await ConfirmedAsync(first, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
            stepId = steps[0];
        }

        using var second = new DaemonFactory(_root.Path);
        second.Time.SetUtcNow(ThursdayNine.AddDays(1).AddHours(2));
        await using var again = await second.ConnectAsync();
        await Polls.StartedAsync(again);

        var step = await StepAsync(again, planId, stepId);
        Assert.Equal("due", step.GetProperty("state").GetString());
        Assert.Equal(ThursdayNine, step.GetProperty("late").GetDateTimeOffset());
        Assert.Single((await again.CallAsync("list_decisions")).EnumerateArray());
    }

    [Fact]
    public async Task Marking_a_step_done_makes_the_next_step_due_at_once_and_answering_done_on_its_decision_does_the_same()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, steps) = await ConfirmedAsync(
            daemon, mcp, Extracted.OnDate("Draft the ADR", Thursday), Extracted.AfterPrevious("Ask Anna to review it"), Extracted.AfterPrevious("Publish it"));

        var after = await mcp.CallAsync("mark_step_done", new { stepId = steps[0] });

        Assert.Equal(["done", "due", "pending"], after.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("state").GetString()));
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal([steps[1]], decision.GetProperty("steps").EnumerateArray().Select(s => s.GetString()));

        await mcp.CallAsync("answer_decision", new
        {
            decisionId = decision.GetProperty("id").GetString(),
            answers = new[] { new { stepId = steps[1], option = "done" } },
        });

        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal(["done", "done", "due"], plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task A_condition_left_unbound_is_i_will_tell_you_with_its_text_and_its_step_is_due_when_the_user_says_it_happened()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnConditions("Review the ADR streams", "PR 7101 is merged"));

        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddDays(3));

        var waiting = await StepAsync(mcp, planId, steps[0]);
        Assert.Equal("pending", waiting.GetProperty("state").GetString());
        var trigger = Assert.Single(waiting.GetProperty("triggers").EnumerateArray());
        Assert.Equal(("user_asserted", "PR 7101 is merged"), (trigger.GetProperty("kind").GetString(), trigger.GetProperty("text").GetString()));
        var question = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal("condition_happened", question.GetProperty("kind").GetString());

        await mcp.CallAsync("answer_decision", new
        {
            decisionId = question.GetProperty("id").GetString(),
            answers = new[] { new { stepId = steps[0], option = "it_happened" } },
        });

        Assert.Equal("due", (await StepAsync(mcp, planId, steps[0])).GetProperty("state").GetString());
        Assert.Equal("steps_due", Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_condition_bound_to_a_time_at_confirmation_or_later_keeps_its_text_and_its_step_is_due_at_that_time()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var atConfirmation = await CandidateAsync(daemon, mcp, Extracted.OnConditions("Review the ADR streams", "after the board meeting"));
        await mcp.CallAsync("confirm_candidate", new
        {
            planId = atConfirmation.PlanId,
            bindings = new[] { new { stepId = atConfirmation.Steps[0], condition = "after the board meeting", at = ThursdayNine.AddHours(6) } },
        });
        var (laterPlan, laterSteps) = await ConfirmedAsync(daemon, mcp, Extracted.OnConditions("Send the minutes", "once Anna is back"));
        Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());

        await mcp.CallAsync("bind_condition", new { stepId = laterSteps[0], condition = "once Anna is back", at = ThursdayNine.AddHours(6) });

        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
        foreach (var (plan, step) in new[] { (atConfirmation.PlanId, atConfirmation.Steps[0]), (laterPlan, laterSteps[0]) })
        {
            var trigger = Assert.Single((await StepAsync(mcp, plan, step)).GetProperty("triggers").EnumerateArray());
            Assert.Equal("time", trigger.GetProperty("kind").GetString());
            Assert.False(string.IsNullOrEmpty(trigger.GetProperty("condition").GetString()));
        }

        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddHours(6));

        Assert.Equal("due", (await StepAsync(mcp, atConfirmation.PlanId, atConfirmation.Steps[0])).GetProperty("state").GetString());
        Assert.Equal("due", (await StepAsync(mcp, laterPlan, laterSteps[0])).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_reminder_made_recurring_with_edit_step_is_asked_again_after_later_at_its_interval_until_done()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Chase Luca for the load test", Thursday));
        await mcp.CallAsync("edit_step", new { stepId = steps[0], recurrenceMinutes = 240 });
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var first = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("id").GetString();

        await mcp.CallAsync("defer_decision", new { decisionId = first });
        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddHours(4));

        var open = (await mcp.CallAsync("list_decisions")).EnumerateArray().Where(d => d.GetProperty("disposition").GetString() == "open").ToList();
        var again = Assert.Single(open).GetProperty("id").GetString();
        Assert.NotEqual(first, again);

        await mcp.CallAsync("answer_decision", new { decisionId = again, answers = new[] { new { stepId = steps[0], option = "done" } } });
        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddHours(8));

        Assert.Equal("done", (await StepAsync(mcp, planId, steps[0])).GetProperty("state").GetString());
        Assert.DoesNotContain((await mcp.CallAsync("list_decisions")).EnumerateArray(), d => d.GetProperty("disposition").GetString() == "open");
    }

    [Fact]
    public async Task A_reminder_snoozed_for_an_hour_is_not_asked_about_before_the_hour_ends_even_across_a_restart()
    {
        using (var first = new DaemonFactory(_root.Path))
        {
            await using var mcp = await first.ConnectAsync();
            var (_, steps) = await ConfirmedAsync(first, mcp, Extracted.OnDate("Chase Luca for the load test", Thursday));
            await Polls.AtAsync(first, mcp, ThursdayNine);
            var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("id").GetString();
            await mcp.CallAsync("answer_decision", new { decisionId = decision, answers = new[] { new { stepId = steps[0], option = "snooze_one_hour" } } });
            Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
        }

        using (var second = new DaemonFactory(_root.Path))
        {
            second.Time.SetUtcNow(ThursdayNine.AddMinutes(40));
            await using var mcp = await second.ConnectAsync();
            await Polls.StartedAsync(mcp);
            Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
        }

        using var third = new DaemonFactory(_root.Path);
        third.Time.SetUtcNow(ThursdayNine.AddHours(1));
        await using var again = await third.ConnectAsync();
        await Polls.StartedAsync(again);
        Assert.Single((await again.CallAsync("list_decisions")).EnumerateArray());
    }

    [Fact]
    public async Task A_dropped_step_is_never_proposed_again_an_edited_one_is_due_at_its_new_time_and_the_history_shows_both()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, steps) = await ConfirmedAsync(
            daemon, mcp, Extracted.OnDate("Send the minutes", Thursday), Extracted.OnDate("Book the retro", Thursday));

        await mcp.CallAsync("drop_step", new { stepId = steps[0] });
        await mcp.CallAsync("edit_step", new { stepId = steps[1], description = "Book the retro room", dueAt = ThursdayNine.AddDays(1) });
        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddHours(2));

        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddDays(1));

        var detail = await mcp.CallAsync("get_plan", new { planId });
        var plan = detail.GetProperty("plan");
        Assert.Equal(["dropped", "due"], plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("state").GetString()));
        Assert.Equal("Book the retro room", plan.GetProperty("steps")[1].GetProperty("description").GetString());
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal([steps[1]], decision.GetProperty("steps").EnumerateArray().Select(s => s.GetString()));
        var stepEvents = detail.GetProperty("history").EnumerateArray()
            .Where(e => e.GetProperty("step").ValueKind == JsonValueKind.String)
            .Select(e => (e.GetProperty("kind").GetString(), e.GetProperty("step").GetString()));
        Assert.Equal([("step_dropped", steps[0]), ("step_edited", steps[1]), ("step_due", steps[1])], stepEvents);
    }

    [Fact]
    public async Task A_plan_whose_steps_are_all_done_or_dropped_reads_as_complete_and_stays_listed()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.Manual("Write the ADR"), Extracted.OnDate("Book the room", Thursday));
        Assert.False((await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("complete").GetBoolean());

        await mcp.CallAsync("mark_step_done", new { stepId = steps[0] });
        await mcp.CallAsync("drop_step", new { stepId = steps[1] });

        Assert.True((await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("complete").GetBoolean());
        Assert.True(Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task A_work_item_step_is_a_reminder_answered_done_in_one_answer_and_you_do_it_is_not_offered()
    {
        // A work item step is a reminder from the start: loom writes to no work tracker,
        // so neither "you do it" nor "loom does it" is offered.
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (planId, steps) = await ConfirmedAsync(
            daemon, mcp, Extracted.OnDate("Open the cleanup item", Thursday, ExtractedAction.CreateWorkItem));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal(
            ["done", "drop", "snooze_one_hour", "snooze_until_start_of_day", "postpone"],
            decision.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
        Assert.All(decision.GetProperty("options").EnumerateArray(), o => Assert.Equal(steps[0], o.GetProperty("step").GetString()));
        var decisionId = decision.GetProperty("id").GetString();

        var refused = await mcp.CallFailingAsync("answer_decision", new { decisionId, answers = new[] { new { stepId = steps[0], option = "you_do_it" } } });
        Assert.Contains("does not offer", refused, StringComparison.Ordinal);
        await mcp.CallAsync("answer_decision", new { decisionId, answers = new[] { new { stepId = steps[0], option = "done" } } });

        var step = await StepAsync(mcp, planId, steps[0]);
        Assert.Equal(("done", "create_work_item"), (step.GetProperty("state").GetString(), step.GetProperty("action").GetString()));
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
    }

    [Fact]
    public async Task A_step_due_at_confirmation_is_asked_about_in_a_deferred_decision_which_resurface_decision_puts_back()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await ConfirmedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal("deferred", decision.GetProperty("disposition").GetString());

        var resurfaced = await mcp.CallAsync("resurface_decision", new { decisionId = decision.GetProperty("id").GetString() });

        Assert.Equal("open", resurfaced.GetProperty("disposition").GetString());
        Assert.Equal("open", Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("disposition").GetString());
    }

    [Fact]
    public async Task A_second_answer_to_a_decision_is_refused_as_already_answered()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (_, steps) = await ConfirmedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));
        var decisionId = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("id").GetString();
        await mcp.CallAsync("answer_decision", new { decisionId, answers = new[] { new { stepId = steps[0], option = "snooze_one_hour" } } });

        var refused = await mcp.CallFailingAsync("answer_decision", new { decisionId, answers = new[] { new { stepId = steps[0], option = "done" } } });

        Assert.Contains("already answered", refused, StringComparison.Ordinal);
    }

    private static async Task<(string PlanId, List<string> Steps)> CandidateAsync(DaemonFactory daemon, LoomMcp mcp, params ExtractedStep[] steps)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(steps));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        return (planId, [.. plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!)]);
    }

    private static async Task<(string PlanId, List<string> Steps)> ConfirmedAsync(DaemonFactory daemon, LoomMcp mcp, params ExtractedStep[] steps)
    {
        var candidate = await CandidateAsync(daemon, mcp, steps);
        await mcp.CallAsync("confirm_candidate", new { planId = candidate.PlanId });
        return candidate;
    }

    private static async Task<JsonElement> StepAsync(LoomMcp mcp, string planId, string stepId) =>
        (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == stepId);
}
