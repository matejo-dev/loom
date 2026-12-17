using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Plans;
using Loom.Core.Presenting;

namespace Loom.Core.Tests.Plans;

/// <summary>
/// Private items: <c>add_private_item</c> makes a confirmed one-step plan
/// flagged private from the user's text, with an optional due time, and it reminds like any step. loom writes to no
/// shared system, so nothing of it can reach one.
/// </summary>
public sealed class PrivateItemTests : IDisposable
{
    private const string Feedback = "Prepare the feedback for Marco's review";

    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>Thursday 15:00 in the user's zone.</summary>
    private static DateTimeOffset ThursdayAfternoon => CoreHarness.StartOfDay(Thursday).AddHours(6);

    private static readonly DecisionOptionKind[] ReminderOptions =
        [DecisionOptionKind.Done, DecisionOptionKind.Drop, DecisionOptionKind.SnoozeOneHour, DecisionOptionKind.SnoozeUntilStartOfDay, DecisionOptionKind.Postpone];

    [Fact]
    public async Task A_private_item_with_no_due_time_is_a_confirmed_private_plan_of_one_reminder_due_at_once_and_asked_about_in_the_next_digest()
    {
        var plan = await _h.App.AddPrivateItemAsync(Feedback, null, Ct);

        Assert.Equal((PlanStatus.Confirmed, true), (plan.Status, plan.Private));
        var step = Assert.Single(plan.Steps);
        Assert.Equal((StepAction.Remind, Feedback, StepState.Due), (step.Action, step.Description, step.State));
        Assert.Empty(step.Triggers);
        Assert.Empty(step.References);
        Assert.Empty(_h.Extraction.Requests);

        // As for any step due when it is confirmed: no flyout, one decision already deferred, in the next digest.
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        Assert.Equal((DecisionKind.StepsDue, DecisionDisposition.Deferred), (asked.Kind, asked.Disposition));
        Assert.Equal(ReminderOptions, asked.Options.Select(o => o.Kind));
        Assert.Null(await _h.FlyoutAsync());
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        var shown = Assert.Single(digest.Decisions, d => d.Id == asked.Id);
        Assert.Equal(Feedback, Assert.Single(shown.Steps).Description);

        // Where it came from is one line under the title, and nothing is left for "Details".
        Assert.Equal("private item, Wed 4 Nov, 10:30", shown.SourceLine);
        Assert.Null(shown.DeepDive);
        Assert.Empty(digest.Lines);
    }

    [Fact]
    public async Task A_private_item_with_a_due_time_reminds_at_the_first_poll_at_or_after_it_with_the_options_of_a_reminder()
    {
        var plan = await _h.App.AddPrivateItemAsync(Feedback, ThursdayAfternoon, Ct);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(StepState.Pending, step.State);
        Assert.Equal([new TimeTrigger(ThursdayAfternoon)], step.Triggers);
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));

        await _h.PollAtAsync(ThursdayAfternoon.AddMinutes(-15));
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, step.Id)).State);
        await _h.PollAtAsync(ThursdayAfternoon);

        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step.Id)).State);
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        var shown = Assert.Single(flyout.Decisions);
        Assert.Equal("Due Thu 5 Nov, 15:00", shown.Title);
        var options = Assert.Single(shown.Steps).Options;
        Assert.Equal(ReminderOptions, options.Select(o => o.Kind));
        Assert.All(options, o => Assert.True(o.Available));
    }

    [Fact]
    public async Task A_private_item_is_listed_with_the_plans_never_with_the_candidates_and_its_history_is_its_addition_which_no_noise_count_counts()
    {
        var before = (await _h.App.GetStatusAsync(Ct)).Noise;

        var plan = await _h.App.AddPrivateItemAsync(Feedback, ThursdayAfternoon, Ct);

        Assert.Equal(plan, Assert.Single(await _h.App.ListPlansAsync(Ct)));
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        var detail = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct));
        Assert.Equal(plan, detail.Plan);
        var added = Assert.Single(detail.History);
        Assert.Equal((plan.Id, PlanEventKind.PrivateItemAdded, _h.Time.GetUtcNow()), (added.Plan, added.Kind, added.At));
        Assert.Equal(before, (await _h.App.GetStatusAsync(Ct)).Noise);
    }

    [Fact]
    public async Task A_private_item_survives_a_restart_and_still_reminds()
    {
        var plan = await _h.App.AddPrivateItemAsync(Feedback, ThursdayAfternoon, Ct);

        _h.Restart();

        Assert.Equal(plan, await _h.PlanAsync(plan.Id));
        await _h.PollAtAsync(ThursdayAfternoon);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n ")]
    public async Task An_empty_text_is_refused_and_nothing_is_added(string text)
    {
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AddPrivateItemAsync(text, null, Ct));

        Assert.Empty(await _h.App.ListPlansAsync(Ct));
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task A_private_items_step_is_edited_snoozed_done_and_dropped_as_any_step_of_a_confirmed_plan()
    {
        var plan = await _h.App.AddPrivateItemAsync(Feedback, ThursdayAfternoon, Ct);
        var step = plan.Steps[0].Id;

        await _h.App.EditStepAsync(step, new StepEdit(Description: "Prepare the feedback for Marco"), Ct);
        await _h.PollAtAsync(ThursdayAfternoon);
        var due = Assert.Single(await _h.DecisionsAboutAsync(step));
        await _h.App.AnswerDecisionAsync(due.Id, [new StepAnswer(step, DecisionOptionKind.SnoozeOneHour)], Ct);
        await _h.PollAtAsync(ThursdayAfternoon.AddHours(1));
        var again = Assert.Single(await _h.DecisionsAboutAsync(step));
        await _h.App.AnswerDecisionAsync(again.Id, [new StepAnswer(step, DecisionOptionKind.Done)], Ct);

        var after = await _h.PlanAsync(plan.Id);
        Assert.Equal(("Prepare the feedback for Marco", StepState.Done, true), (after.Steps[0].Description, after.Steps[0].State, after.Complete));
        Assert.True(after.Private);

        var other = await _h.App.AddPrivateItemAsync("Book the dentist", null, Ct);
        await _h.App.DropStepAsync(other.Steps[0].Id, Ct);
        Assert.True((await _h.PlanAsync(other.Id)).Complete);
    }
}
