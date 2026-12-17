using Loom.Core.Answering;
using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Intake;
using Loom.Core.Noise;
using Loom.Core.Storage;

namespace Loom.Core.Presenting;

/// <summary>
/// The cards already answered, as the panel and the flyout list them at their end with "Undo": the answers not undone, newest first, read from the answer records.
/// </summary>
internal static class AnsweredCards
{
    /// <summary>
    /// Every answer given at or after <paramref name="since"/>, the latest digest time, and not undone: the panel's
    /// *Answered* and <c>list_answers</c>.
    /// </summary>
    public static IReadOnlyList<FlyoutAnswer> Since(
        DateTimeOffset since, IStoreTransaction tx, IReadOnlyDictionary<SourceKey, string> registered, WebPages pages, LoomSettings settings) =>
    [
        .. Enumerable.Reverse(tx.Answers.Since(since).Where(a => a.UndoneAt is null).ToList())
            .Select(a => FlyoutBuilder.Answer(a, tx, registered, pages, settings)),
    ];

    /// <summary>
    /// The answered cards of <paramref name="flyout"/>, read from what is already kept, with no store
    /// change: the answers not undone given since the last flyout was closed with "later" or its X, on a card the flyout
    /// showed (a decision presented just before the answer, a decision deferred or a candidate the digest on screen carried),
    /// while a card shown with it is still to answer: a decision of the flyout presented by then, or the digest on screen
    /// since then. Once a flyout's last card is answered its answered cards are on no later flyout. An answer given before
    /// <paramref name="since"/>, the latest digest time, can no longer be undone and is not among them.
    /// </summary>
    /// <param name="live">The decisions not yet answered nor withdrawn, from which the flyout was built.</param>
    public static IReadOnlyList<FlyoutAnswer> OnFlyout(
        Flyout flyout,
        IReadOnlyList<Decision> live,
        DateTimeOffset since,
        IStoreTransaction tx,
        IReadOnlyDictionary<SourceKey, string> registered,
        WebPages pages,
        LoomSettings settings)
    {
        var lastClosed = new[] { tx.Noise.Last(NoiseEventKind.FlyoutLater)?.At, tx.Noise.Last(NoiseEventKind.FlyoutDismissed)?.At }.Max();
        var digest = TrayReports.Last(tx.Noise).LastDigest;
        var digestShownAt = flyout.Digest is not null && digest is { Closed: false } ? tx.Noise.Last(NoiseEventKind.DigestShown)?.At : null;
        var onScreen = flyout.Decisions.Select(d => d.Id).ToHashSet();
        var presentedAt = live.Where(d => onScreen.Contains(d.Id)).Select(d => d.PresentedAt).OfType<DateTimeOffset>().ToList();

        bool DigestOnScreenAt(DateTimeOffset at) => digestShownAt is { } shown && shown <= at;
        bool StillToAnswerAt(DateTimeOffset at) => presentedAt.Any(p => p <= at) || DigestOnScreenAt(at);
        bool WasOnTheFlyout(AnswerRecord answer) => answer.Card switch
        {
            AnswerCardKind.Decision => answer.Before.Decisions.FirstOrDefault(d => d.Id.ToString() == answer.CardId) is { } asked
                && (asked.Disposition == DecisionDisposition.Presented
                    || (asked.Disposition == DecisionDisposition.Deferred && DigestOnScreenAt(answer.At))),
            AnswerCardKind.Candidate or AnswerCardKind.Merge => DigestOnScreenAt(answer.At)
                && answer.Before.Plans.FirstOrDefault(p => p.Id.ToString() == answer.CardId) is { } plan
                && plan.CreatedAt < digest!.Until,
            _ => false,
        };

        return
        [
            .. Enumerable.Reverse(tx.Answers.Since(lastClosed > since ? lastClosed.Value : since).ToList())
                .Where(a => a.UndoneAt is null && !(a.At <= lastClosed) && WasOnTheFlyout(a) && StillToAnswerAt(a.At))
                .Select(a => FlyoutBuilder.Answer(a, tx, registered, pages, settings)),
        ];
    }
}
