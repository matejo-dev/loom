using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Core.Storage;

namespace Loom.Core.Answering;

/// <summary>
/// "Undo" on an answered card, carried out in the daemon: the rows the answer
/// changed are put back as they were before it, by compare-and-set on the state it left. Nothing is deleted: a
/// decision the answer opened is withdrawn, each plan gets an <see cref="PlanEventKind.AnswerUndone"/> event after the
/// answer's own, and the answer is marked undone.
/// </summary>
internal static class AnswerUndo
{
    /// <summary>Undoes <paramref name="id"/> in <paramref name="tx"/> and returns it marked undone.</summary>
    /// <param name="latestDigest">The latest digest time: an answer given before it can no longer be undone.</param>
    /// <param name="words">An answer in the user's words, to name a later answer that refuses the undo.</param>
    /// <exception cref="LoomCommandException">
    /// No such answer of this owner, already undone, given before the latest digest time, built on by a later answer (named,
    /// to undo first: no cascade), or a row changed since by anything else. Nothing is changed.
    /// </exception>
    public static AnswerRecord Undo(
        IStoreTransaction tx, AnswerId id, DateTimeOffset now, DateTimeOffset latestDigest, Func<AnswerRecord, FlyoutAnswer> words)
    {
        var answer = tx.Answers.Get(id) ?? throw new LoomCommandException($"There is no answer {id}; nothing was changed.");
        if (answer.UndoneAt is not null)
        {
            throw new LoomCommandException("This answer is already undone; nothing was changed.");
        }

        if (answer.At < latestDigest)
        {
            throw new LoomCommandException(
                "This answer was given before the last digest, and an answer can be undone only until the next digest; nothing was changed.");
        }

        // The latest answer given after it, not undone, that started from a row this one left: it is to be undone first.
        var later = tx.Answers.Since(answer.At)
            .SkipWhile(a => a.Id != answer.Id)
            .Skip(1)
            .LastOrDefault(a => a.UndoneAt is null && BuiltOn(a, answer));
        if (later is not null)
        {
            var named = words(later);
            throw new LoomCommandException(
                $"A later answer changed what this one did: \"{named.Title}\", {named.Taken}. Undo that one first; nothing was changed.");
        }

        var plans = answer.After.Plans.Select(after => (After: after, Now: tx.Plans.Get(after.Id))).ToList();
        var decisions = answer.After.Decisions.Select(after => (After: after, Now: tx.Decisions.Get(after.Id))).ToList();
        if (plans.Any(p => p.Now is null || !SamePlan(p.Now, p.After)) || decisions.Any(d => d.Now is null || !SameDecision(d.Now, d.After)))
        {
            throw new LoomCommandException(
                "What this answer changed has changed since (an edit, a poll or another command); nothing was changed.");
        }

        foreach (var (after, current) in plans)
        {
            // Presenting a plan is not a change of it (IPlanRepository.MarkPresented): its stamp is kept.
            var before = answer.Before.Plans.Single(p => p.Id == after.Id);
            tx.Plans.Update(before with { PresentedAt = current!.PresentedAt }, new PlanEvent(after.Id, now, PlanEventKind.AnswerUndone, null, null));
        }

        foreach (var (after, current) in decisions)
        {
            var restored = answer.Before.Decisions.FirstOrDefault(d => d.Id == after.Id)
                ?? current! with { Disposition = DecisionDisposition.Withdrawn, WithdrawnAt = now };
            _ = tx.Decisions.Update(restored, current!.Disposition);
        }

        if (!tx.Answers.MarkUndone(answer.Id, now))
        {
            throw new InvalidOperationException($"Answer {answer.Id} was read not undone in this transaction.");
        }

        return answer with { UndoneAt = now };
    }

    // A later answer built on an earlier one when it started from a row the earlier one left.
    private static bool BuiltOn(AnswerRecord later, AnswerRecord earlier) =>
        later.Before.Plans.Any(p => earlier.After.Plans.Any(e => e.Id == p.Id))
        || later.Before.Decisions.Any(d => earlier.After.Decisions.Any(e => e.Id == d.Id));

    // A plan as the answer left it, but for the stamp of its first presentation, which is not a change.
    private static bool SamePlan(Plan current, Plan after) => (current with { PresentedAt = after.PresentedAt }).Equals(after);

    // A decision as the answer left it; one it left open may have been shown on a flyout since, which is not a change.
    private static bool SameDecision(Decision current, Decision after) =>
        AnswerRowsCompare.Same(current, after)
        || (after.Disposition == DecisionDisposition.Open
            && current.Disposition == DecisionDisposition.Presented
            && AnswerRowsCompare.Same(current with { Disposition = DecisionDisposition.Open, PresentedAt = after.PresentedAt }, after));
}
