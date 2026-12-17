using Loom.Core.Plans;
using Loom.Core.Storage;
using Loom.Core.Suggesting;

namespace Loom.Core.Noise;

/// <summary>The noise log's counts: queries over the noise stream and the plan stream.</summary>
internal static class NoiseCounter
{
    private static readonly TimeSpan Unreviewed = TimeSpan.FromHours(48);

    /// <param name="hideAfter">The ignored suggestions that hide a type, for the types hidden now.</param>
    public static NoiseCounts Count(IStoreTransaction tx, DateTimeOffset now, int hideAfter) =>
        new(
            Window(tx, now, now.AddDays(-7)),
            Window(tx, now, now.AddDays(-30)),
            SuggestionListing.Hidden(tx.Suggestions.List(), tx.Suggestions.TypesShown(), hideAfter).Count);

    private static NoiseWindow Window(IStoreTransaction tx, DateTimeOffset now, DateTimeOffset since)
    {
        var noise = tx.Noise.Since(since);
        var presentedEvents = noise.Where(e => e.Kind == NoiseEventKind.CandidatePresented).ToList();
        var events = tx.Plans.EventsSince(since);
        var confirmed = events
            .Where(e => e.Kind == PlanEventKind.Confirmed)
            .Select(e => (Answer: e, Plan: tx.Plans.Get(e.Plan)!))
            .ToList();

        // The answer is read from the event, never from the steps, which are marked done on plans confirmed as
        // usual. A confirmation as already done is counted once, whether edited or not.
        // NOTE: an answer undone keeps its Confirmed or Rejected event, followed by an
        // AnswerUndone one, so it is still counted here, and the answer given after it is counted too. How an undone answer
        // should count is still open.
        var asUsual = confirmed.Where(c => c.Answer.Reason != RejectionReason.AlreadyDone).Select(c => c.Plan).ToList();
        var rejected = events.Where(e => e.Kind == PlanEventKind.Rejected).ToList();

        var unreviewed = events
            .Where(e => e.Kind == PlanEventKind.Proposed)
            .Count(proposed =>
            {
                var answer = tx.Plans.History(proposed.Plan)
                    .FirstOrDefault(e => e.Kind is PlanEventKind.Confirmed or PlanEventKind.Rejected);
                return (answer?.At ?? now) - proposed.At > Unreviewed;
            });

        // A marked step is counted from the steps as proposed, which keep their mark whatever the user does to the plan.
        // NOTE: a candidate merged into another is a rejection here, so its marked steps count as not kept,
        // although a copy of each lives on in the plan that stays (how they should count is still open).
        var marksPresented = presentedEvents.Sum(e => Marked(tx, PlanId.Parse(e.Subject)).Count);
        var marksNotKept =
            confirmed.Sum(c => Marked(tx, c.Plan.Id).Count(marked => !c.Plan.Steps.Any(s => s.Id == marked.Step)))
            + rejected.Sum(e => Marked(tx, e.Plan).Count);

        return new NoiseWindow(
            presentedEvents.Count,
            asUsual.Count(p => !p.Edited),
            asUsual.Count(p => p.Edited),
            confirmed.Count(c => c.Answer.Reason == RejectionReason.AlreadyDone),
            rejected.Count(e => e.Reason == RejectionReason.NotACommitment),
            rejected.Count(e => e.Reason == RejectionReason.Duplicate),
            rejected.Count(e => e.Reason == RejectionReason.AlreadyDone),
            rejected.Count(e => e.Reason == RejectionReason.Other),
            unreviewed,
            marksPresented,
            marksNotKept,
            noise.Count(e => e.Kind == NoiseEventKind.FlyoutShown),
            noise.Count(e => e.Kind == NoiseEventKind.FlyoutLater),
            noise.Count(e => e.Kind == NoiseEventKind.FlyoutDismissed),
            rejected.Count(e => e.Reason == RejectionReason.Merged),
            noise.Count(e => e.Kind == NoiseEventKind.SuggestionShown),
            noise.Count(e => e.Kind == NoiseEventKind.SuggestionActed),
            noise.Count(e => e.Kind == NoiseEventKind.SuggestionIgnored));
    }

    // The steps of a plan that were proposed marked as a possible duplicate.
    private static List<ProposedStep> Marked(IStoreTransaction tx, PlanId plan) =>
        [.. tx.ProposedSteps.Of(plan).Where(p => p.PossibleDuplicateOf is not null)];
}
