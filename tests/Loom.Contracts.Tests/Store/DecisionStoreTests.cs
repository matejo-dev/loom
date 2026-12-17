using Loom.Core;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Store.Sqlite;
using Loom.Testing;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// What is stored on the real SQLite engine: decisions, notices about a
/// source included, answered by compare-and-set; the marks and times of a step; latched and bound triggers; the shadow
/// mark; step events; and the owner-not-stated mark and the person an answer names. A restart is opening
/// the same file again.
/// </summary>
public sealed class DecisionStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void A_decision_of_each_kind_reads_back_equal_after_a_restart()
    {
        var plan = AConfirmedPlan();
        var due = ADecision(plan) with
        {
            Trigger = new TimeTrigger(T0) { LatchedAt = T0.AddMinutes(16), Condition = "after the board meeting" },
        };
        var question = new Decision(
            DecisionId.New(), DecisionKind.ConditionHappened, plan.Id, [plan.Steps[1].Id], new UserAssertedTrigger("Anna is back"),
            [new DecisionOption(plan.Steps[1].Id, DecisionOptionKind.ItHappened)],
            DecisionDisposition.Deferred, T0, null, T0, null, []);
        Write(plan, due, question);

        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var tx = owner.Begin();
        AssertSame(due, tx.Decisions.Get(due.Id));
        AssertSame(question, tx.Decisions.Get(question.Id));
        Assert.Equal([due.Id, question.Id], tx.Decisions.List().Select(d => d.Id));
        Assert.Equal([due.Id, question.Id], tx.Decisions.Of(plan.Id).Select(d => d.Id));
        Assert.Empty(tx.Decisions.Of(PlanId.New()));
    }

    [Fact]
    public void Watched_triggers_with_their_reference_state_states_watermark_block_and_latch_read_back_equal_after_a_restart()
    {
        var pr = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
        var item = Resolved.WorkItem(4512, "Split the export job").Resolved!;
        var onPr = new PullRequestTrigger(pr) { Condition = "PR 1301 \"Migrate the ledger\" is completed", Blocked = "PR 1301 was abandoned" };
        var onItem = new WorkItemStateTrigger(item, "Resolved", ["New", "Active", "Resolved", "Closed", "Removed"])
        {
            Watermark = new Watermark("7"),
            LatchedAt = T0.AddHours(1),
            Condition = "the export job is done",
        };
        var plan = AConfirmedPlan();
        plan = plan with { Steps = [plan.Steps[0], plan.Steps[1] with { Triggers = [onPr, onItem, .. plan.Steps[1].Triggers] }] };
        var due = ADecision(plan) with { Trigger = onItem };
        Write(plan, due);

        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var tx = owner.Begin();
        Assert.Equal(plan.Steps[1].Triggers, tx.Plans.Get(plan.Id)!.Steps[1].Triggers);
        Assert.Equal("PR 1301 was abandoned", tx.Plans.Get(plan.Id)!.Steps[1].Blocked);
        AssertSame(due, tx.Decisions.Get(due.Id));
    }

    [Fact]
    public void An_update_from_the_disposition_read_replaces_the_decision_and_one_from_another_changes_nothing()
    {
        var plan = AConfirmedPlan();
        var open = ADecision(plan);
        Write(plan, open);
        var answered = open with
        {
            Disposition = DecisionDisposition.Answered,
            AnsweredAt = T0.AddMinutes(3),
            Answer = [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.SnoozeOneHour)],
        };

        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            Assert.True(tx.Decisions.Update(answered, DecisionDisposition.Open));
            Assert.False(tx.Decisions.Update(answered with { Answer = [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Drop)] }, DecisionDisposition.Open));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        AssertSame(answered, read.Decisions.Get(open.Id));
    }

    [Fact]
    public void A_postponement_reads_back_with_its_answer_and_an_answer_without_one_reads_back_without()
    {
        var plan = AConfirmedPlan();
        var open = ADecision(plan) with
        {
            Options = [new DecisionOption(plan.Steps[0].Id, DecisionOptionKind.Postpone)],
        };
        var other = ADecision(plan);
        Write(plan, open, other);
        var postponed = open with
        {
            Disposition = DecisionDisposition.Answered,
            AnsweredAt = T0.AddMinutes(3),
            Answer = [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Postpone, null, new Postponement(17, PostponeUnit.Months))],
        };
        var snoozed = other with
        {
            Disposition = DecisionDisposition.Answered,
            AnsweredAt = T0.AddMinutes(4),
            Answer = [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.SnoozeOneHour)],
        };

        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            Assert.True(tx.Decisions.Update(postponed, DecisionDisposition.Open));
            Assert.True(tx.Decisions.Update(snoozed, DecisionDisposition.Open));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        AssertSame(postponed, read.Decisions.Get(open.Id));
        AssertSame(snoozed, read.Decisions.Get(other.Id));
    }

    [Fact]
    public void A_notice_about_a_source_with_no_plan_and_no_step_reads_back_equal_after_a_restart_and_is_answered_by_compare_and_set()
    {
        var plan = AConfirmedPlan();
        var due = ADecision(plan);
        var notice = new Decision(
            DecisionId.New(), DecisionKind.SourceUnreachable, null, [], null, [], DecisionDisposition.Open, T0.AddMinutes(45), null, null, null, [],
            Source: new SourceKey("cc-sessions"));
        var provider = notice with { Id = DecisionId.New(), Kind = DecisionKind.ProviderUnavailable, Source = new SourceKey("provider") };
        Write(plan, due, notice, provider);
        var answered = notice with { Disposition = DecisionDisposition.Answered, AnsweredAt = T0.AddMinutes(50) };

        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            AssertSame(notice, tx.Decisions.Get(notice.Id));
            AssertSame(provider, tx.Decisions.Get(provider.Id));
            Assert.Equal([due.Id, notice.Id, provider.Id], tx.Decisions.List().Select(d => d.Id));
            Assert.Equal([due.Id], tx.Decisions.Of(plan.Id).Select(d => d.Id));
            Assert.True(tx.Decisions.Update(answered, DecisionDisposition.Open));
            Assert.False(tx.Decisions.Update(answered, DecisionDisposition.Open));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        AssertSame(answered, read.Decisions.Get(notice.Id));
    }

    [Fact]
    public void One_owner_reads_none_of_another_owners_decisions_nor_finds_their_steps()
    {
        var plan = AConfirmedPlan();
        var decision = ADecision(plan);
        Write(plan, decision);

        using var anna = SqliteStore.Open(DbPath).ForOwner(Anna);
        using var tx = anna.Begin();
        Assert.Null(tx.Decisions.Get(decision.Id));
        Assert.Empty(tx.Decisions.List());
        Assert.Empty(tx.Decisions.Of(plan.Id));
        Assert.False(tx.Decisions.Update(decision with { Disposition = DecisionDisposition.Deferred }, DecisionDisposition.Open));
        Assert.Null(tx.Plans.OfStep(plan.Steps[0].Id));
    }

    [Fact]
    public void A_steps_marks_and_times_its_latched_and_bound_triggers_and_the_shadow_mark_read_back_equal_after_a_restart()
    {
        var plan = AConfirmedPlan() with { ConfirmedInShadowMode = true };
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(AnExcerpt(plan));
            tx.Plans.Insert(plan, new PlanEvent(plan.Id, T0, PlanEventKind.Proposed, null, null));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        var back = Assert.IsType<Plan>(read.Plans.Get(plan.Id));
        Assert.True(back.ConfirmedInShadowMode);
        Assert.Equal(plan.Steps, back.Steps);
        Assert.Equal(plan.Id, read.Plans.OfStep(plan.Steps[1].Id)?.Id);
        Assert.Null(read.Plans.OfStep(StepId.New()));
    }

    [Fact]
    public void A_step_event_keeps_its_step_in_the_plans_history()
    {
        var plan = AConfirmedPlan();
        PlanEvent[] events =
        [
            new(plan.Id, T0.AddMinutes(1), PlanEventKind.StepDue, null, null, plan.Steps[0].Id),
            new(plan.Id, T0.AddMinutes(2), PlanEventKind.StepDone, null, null, plan.Steps[0].Id),
            new(plan.Id, T0.AddMinutes(3), PlanEventKind.ConditionBound, null, null, plan.Steps[1].Id),
        ];
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(AnExcerpt(plan));
            tx.Plans.Insert(plan, new PlanEvent(plan.Id, T0, PlanEventKind.Proposed, null, null));
            foreach (var e in events)
            {
                tx.Plans.Update(plan, e);
            }

            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal([new PlanEvent(plan.Id, T0, PlanEventKind.Proposed, null, null), .. events], read.Plans.History(plan.Id));
    }

    [Fact]
    public void Change_this_step_with_its_new_date_or_conditions_and_mark_this_step_done_read_back_equal_after_a_restart()
    {
        var plan = AConfirmedPlan();
        var step = plan.Steps[1].Id;
        Decision Asked(DecisionKind kind, NewValue? value) => new(
            DecisionId.New(), kind, plan.Id, [step], null,
            [new DecisionOption(step, DecisionOptionKind.Yes), new DecisionOption(step, DecisionOptionKind.No)],
            DecisionDisposition.Deferred, T0, null, T0, null, [], NewValue: value);
        var toDate = Asked(DecisionKind.ChangeStep, new NewValue(DueAt: T0.AddDays(8)));
        var toConditions = Asked(DecisionKind.ChangeStep, new NewValue(Conditions: ["Anna approves the schema", "Luca pushes the fix"]));
        var markDone = Asked(DecisionKind.MarkStepDone, null);
        Write(plan, toDate, toConditions, markDone);
        var answered = toDate with { Disposition = DecisionDisposition.Answered, AnsweredAt = T0.AddMinutes(5), Answer = [new StepAnswer(step, DecisionOptionKind.Yes)] };

        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            Assert.True(tx.Decisions.Update(answered, DecisionDisposition.Deferred));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        AssertSame(answered, read.Decisions.Get(toDate.Id));
        AssertSame(toConditions, read.Decisions.Get(toConditions.Id));
        AssertSame(markDone, read.Decisions.Get(markDone.Id));
    }

    [Fact]
    public void A_private_plan_reads_back_private_with_the_event_of_its_addition_after_a_restart()
    {
        var plan = AConfirmedPlan() with { Private = true };
        var added = new PlanEvent(plan.Id, T0, PlanEventKind.PrivateItemAdded, null, null);
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(AnExcerpt(plan));
            tx.Plans.Insert(plan, added);
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(plan, read.Plans.Get(plan.Id));
        Assert.Equal([plan], read.Plans.List(PlanStatus.Confirmed));
        Assert.Equal([added], read.Plans.History(plan.Id));
    }

    [Fact]
    public void A_step_whose_owner_is_not_stated_and_its_question_answered_someone_elses_with_the_name_read_back_equal_after_a_restart()
    {
        var plan = AConfirmedPlan();
        plan = plan with { Steps = [plan.Steps[0], plan.Steps[1] with { OwnerNotStated = true }] };
        var step = plan.Steps[1].Id;
        var asked = new Decision(
            DecisionId.New(), DecisionKind.OwnerNotStated, plan.Id, [step], null,
            [
                new DecisionOption(step, DecisionOptionKind.Mine),
                new DecisionOption(step, DecisionOptionKind.SomeoneElse),
                new DecisionOption(step, DecisionOptionKind.Nobody),
            ],
            DecisionDisposition.Deferred, T0, null, T0, null, []);
        Write(plan, asked);
        var answered = asked with
        {
            Disposition = DecisionDisposition.Answered,
            AnsweredAt = T0.AddMinutes(5),
            Answer = [new StepAnswer(step, DecisionOptionKind.SomeoneElse, "Luca Moretti")],
        };

        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            Assert.True(tx.Decisions.Update(answered, DecisionDisposition.Deferred));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal([false, true], read.Plans.Get(plan.Id)!.Steps.Select(s => s.OwnerNotStated));
        Assert.Equal(plan, read.Plans.Get(plan.Id));
        AssertSame(answered, read.Decisions.Get(asked.Id));
    }

    [Fact]
    public void A_step_written_down_with_no_reminder_keeps_its_mark_after_a_restart_and_a_change_clears_it()
    {
        var plan = AConfirmedPlan();
        plan = plan with { Steps = [plan.Steps[0] with { Triggers = [], State = StepState.Pending, NoPrompt = true }, plan.Steps[1]] };
        Write(plan);

        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            Assert.Equal([true, false], tx.Plans.Get(plan.Id)!.Steps.Select(s => s.NoPrompt));
            Assert.Equal(plan, tx.Plans.Get(plan.Id));
            plan = plan with { Steps = [plan.Steps[0] with { NoPrompt = false }, plan.Steps[1]] };
            tx.Plans.Update(plan, new PlanEvent(plan.Id, T0.AddMinutes(1), PlanEventKind.StepEdited, null, null, plan.Steps[0].Id));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(plan, read.Plans.Get(plan.Id));
    }

    // A meeting trigger is stored with the event's id, its
    // subject, its start and end, and the attendee, besides the latch and the condition every trigger keeps.
    [Fact]
    public void Meeting_triggers_with_their_event_subject_times_attendee_condition_and_latch_read_back_equal_after_a_restart()
    {
        var with = new Loom.Core.Calendar.CalendarPerson("Galli, Sara", "sara.galli@example.com");
        var waiting = new MeetingTrigger("evt-budget", "Budget review", T0.AddHours(4), T0.AddHours(5), with) { Condition = "dopo la riunione con Sara" };
        var latched = new MeetingTrigger("evt-retro", "Retro \"Q4\"", T0.AddDays(1), T0.AddDays(1).AddMinutes(30), with)
        {
            Condition = "after the call with Sara",
            LatchedAt = T0.AddDays(1).AddMinutes(31),
        };
        var plan = AConfirmedPlan();
        plan = plan with { Steps = [plan.Steps[0], plan.Steps[1] with { Triggers = [waiting, latched, .. plan.Steps[1].Triggers] }] };
        var due = ADecision(plan) with { Trigger = latched };
        Write(plan, due);

        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var tx = owner.Begin();
        Assert.Equal(plan.Steps[1].Triggers, tx.Plans.Get(plan.Id)!.Steps[1].Triggers);
        AssertSame(due, tx.Decisions.Get(due.Id));
    }

    [Fact]
    public void A_meeting_found_decision_with_its_meetings_its_options_naming_meetings_and_an_answer_naming_one_reads_back_after_a_restart()
    {
        var with = new Loom.Core.Calendar.CalendarPerson("Galli, Sara", "sara.galli@example.com");
        var plan = AConfirmedPlan();
        var step = plan.Steps[1].Id;
        Loom.Core.Calendar.MeetingChoice[] meetings =
        [
            new("evt-budget", "Budget review", T0.AddDays(1), T0.AddDays(1).AddHours(1), with),
            new("evt-roadmap", "Roadmap", T0.AddDays(2), T0.AddDays(2).AddHours(1), with),
            new("evt-retro", "Retro", T0.AddDays(5), T0.AddDays(5).AddHours(1), with),
        ];
        var found = new Decision(
            DecisionId.New(), DecisionKind.MeetingFound, plan.Id, [step], new UserAssertedTrigger("Anna is back"),
            [
                new DecisionOption(step, DecisionOptionKind.Yes),
                new DecisionOption(step, DecisionOptionKind.OtherMeeting) { Meeting = "evt-roadmap" },
                new DecisionOption(step, DecisionOptionKind.OtherMeeting) { Meeting = "evt-retro" },
                new DecisionOption(step, DecisionOptionKind.No),
            ],
            DecisionDisposition.Answered, T0, T0.AddMinutes(1), T0, T0.AddMinutes(2),
            [new StepAnswer(step, DecisionOptionKind.OtherMeeting, Meeting: "evt-retro")],
            Meetings: meetings);
        Write(plan, found);

        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var tx = owner.Begin();
        var read = tx.Decisions.Get(found.Id);
        Assert.NotNull(read);
        AssertSame(found with { Meetings = null }, read with { Meetings = null });
        Assert.Equal(meetings, read.Meetings);
    }

    private void Write(Plan plan, params Decision[] decisions)
    {
        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var tx = owner.Begin();
        tx.Excerpts.Insert(AnExcerpt(plan));
        tx.Plans.Insert(plan, new PlanEvent(plan.Id, T0, PlanEventKind.Proposed, null, null));
        foreach (var decision in decisions)
        {
            tx.Decisions.Insert(decision);
        }

        tx.Commit();
    }

    // Records with lists compare their lists by reference, so a decision is compared field by field.
    private static void AssertSame(Decision expected, Decision? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected with { Steps = [], Options = [], Answer = [] }, actual with { Steps = [], Options = [], Answer = [] });
        Assert.Equal(expected.Steps, actual.Steps);
        Assert.Equal(expected.Options, actual.Options);
        Assert.Equal(expected.Answer, actual.Answer);
    }

    private static Decision ADecision(Plan plan) => new(
        DecisionId.New(),
        DecisionKind.StepsDue,
        plan.Id,
        [plan.Steps[0].Id],
        new AfterStepTrigger(plan.Steps[1].Id) { LatchedAt = T0 },
        [
            new DecisionOption(plan.Steps[0].Id, DecisionOptionKind.Done),
            new DecisionOption(plan.Steps[0].Id, DecisionOptionKind.SnoozeOneHour),
        ],
        DecisionDisposition.Open,
        T0,
        null,
        null,
        null,
        []);

    private static Plan AConfirmedPlan()
    {
        var first = StepId.New();
        var excerpt = ExcerptId.New();
        return new Plan(
            PlanId.New(),
            PlanStatus.Confirmed,
            excerpt,
            new SourceKey("pasted:0123456789abcdef"),
            T0,
            T0,
            [
                new Step(first, StepAction.CreateWorkItem, "Open the cleanup item", [], [new TimeTrigger(T0.AddDays(1)) { LatchedAt = T0.AddDays(2), Condition = "after the board meeting" }],
                    StepState.Due, Recurrence: TimeSpan.FromHours(4), NextPromptAt: T0.AddDays(2).AddHours(1), Late: T0.AddDays(1)),
                new Step(StepId.New(), StepAction.Remind, "Tell Luca", [], [new AfterStepTrigger(first), new UserAssertedTrigger("Anna is back") { LatchedAt = T0 }], StepState.Pending),
            ],
            [],
            "prompt-v1",
            false,
            T0);
    }

    private static Excerpt AnExcerpt(Plan plan) => new(
        plan.Excerpt,
        plan.Source,
        SourceKind.PastedText,
        T0,
        "Text pasted by the user",
        "I open the cleanup item, then tell Luca.",
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        ExcerptStatus.Analysed,
        null,
        T0,
        plan.Id);
}
