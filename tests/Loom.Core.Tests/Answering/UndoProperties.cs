using FsCheck.Xunit;
using Loom.Core.Answering;
using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Answering;

/// <summary>
/// The properties of undo, for any sequence of answers on cards (decisions, candidates, merges, steps of
/// the list), undos, polls, restarts and commands that are not answers: an undone answer leaves every row it changed as it
/// was before it, withdraws what it opened and touches nothing else; an undo refused leaves every
/// row as it found it. The rows are read from the store, not from the answer record, so that the record is checked, not
/// trusted. Each byte of the script is one event: its low bits pick the event, the others its argument.
/// </summary>
public sealed class UndoProperties
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private static CancellationToken Ct => CoreHarness.Ct;

    [Property(MaxTest = 30)]
    public async Task An_undone_answer_leaves_every_row_it_changed_as_before_it_withdraws_what_it_opened_and_touches_nothing_else(byte[] script)
    {
        await RunAsync(script, (record, beforeAnswer, afterAnswer, beforeUndo, now) =>
        {
            foreach (var (id, after) in afterAnswer.Plans)
            {
                Assert.True(beforeAnswer.Plans.TryGetValue(id, out var before), $"answer {record.Id} created plan {id}");
                Assert.Equal(before.Equals(after) ? beforeUndo.Plans[id] : before, now.Plans[id]);
            }

            foreach (var (id, after) in afterAnswer.Decisions)
            {
                if (!beforeAnswer.Decisions.TryGetValue(id, out var before))
                {
                    Assert.Equal(DecisionDisposition.Withdrawn, now.Decisions[id].Disposition);
                }
                else
                {
                    Assert.True(Same(Same(before, after) ? beforeUndo.Decisions[id] : before, now.Decisions[id]), $"decision {id} after undoing {record.Id}");
                }
            }

            // What came after the answer, a poll's new decision, is not the answer's to undo.
            foreach (var (id, decision) in beforeUndo.Decisions.Where(d => !afterAnswer.Decisions.ContainsKey(d.Key)))
            {
                Assert.True(Same(decision, now.Decisions[id]), $"decision {id}, opened after answer {record.Id}");
            }

            Assert.Equal(beforeUndo.Plans.Keys.Order(), now.Plans.Keys.Order());
            Assert.Equal(beforeUndo.Decisions.Keys.Order(), now.Decisions.Keys.Order());
        }, refused: null);
    }

    [Property(MaxTest = 30)]
    public async Task An_undo_refused_leaves_every_row_as_it_found_them(byte[] script)
    {
        await RunAsync(script, undone: null, refused: (beforeUndo, now) =>
        {
            Assert.Equal(beforeUndo.Plans.Keys.Order(), now.Plans.Keys.Order());
            foreach (var (id, plan) in beforeUndo.Plans)
            {
                Assert.Equal(plan, now.Plans[id]);
            }

            Assert.Equal(beforeUndo.Decisions.Keys.Order(), now.Decisions.Keys.Order());
            foreach (var (id, decision) in beforeUndo.Decisions)
            {
                Assert.True(Same(decision, now.Decisions[id]), $"decision {id} after a refused undo");
            }
        });
    }

    private delegate void Undone(AnswerRecord record, Rows beforeAnswer, Rows afterAnswer, Rows beforeUndo, Rows now);

    // A world of reminders due, a step waiting on another, a condition and candidates, then the script.
    private static async Task RunAsync(byte[] script, Undone? undone, Action<Rows, Rows>? refused)
    {
        using var h = new CoreHarness();
        var confirmed = new List<PlanId>
        {
            (await h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday), Extracted.AfterPrevious("Book the retro"))).Id,
            (await h.ConfirmedAsync(Extracted.OnDate("Chase Luca", Thursday), Extracted.OnDate("Send the ADR", Thursday))).Id,
        };
        await h.CandidateAsync(Extracted.Manual("Write the ADR"));
        await h.CandidateAsync(Extracted.OnConditions("Merge the streams", "the load test passed"));
        await h.CandidateAsync(Extracted.OnDate("Book the room", Thursday), Extracted.AfterPrevious("Send the invite"));
        await h.CandidateAsync(Extracted.Manual("Take the notes"));
        await h.App.CaptureAsync("Comprare il latte", null, noReminder: true, Ct);
        await h.App.CaptureAsync("Chiamare Anna", null, noReminder: true, Ct);
        await h.PollAtAsync(CoreHarness.StartOfDay(Thursday));

        // The rows just before and just after each answer the script gave, by the answer's id.
        var beforeAnswers = new Dictionary<AnswerId, Rows>();
        var afterAnswers = new Dictionary<AnswerId, Rows>();

        foreach (var op in script)
        {
            var arg = op >> 3;
            switch (op & 7)
            {
                case 0:
                    await AnsweringAsync(h, beforeAnswers, afterAnswers, () => AnswerDecisionAsync(h, arg));
                    break;
                case 1:
                    await AnsweringAsync(h, beforeAnswers, afterAnswers, () => AnswerCandidateAsync(h, arg));
                    break;
                case 2 when arg % 2 == 0:
                    await AnsweringAsync(h, beforeAnswers, afterAnswers, () => MergeAsync(h));
                    break;
                case 2:
                    await AnsweringAsync(h, beforeAnswers, afterAnswers, () => AnswerListStepAsync(h, arg));
                    break;
                case 3:
                    await UndoAsync(h, arg, beforeAnswers, afterAnswers, undone, refused);
                    break;
                case 4:
                    await h.PollAtAsync(h.Time.GetUtcNow().AddMinutes(10 * (1 + (arg % 4))));
                    break;
                case 5:
                    h.Restart();
                    break;
                case 6:
                    await NotAnAnswerAsync(() => FirstOf(h) is { } decision
                        ? decision.Disposition == DecisionDisposition.Deferred
                            ? h.App.ResurfaceDecisionAsync(decision.Id, Ct)
                            : h.App.DeferDecisionAsync(decision.Id, Ct)
                        : Task.FromResult<Decision>(null!));
                    break;
                default:
                    var plan = await h.PlanAsync(confirmed[arg % confirmed.Count]);
                    await NotAnAnswerAsync(() => h.App.EditStepAsync(plan.Steps[arg % plan.Steps.Count].Id, new StepEdit("edited " + arg.ToString(System.Globalization.CultureInfo.InvariantCulture)), Ct));
                    break;
            }
        }
    }

    // An answer on a card, with the rows just before and just after it; a refused answer changes nothing and records none.
    private static async Task AnsweringAsync(CoreHarness h, Dictionary<AnswerId, Rows> before, Dictionary<AnswerId, Rows> after, Func<Task> answer)
    {
        var rows = Read(h);
        var known = Answers(h).Select(a => a.Id).ToHashSet();
        try
        {
            await answer();
        }
        catch (LoomCommandException)
        {
            // Refused: an option no longer offered, a candidate already answered.
        }

        foreach (var given in Answers(h).Where(a => !known.Contains(a.Id)))
        {
            before[given.Id] = rows;
            after[given.Id] = Read(h);
        }
    }

    private static async Task UndoAsync(
        CoreHarness h, int arg, Dictionary<AnswerId, Rows> beforeAnswers, Dictionary<AnswerId, Rows> afterAnswers, Undone? undone, Action<Rows, Rows>? refused)
    {
        var answers = Answers(h);
        if (answers.Count == 0)
        {
            return;
        }

        var record = answers[arg % answers.Count];
        var beforeUndo = Read(h);
        try
        {
            await h.App.UndoAnswerAsync(record.Id, Ct);
        }
        catch (LoomCommandException)
        {
            refused?.Invoke(beforeUndo, Read(h));
            return;
        }

        undone?.Invoke(record, beforeAnswers[record.Id], afterAnswers[record.Id], beforeUndo, Read(h));
    }

    private static async Task NotAnAnswerAsync<T>(Func<Task<T>> command)
    {
        try
        {
            await command();
        }
        catch (LoomCommandException)
        {
            // Refused, and so changed nothing.
        }
    }

    // The first live decision, answered with one available option per step it still asks about, picked by the argument.
    private static async Task AnswerDecisionAsync(CoreHarness h, int arg)
    {
        var panel = await h.App.GetPanelAsync(Ct);
        var cards = (panel.Now?.Decisions ?? []).Concat(panel.Deferred).ToList();
        if (cards.Count == 0)
        {
            return;
        }

        var card = cards[arg % cards.Count];
        var answers = card.Steps.Select(step =>
        {
            var options = step.Options.Where(o => o.Available && o.Kind != DecisionOptionKind.SomeoneElse).ToList();
            var option = options.Count == 0 ? DecisionOptionKind.Done : options[arg % options.Count].Kind;
            return new StepAnswer(step.Id, option, Postpone: option == DecisionOptionKind.Postpone ? new Postponement(1, PostponeUnit.Hours) : null);
        });
        await h.App.AnswerDecisionAsync(card.Id, [.. answers], Ct);
    }

    private static async Task AnswerCandidateAsync(CoreHarness h, int arg)
    {
        var waiting = await h.App.ListCandidatesAsync(Ct);
        if (waiting.Count == 0)
        {
            return;
        }

        var options = Enum.GetValues<CandidateOptionKind>();
        await h.App.AnswerCandidateAsync(waiting[arg % waiting.Count].Id, options[arg % options.Length], Ct);
    }

    // A step of "Your list", answered done or drop as a card.
    private static async Task AnswerListStepAsync(CoreHarness h, int arg)
    {
        var list = (await h.App.GetPanelAsync(Ct)).List;
        if (list.Count > 0)
        {
            await h.App.AnswerStepAsync(list[arg % list.Count].Id, arg % 4 < 2 ? DecisionOptionKind.Done : DecisionOptionKind.Drop, Ct);
        }
    }

    private static async Task MergeAsync(CoreHarness h)
    {
        var waiting = (await h.App.ListCandidatesAsync(Ct)).Where(p => !p.ConfirmedInShadowMode).ToList();
        if (waiting.Count >= 2)
        {
            await h.App.MergeCandidatesAsync([waiting[^1].Id, waiting[0].Id], Ct);
        }
    }

    private static Decision? FirstOf(CoreHarness h)
    {
        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        return tx.Decisions.List().FirstOrDefault(d => d.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented or DecisionDisposition.Deferred);
    }

    // Every plan and decision of the owner, as the store holds them: what an answer and its undo may change.
    private static Rows Read(CoreHarness h)
    {
        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        return new Rows(
            Enum.GetValues<PlanStatus>().SelectMany(tx.Plans.List).ToDictionary(p => p.Id),
            tx.Decisions.List().ToDictionary(d => d.Id));
    }

    private static IReadOnlyList<AnswerRecord> Answers(CoreHarness h)
    {
        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        return tx.Answers.Since(DateTimeOffset.MinValue);
    }

    // Records with lists compare their lists by reference, so a decision is compared field by field.
    private static bool Same(Decision a, Decision b) =>
        a with { Steps = [], Options = [], Answer = [], Evidence = null } == b with { Steps = [], Options = [], Answer = [], Evidence = null }
        && a.Steps.SequenceEqual(b.Steps)
        && a.Options.SequenceEqual(b.Options)
        && a.Answer.SequenceEqual(b.Answer)
        && (a.Evidence ?? []).SequenceEqual(b.Evidence ?? []);

    private sealed record Rows(IReadOnlyDictionary<PlanId, Plan> Plans, IReadOnlyDictionary<DecisionId, Decision> Decisions);
}
