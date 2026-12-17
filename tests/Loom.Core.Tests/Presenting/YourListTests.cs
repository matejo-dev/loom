using Loom.Core.Answering;
using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// The panel's *Your list* holds every step waiting: each pending step of a confirmed plan,
/// the user's own lines and the steps of extracted plans alike, with when it reminds in the core's words, its source line,
/// its image and its two answers. Steps with a time come first, by that time; then the steps waiting on a condition or on
/// another step, by their plan's first seen; then the steps with no reminder, by first seen. A candidate or a shadow plan is
/// a card of *Waiting*, and a step with a decision not yet answered is on that decision's card ("No card twice"), not on the list. It is Wednesday 4 November 2026, 10:30 in the user's zone (+01:00), 09:30 UTC, and the day starts
/// at 09:00.
/// </summary>
public sealed class YourListTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateOnly Friday = new(2026, 11, 6);
    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;

    // 14:00–15:00 in the user's zone, with Sara.
    private static readonly CalendarEvent Budget = FakeCalendar.Meeting("evt-budget", "Budget review", Today.AddHours(13), TimeSpan.FromHours(1), [FakeCalendar.Sara]);

    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;

    public YourListTests()
    {
        _h = new CoreHarness(workTracker: _tracker, calendar: new FakeCalendar().Holding(Budget));
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        _tracker.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private async Task<IReadOnlyList<FlyoutListItem>> ListAsync() => (await _h.App.GetPanelAsync(Ct)).List;

    [Fact]
    public async Task A_line_written_down_with_a_reminder_for_later_is_on_the_list_from_the_moment_it_is_saved_with_its_image()
    {
        var captured = await _h.App.CaptureAsync("Rispondere a Luca sul layout", QuickTime.Monday, false, TestImages.Png, Ct);
        var image = Assert.Single(Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(captured.Plan.Id, Ct)).Images).Id;

        var item = Assert.Single(await ListAsync());

        Assert.Equal(
            (captured.Step, captured.Plan.Id, "Rispondere a Luca sul layout", "Mon 9 Nov, 09:00", "private item, Wed 4 Nov, 10:30", (ImageId?)image),
            (item.Id, item.Plan, item.Description, item.When, item.SourceLine, item.Image));
        Assert.Equal([(DecisionOptionKind.Done, "Done"), (DecisionOptionKind.Drop, "Drop")], item.Options.Select(o => (o.Kind, o.Label)));
    }

    [Fact]
    public async Task Every_pending_step_of_a_confirmed_extracted_plan_is_on_the_list_with_the_cards_source_line_and_done_and_drop()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday), Extracted.AfterPrevious("Book the review"));

        var list = await ListAsync();

        Assert.Equal([plan.Steps[0].Id, plan.Steps[1].Id], list.Select(i => i.Id));
        Assert.All(list, item =>
        {
            Assert.Equal((plan.Id, "pasted text, Wed 4 Nov, 10:30"), (item.Plan, item.SourceLine));
            Assert.Equal([DecisionOptionKind.Done, DecisionOptionKind.Drop], item.Options.Select(o => o.Kind));
        });
    }

    [Fact]
    public async Task A_candidate_and_a_plan_confirmed_in_shadow_mode_awaiting_confirmation_again_are_cards_of_waiting_not_on_the_list()
    {
        var candidate = await _h.CandidateAsync(Extracted.OnDate("Write the ADR", Thursday));
        var shadow = await ShadowPlanAsync(Extracted.OnDate("Send it", Thursday));
        var confirmed = await _h.ConfirmedAsync(Extracted.OnDate("Book the room", Thursday));

        var panel = await _h.App.GetPanelAsync(Ct);

        Assert.Equal([confirmed.Steps[0].Id], panel.List.Select(i => i.Id));
        Assert.Equal([shadow.Id, candidate.Id], panel.Candidates.Select(c => c.Id));
    }

    // No card twice: a step whose decision is open, presented or deferred is
    // on that card; once the decision is answered and the step still waits, it is back on the list.
    [Fact]
    public async Task A_step_with_a_decision_open_presented_or_deferred_is_on_its_card_not_on_the_list_and_back_on_it_once_postponed()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        var step = plan.Steps[0].Id;
        Assert.Equal([step], (await ListAsync()).Select(i => i.Id));

        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday));
        var decision = Assert.Single(await _h.DecisionsAboutAsync(step));
        Assert.Equal(DecisionDisposition.Open, decision.Disposition);
        Assert.Empty(await ListAsync());

        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(Assert.IsType<Flyout>(await _h.FlyoutAsync())), Ct);
        Assert.Equal(DecisionDisposition.Presented, Assert.Single(await _h.DecisionsAboutAsync(step)).Disposition);
        Assert.Empty(await ListAsync());

        await _h.App.DeferDecisionAsync(decision.Id, Ct);
        Assert.Equal([decision.Id], (await _h.App.GetPanelAsync(Ct)).Deferred.Select(d => d.Id));
        Assert.Empty(await ListAsync());

        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(step, DecisionOptionKind.Postpone, Postpone: new Postponement(3, PostponeUnit.Days))], Ct);

        var item = Assert.Single(await ListAsync());
        Assert.Equal((step, "Sun 8 Nov, 09:00"), (item.Id, item.When));
    }

    // Green, and kept: a step waiting on a condition has its "Did it happen?" card in Deferred from its
    // confirmation, and a step with no trigger is due at confirmation, so neither is on the list.
    [Fact]
    public async Task A_step_waiting_on_a_condition_and_a_step_due_at_confirmation_are_on_their_cards_in_deferred_not_on_the_list()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnConditions("Review the streams", "Anna is back"), Extracted.Manual("Write the ADR"));

        var panel = await _h.App.GetPanelAsync(Ct);

        Assert.Empty(panel.List);
        var onCards = panel.Deferred.SelectMany(d => d.Steps).Select(s => s.Id).ToHashSet();
        Assert.True(onCards.SetEquals([plan.Steps[0].Id, plan.Steps[1].Id]), "both steps are on cards of Deferred");
    }

    [Fact]
    public async Task Each_step_says_when_it_reminds_in_the_cores_words_for_every_kind_of_trigger()
    {
        await _h.App.ReadCalendarAsync(Ct);
        await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday), Extracted.AfterPrevious("Book the review"));
        await _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        await _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"));
        await _h.App.CaptureAsync("Call Luca tomorrow at 10", null, false, Ct);
        await _h.App.CaptureAsync("Mandare il verbale dopo la riunione con Sara", null, false, Ct);
        await _h.App.CaptureAsync("Comprare il latte", null, noReminder: true, Ct);

        var list = await ListAsync();

        Assert.Equal(
            [
                ("Book the review", "after: Send the retention ADR"),
                ("Call Luca tomorrow at 10", "Thu 5 Nov, 10:00"),
                ("Comprare il latte", "no reminder"),
                ("Drop LEDGER_OLD", "when PR 1301 is completed"),
                ("Mandare il verbale dopo la riunione con Sara", "when \"Budget review\" ends, Wed 4 Nov, 15:00"),
                ("Release the export", "when work item 4512 reaches Closed"),
                ("Send the retention ADR", "Thu 5 Nov, 09:00"),
            ],
            list.Select(i => (i.Description, i.When)).OrderBy(t => t.Description, StringComparer.Ordinal));
    }

    // Time first, then conditions and other steps, then no reminder.
    // The captures and the plans are made so that the order of writing is not the list's order.
    [Fact]
    public async Task The_list_holds_steps_with_a_time_by_that_time_then_steps_waiting_on_a_condition_or_another_step_by_their_plans_first_seen_then_steps_with_no_reminder_by_first_seen()
    {
        await _h.App.ReadCalendarAsync(Ct);
        await _h.App.CaptureAsync("Comprare il latte", null, noReminder: true, Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Friday), Extracted.AfterPrevious("Book the review"));
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.CaptureAsync("Call Luca tomorrow at 10", null, false, Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.CaptureAsync("Pagare la bolletta", null, noReminder: true, Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.CaptureAsync("Mandare il verbale dopo la riunione con Sara", null, false, Ct);

        var list = await ListAsync();

        Assert.Equal(
            [
                "Mandare il verbale dopo la riunione con Sara",
                "Call Luca tomorrow at 10",
                "Send the retention ADR",
                "Book the review",
                "Drop LEDGER_OLD",
                "Comprare il latte",
                "Pagare la bolletta",
            ],
            list.Select(i => i.Description));
    }

    // Drop on a step of an extracted plan is the same drop as MCP's drop_step: the step is dropped, never deleted, with
    // its plan event; and it is an answer like any card's, undone from Answered.
    [Fact]
    public async Task Drop_on_a_step_of_an_extracted_plan_is_the_drop_of_drop_step_recorded_as_an_answer_and_its_undo_puts_it_back_on_the_list()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        var step = Assert.Single(await ListAsync()).Id;

        await _h.App.AnswerStepAsync(step, DecisionOptionKind.Drop, Ct);

        Assert.Equal(StepState.Dropped, (await _h.StepAsync(plan.Id, step)).State);
        Assert.Equal(PlanEventKind.StepDropped, Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History[^1].Kind);
        var panel = await _h.App.GetPanelAsync(Ct);
        Assert.Empty(panel.List);
        var answer = Assert.Single(panel.Answered);
        Assert.Equal((AnswerCardKind.Step, step.ToString(), "Send the retention ADR", "Drop"), (answer.Card, answer.CardId, answer.Title, answer.Taken));

        await _h.App.UndoAnswerAsync(answer.Id, Ct);

        Assert.Equal([step], (await ListAsync()).Select(i => i.Id));
    }

    // A candidate confirmed the old way and marked as the migration marks it (as
    // ShadowPlanTests makes one).
    private async Task<Plan> ShadowPlanAsync(params ExtractedStep[] steps)
    {
        var candidate = await _h.CandidateAsync(steps);
        var shadow = candidate with { Status = PlanStatus.Confirmed, ConfirmedInShadowMode = true };
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Plans.Update(shadow, new PlanEvent(candidate.Id, _h.Time.GetUtcNow(), PlanEventKind.Confirmed, null, null));
            tx.Commit();
        }

        return shadow;
    }
}
