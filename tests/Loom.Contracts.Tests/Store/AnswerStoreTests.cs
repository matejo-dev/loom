using Loom.Core;
using Loom.Core.Answering;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Store.Sqlite;
using Loom.Testing;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The answer records on the real SQLite engine: each answer with the rows it changed,
/// before and after, whole, so that an undo can put them back exactly, the parts no surface shows included (a reference's
/// locator, a watched trigger's watermark); listed from a time; marked undone once, by compare-and-set; never removed; one
/// owner's only. A restart is opening the same file again.
/// </summary>
public sealed class AnswerStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset T0 = new(2026, 11, 5, 8, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void An_answer_reads_back_after_a_restart_with_every_row_it_changed_before_and_after_whole()
    {
        var answer = AnAnswer(T0);
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Answers.Insert(answer);
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        AssertSame(answer, read.Answers.Get(answer.Id));
        Assert.Null(read.Answers.Get(AnswerId.New()));
    }

    [Fact]
    public void Answers_are_listed_from_a_time_oldest_first_undone_ones_included_and_an_answer_is_marked_undone_once()
    {
        var early = AnAnswer(T0);
        var late = AnAnswer(T0.AddHours(2));
        var later = AnAnswer(T0.AddHours(3));
        using var owner = SqliteStore.Open(DbPath).ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            tx.Answers.Insert(later);
            tx.Answers.Insert(early);
            tx.Answers.Insert(late);
            tx.Commit();
        }

        using (var tx = owner.Begin())
        {
            Assert.True(tx.Answers.MarkUndone(late.Id, T0.AddHours(4)));
            Assert.False(tx.Answers.MarkUndone(late.Id, T0.AddHours(5)));
            Assert.False(tx.Answers.MarkUndone(AnswerId.New(), T0.AddHours(5)));
            tx.Commit();
        }

        using var read = owner.Begin();
        Assert.Equal([late.Id, later.Id], read.Answers.Since(T0.AddHours(2)).Select(a => a.Id));
        Assert.Equal([early.Id, late.Id, later.Id], read.Answers.Since(DateTimeOffset.MinValue).Select(a => a.Id));
        Assert.Equal(T0.AddHours(4), read.Answers.Get(late.Id)!.UndoneAt);
        Assert.Null(read.Answers.Get(later.Id)!.UndoneAt);
    }

    [Fact]
    public void Another_owner_sees_no_answer_and_cannot_mark_one_undone()
    {
        var answer = AnAnswer(T0);
        var store = SqliteStore.Open(DbPath);
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Answers.Insert(answer);
            tx.Commit();
        }

        using (var other = store.ForOwner(Anna))
        using (var tx = other.Begin())
        {
            Assert.Null(tx.Answers.Get(answer.Id));
            Assert.Empty(tx.Answers.Since(DateTimeOffset.MinValue));
            Assert.False(tx.Answers.MarkUndone(answer.Id, T0.AddHours(1)));
            tx.Commit();
        }

        using var mine = store.ForOwner(Dario);
        using var read = mine.Begin();
        Assert.Null(read.Answers.Get(answer.Id)!.UndoneAt);
    }

    // An answer to a decision about two steps: done, which latched the step waiting on it and opened its decision.
    private static AnswerRecord AnAnswer(DateTimeOffset at)
    {
        var before = APlan();
        var asked = ADecision(before, at);
        var after = before with
        {
            Steps =
            [
                before.Steps[0] with { State = StepState.Done },
                before.Steps[1] with { State = StepState.Due, Triggers = [before.Steps[1].Triggers[0] with { LatchedAt = at }] },
                before.Steps[2],
            ],
        };
        var answered = asked with
        {
            Disposition = DecisionDisposition.Answered,
            AnsweredAt = at,
            Answer = [new StepAnswer(before.Steps[0].Id, DecisionOptionKind.Done)],
        };
        var opened = asked with
        {
            Id = DecisionId.New(),
            Steps = [before.Steps[1].Id],
            Trigger = new AfterStepTrigger(before.Steps[0].Id) { LatchedAt = at },
            Options = [new DecisionOption(before.Steps[1].Id, DecisionOptionKind.Postpone)],
            Disposition = DecisionDisposition.Open,
            OpenedAt = at,
            PresentedAt = null,
        };
        return new AnswerRecord(
            AnswerId.New(), AnswerCardKind.Decision, asked.Id.ToString(), "done", at, new AnswerRows([before], [asked]), new AnswerRows([after], [answered, opened]));
    }

    // A confirmed plan whose rows carry what no surface shows: a resolved reference's locator, a watched trigger's
    // watermark and block, a latched time, a condition's text, the context of others' commitments.
    private static Plan APlan()
    {
        var first = StepId.New();
        var pr = Resolved.Pr(1301, "Migrate the ledger");
        return new Plan(
            PlanId.New(),
            PlanStatus.Confirmed,
            ExcerptId.New(),
            new SourceKey("pasted:0123456789abcdef"),
            T0.AddDays(-1),
            T0.AddDays(-1),
            [
                new Step(first, StepAction.SendMessage, "Send the retention ADR", [pr], [new TimeTrigger(T0) { LatchedAt = T0 }], StepState.Due,
                    Recurrence: TimeSpan.FromHours(4), NextPromptAt: T0.AddHours(1)),
                new Step(StepId.New(), StepAction.Remind, "Tell Luca", [], [new AfterStepTrigger(first)], StepState.Pending),
                new Step(StepId.New(), StepAction.ReviewPullRequest, "Review the migration", [pr],
                    [
                        new PullRequestTrigger(pr.Resolved!) { Condition = "PR 1301 \"Migrate the ledger\" is completed", Blocked = "PR 1301 was abandoned", Watermark = new Watermark("{\"rev\":7}") },
                        new UserAssertedTrigger("Anna is back") { Mentions = true },
                    ],
                    StepState.Pending,
                    OwnerNotStated: true),
            ],
            [new CommitmentByOther("Anna Ferri", "Anna reviews the ADR")],
            "prompt-v1",
            Edited: true,
            PresentedAt: T0.AddDays(-1));
    }

    private static Decision ADecision(Plan plan, DateTimeOffset at) => new(
        DecisionId.New(),
        DecisionKind.StepsDue,
        plan.Id,
        [plan.Steps[0].Id],
        new TimeTrigger(T0) { LatchedAt = T0 },
        [
            new DecisionOption(plan.Steps[0].Id, DecisionOptionKind.Done),
            new DecisionOption(plan.Steps[0].Id, DecisionOptionKind.Postpone),
        ],
        DecisionDisposition.Presented,
        T0,
        at.AddMinutes(-1),
        null,
        null,
        []);

    private static void AssertSame(AnswerRecord expected, AnswerRecord? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(
            (expected.Id, expected.Card, expected.CardId, expected.Option, expected.At, expected.UndoneAt),
            (actual.Id, actual.Card, actual.CardId, actual.Option, actual.At, actual.UndoneAt));
        foreach (var (want, got) in new[] { (expected.Before, actual.Before), (expected.After, actual.After) })
        {
            Assert.Equal(want.Plans, got.Plans);
            Assert.Equal(want.Decisions.Count, got.Decisions.Count);
            foreach (var (w, g) in want.Decisions.Zip(got.Decisions))
            {
                Assert.Equal(w with { Steps = [], Options = [], Answer = [] }, g with { Steps = [], Options = [], Answer = [] });
                Assert.Equal(w.Steps, g.Steps);
                Assert.Equal(w.Options, g.Options);
                Assert.Equal(w.Answer, g.Answer);
            }
        }
    }
}
