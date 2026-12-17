using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Capturing;

/// <summary>
/// Writing something down in one line: the preview, which writes nothing, and saving,
/// which makes exactly what the preview read, a private item of one <c>remind</c> step. PRs and work items named
/// by number are looked up through the work tracker as references are; a lookup that fails leaves text. It is
/// Wednesday 4 November 2026, 10:30 in the user's zone (+01:00), and the day starts at 09:00.
/// </summary>
public sealed class CaptureCommandTests : IDisposable
{
    private static readonly ResolvedReference Ledger = Resolved.Pr(7101, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;

    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;

    public CaptureCommandTests()
        : this(CoreHarness.Settings)
    {
    }

    private CaptureCommandTests(LoomSettings settings)
    {
        _h = new CoreHarness(workTracker: _tracker, settings: settings);
        _tracker.Claims("PR 7101", "pr 7101").Finds("pr 7101", Ledger);
        _tracker.Claims("bug 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>Thursday 5 November at <paramref name="hour"/>:00 in the user's zone.</summary>
    private static DateTimeOffset ThursdayAt(int hour) => CoreHarness.StartOfDay(Thursday).AddHours(hour - 9);

    private static CaptureCommandTests With(NoDate noDate) => new(CoreHarness.Settings with { NoDate = noDate });

    [Fact]
    public async Task A_line_with_a_time_is_saved_as_a_private_item_of_one_reminder_with_the_line_as_typed_and_reminds_then()
    {
        const string Line = "Call Luca tomorrow at 10";

        var captured = await _h.App.CaptureAsync(Line, null, false, Ct);

        Assert.Equal("reminds you Thu 5 Nov, 10:00", captured.Reading);
        var plan = captured.Plan;
        Assert.Equal((PlanStatus.Confirmed, true), (plan.Status, plan.Private));
        var step = Assert.Single(plan.Steps);
        Assert.Equal(captured.Step, step.Id);
        Assert.Equal((StepAction.Remind, Line, StepState.Pending, false), (step.Action, step.Description, step.State, step.NoPrompt));
        Assert.Equal([new TimeTrigger(ThursdayAt(10))], step.Triggers);
        Assert.Empty(_h.Extraction.Requests);
        Assert.Equal(PlanEventKind.PrivateItemAdded, Assert.Single(Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History).Kind);

        await _h.PollAtAsync(ThursdayAt(10));

        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step.Id)).State);
    }

    [Fact]
    public async Task The_preview_says_what_saving_would_make_with_the_quick_times_and_writes_presents_and_counts_nothing()
    {
        var before = (await _h.App.GetStatusAsync(Ct)).Noise;

        var preview = await _h.App.PreviewCaptureAsync("Call Luca tomorrow at 10", null, false, Ct);

        Assert.Equal("reminds you Thu 5 Nov, 10:00", preview.Reading);
        Assert.Empty(preview.Links);
        Assert.Equal(
            [
                (QuickTime.ThisAfternoon, "This afternoon", ThursdayAt(14).AddDays(-1), "Wed 4 Nov, 14:00"),
                (QuickTime.Tomorrow, "Tomorrow", ThursdayAt(9), "Thu 5 Nov, 09:00"),
                (QuickTime.Monday, "Monday", ThursdayAt(9).AddDays(4), "Mon 9 Nov, 09:00"),
                (QuickTime.InAWeek, "In a week", ThursdayAt(9).AddDays(6), "Wed 11 Nov, 09:00"),
            ],
            preview.QuickTimes.Select(q => (q.Quick, q.Label, q.At, q.When)));
        Assert.Equal(((QuickTime?)null, true, (string?)null), (preview.Quick, preview.Saveable, preview.NoReminder));
        Assert.Empty(await _h.App.ListPlansAsync(Ct));
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal(before, (await _h.App.GetStatusAsync(Ct)).Noise);
    }

    [Fact]
    public async Task A_quick_time_picked_is_what_the_preview_reads_and_what_is_saved()
    {
        var preview = await _h.App.PreviewCaptureAsync("Comprare il latte", QuickTime.Tomorrow, false, Ct);
        var captured = await _h.App.CaptureAsync("Comprare il latte", QuickTime.Tomorrow, false, Ct);

        Assert.Equal(("reminds you Thu 5 Nov, 09:00", QuickTime.Tomorrow), (preview.Reading, preview.Quick));
        Assert.Equal(preview.Reading, captured.Reading);
        Assert.Equal([new TimeTrigger(ThursdayAt(9))], Assert.Single(captured.Plan.Steps).Triggers);
    }

    [Fact]
    public async Task A_pr_named_with_a_completion_word_is_looked_up_shown_resolved_with_its_link_and_saved_as_a_watched_trigger()
    {
        const string Line = "Aggiorna la wiki quando la PR 7101 è mergiata";

        var preview = await _h.App.PreviewCaptureAsync(Line, null, false, Ct);
        var captured = await _h.App.CaptureAsync(Line, null, false, Ct);

        Assert.Equal("when PR 7101 is completed", preview.Reading);
        Assert.Equal([new FlyoutLink("PR 7101", "https://work.example/PR%207101")], preview.Links);
        Assert.Equal(preview.Reading, captured.Reading);
        var step = Assert.Single(captured.Plan.Steps);
        Assert.Equal((Line, StepState.Pending), (step.Description, step.State));
        Assert.Equal([new StepReference("PR 7101", Ledger)], step.References);
        Assert.Equal([new PullRequestTrigger(Ledger) { Condition = "quando la PR 7101 è mergiata" }], step.Triggers);
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));

        _tracker.Completes(Ledger);
        await _h.PollAtAsync(ThursdayAt(9));

        Assert.Equal(StepState.Due, (await _h.StepAsync(captured.Plan.Id, step.Id)).State);
    }

    [Fact]
    public async Task A_work_item_named_with_a_completion_word_waits_on_the_state_preselected_from_its_types_completed_states()
    {
        const string Line = "Chiudi lo sprint quando il bug 4512 è chiuso";

        var captured = await _h.App.CaptureAsync(Line, null, false, Ct);

        Assert.Equal("when work item 4512 reaches Closed", captured.Reading);
        Assert.Equal(
            [new WorkItemStateTrigger(ExportJob, "Closed", [.. TypeStates.Bug.Select(s => s.Name)]) { Condition = "quando il bug 4512 è chiuso" }],
            Assert.Single(captured.Plan.Steps).Triggers);
    }

    [Fact]
    public async Task A_pr_the_tracker_cannot_find_stays_text_and_its_clause_a_condition_asked_in_the_digest()
    {
        const string Line = "Aggiorna la wiki quando la PR 7109 è mergiata";
        _tracker.Claims("PR 7109", "pr 7109").Finds("pr 7109");

        var preview = await _h.App.PreviewCaptureAsync(Line, null, false, Ct);
        var captured = await _h.App.CaptureAsync(Line, null, false, Ct);

        Assert.Equal("condition: quando la PR 7109 è mergiata, asked in the digest", preview.Reading);
        Assert.Empty(preview.Links);
        var step = Assert.Single(captured.Plan.Steps);
        Assert.Equal([new StepReference("PR 7109")], step.References);
        Assert.Equal([new UserAssertedTrigger("quando la PR 7109 è mergiata")], step.Triggers);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        Assert.Equal((DecisionKind.ConditionHappened, DecisionDisposition.Deferred), (asked.Kind, asked.Disposition));
    }

    [Fact]
    public async Task A_condition_is_saved_with_its_text_and_asked_it_happened_in_the_next_digest()
    {
        const string Line = "Chiedi ad Anna del budget dopo la riunione con Luca";

        var captured = await _h.App.CaptureAsync(Line, null, false, Ct);

        Assert.Equal("condition: dopo la riunione con Luca, asked in the digest", captured.Reading);
        var step = Assert.Single(captured.Plan.Steps);
        Assert.Equal([new UserAssertedTrigger("dopo la riunione con Luca")], step.Triggers);
        Assert.Null(await _h.FlyoutAsync());
        _h.Time.SetUtcNow(ThursdayAt(9));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        Assert.Equal("Did it happen? dopo la riunione con Luca", Assert.Single(digest.Decisions).Title);
    }

    [Fact]
    public async Task A_time_typed_beside_a_condition_is_said_to_be_unused_and_a_quick_time_picked_goes_with_the_condition()
    {
        const string Line = "Chiama Luca dopo la riunione, domani alle 10";

        var alone = await _h.App.PreviewCaptureAsync(Line, null, false, Ct);
        var picked = await _h.App.CaptureAsync(Line, QuickTime.Tomorrow, false, Ct);

        Assert.Equal("condition: dopo la riunione, asked in the digest; the time typed is not used: pick a quick time to add one", alone.Reading);
        Assert.Equal("condition: dopo la riunione, asked in the digest; not before Thu 5 Nov, 09:00", picked.Reading);
        Assert.Equal([new UserAssertedTrigger("dopo la riunione"), new TimeTrigger(ThursdayAt(9))], Assert.Single(picked.Plan.Steps).Triggers);
    }

    [Fact]
    public async Task By_default_a_line_with_no_date_is_due_at_once_and_asked_about_in_the_next_digest()
    {
        var captured = await _h.App.CaptureAsync("Comprare il latte", null, false, Ct);

        Assert.Equal("no date: in the next digest", captured.Reading);
        var step = Assert.Single(captured.Plan.Steps);
        Assert.Equal((StepState.Due, false), (step.State, step.NoPrompt));
        Assert.Empty(step.Triggers);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        Assert.Equal((DecisionKind.StepsDue, DecisionDisposition.Deferred), (asked.Kind, asked.Disposition));
    }

    [Fact]
    public async Task Asked_for_a_date_a_line_with_none_is_refused_until_a_quick_time_a_time_or_no_reminder_is_given()
    {
        using var t = With(NoDate.Ask);
        var h = t._h;

        var preview = await h.App.PreviewCaptureAsync("Comprare il latte", null, false, Ct);
        await Assert.ThrowsAsync<LoomCommandException>(() => h.App.CaptureAsync("Comprare il latte", null, false, Ct));

        Assert.Equal(("no date: pick a time or No reminder", false, "No reminder"), (preview.Reading, preview.Saveable, preview.NoReminder));
        Assert.Empty(await h.App.ListPlansAsync(Ct));

        var timed = await h.App.PreviewCaptureAsync("Comprare il latte domani", null, false, Ct);
        Assert.Equal((true, (string?)null), (timed.Saveable, timed.NoReminder));
        var quick = await h.App.CaptureAsync("Comprare il latte", QuickTime.Monday, false, Ct);
        Assert.Equal([new TimeTrigger(ThursdayAt(9).AddDays(4))], Assert.Single(quick.Plan.Steps).Triggers);

        var listed = await h.App.CaptureAsync("Comprare il pane", null, true, Ct);
        Assert.Equal("no date: on your list", listed.Reading);
        var step = Assert.Single(listed.Plan.Steps);
        Assert.Equal((StepState.Pending, true), (step.State, step.NoPrompt));
        Assert.Empty(step.Triggers);
        Assert.Empty(await h.DecisionsAboutAsync(step.Id));
    }

    [Fact]
    public async Task On_the_list_a_line_with_no_date_is_never_due_never_in_a_flyout_or_a_digest_and_is_listed_in_the_panel_until_done()
    {
        using var t = With(NoDate.List);
        var h = t._h;

        var captured = await h.App.CaptureAsync("Comprare il latte", null, false, Ct);
        var step = Assert.Single(captured.Plan.Steps);

        Assert.Equal("no date: on your list", captured.Reading);
        Assert.Equal((StepState.Pending, true), (step.State, step.NoPrompt));
        for (var day = 0; day < 3; day++)
        {
            await h.PollAtAsync(ThursdayAt(9).AddDays(day));
            Assert.Null(await h.FlyoutAsync());
        }

        Assert.Equal(StepState.Pending, (await h.StepAsync(captured.Plan.Id, step.Id)).State);
        Assert.Empty(await h.App.ListDecisionsAsync(Ct));
        var item = Assert.Single((await h.App.GetPanelAsync(Ct)).List);
        Assert.Equal((step.Id, captured.Plan.Id, "Comprare il latte", "private item, Wed 4 Nov, 10:30"), (item.Id, item.Plan, item.Description, item.SourceLine));
        Assert.Equal([(DecisionOptionKind.Done, "Done"), (DecisionOptionKind.Drop, "Drop")], item.Options.Select(o => (o.Kind, o.Label)));

        await h.App.MarkStepDoneAsync(step.Id, Ct);

        Assert.Empty((await h.App.GetPanelAsync(Ct)).List);
        Assert.Equal(StepState.Done, (await h.StepAsync(captured.Plan.Id, step.Id)).State);
    }

    // The list holds every step waiting, so a step given a time stays on it, saying
    // that time, until it reminds; then it is on its card in Now, not on the list.
    [Fact]
    public async Task A_due_time_set_on_a_step_of_the_list_keeps_it_on_the_list_with_that_time_until_it_reminds_then()
    {
        var captured = await _h.App.CaptureAsync("Comprare il latte", null, true, Ct);
        var step = captured.Step;

        await _h.App.EditStepAsync(step, new StepEdit(DueAt: ThursdayAt(9)), Ct);

        Assert.False((await _h.StepAsync(captured.Plan.Id, step)).NoPrompt);
        var item = Assert.Single((await _h.App.GetPanelAsync(Ct)).List);
        Assert.Equal((step, "Thu 5 Nov, 09:00"), (item.Id, item.When));
        await _h.PollAtAsync(ThursdayAt(9));
        Assert.Equal(StepState.Due, (await _h.StepAsync(captured.Plan.Id, step)).State);
        Assert.Empty((await _h.App.GetPanelAsync(Ct)).List);
    }

    [Theory]
    [InlineData("Comprare il latte domani", null, true)]
    [InlineData("Comprare il latte dopo la riunione", null, true)]
    [InlineData("Comprare il latte", QuickTime.Tomorrow, true)]
    [InlineData("", null, false)]
    [InlineData("   ", null, false)]
    public async Task No_reminder_for_a_line_that_says_when_and_an_empty_line_are_refused_and_nothing_is_saved(
        string line, QuickTime? quick, bool noReminder)
    {
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.PreviewCaptureAsync(line, quick, noReminder, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.CaptureAsync(line, quick, noReminder, Ct));

        Assert.Empty(await _h.App.ListPlansAsync(Ct));
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
    }

    [Fact]
    public async Task Undo_drops_the_step_just_saved_so_nothing_is_lost_and_nothing_is_deleted()
    {
        var captured = await _h.App.CaptureAsync("Comprare il latte", null, false, Ct);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(captured.Step));

        await _h.App.DropStepAsync(captured.Step, Ct);

        var plan = await _h.PlanAsync(captured.Plan.Id);
        Assert.Equal((StepState.Dropped, true), (plan.Steps[0].State, plan.Complete));
        Assert.Equal(plan.Id, Assert.Single(await _h.App.ListPlansAsync(Ct)).Id);
        Assert.DoesNotContain(await _h.App.ListDecisionsAsync(Ct), d => d.Id == asked.Id);
    }
}
