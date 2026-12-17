namespace Loom.Core.Noise;

/// <summary>
/// One entry of the noise log: what loom put in front of the user. It logs
/// candidates presented, whose answers are plan events; the flyouts and digests the tray reported shown,
/// answered "later" and dismissed; the suggestions shown, acted on and ignored.
/// </summary>
/// <param name="At">When.</param>
/// <param name="Kind">What was shown.</param>
/// <param name="Subject">
/// The id of what was shown: a candidate's plan id; for a flyout, the ids of its decisions and, when it showed the digest,
/// the digest's end, separated by spaces; for a digest, its start (empty for the first digest) and its end; for a
/// suggestion, its id.
/// </param>
public sealed record NoiseEvent(DateTimeOffset At, NoiseEventKind Kind, string Subject);

public enum NoiseEventKind
{
    CandidatePresented,

    /// <summary>The tray reported a flyout shown that showed something new.</summary>
    FlyoutShown,

    /// <summary>The user answered a flyout "later".</summary>
    FlyoutLater,

    /// <summary>The user closed a flyout's window, which counts as "later".</summary>
    FlyoutDismissed,

    /// <summary>A flyout showed a digest not shown before; the last one is where the next digest starts.</summary>
    DigestShown,

    /// <summary>The flyout that showed a digest was closed, with "later" or its window: the digest leaves the screen.</summary>
    DigestClosed,

    /// <summary>
    /// A suggestion a listing for the panel held for the first time: logged once per suggestion.
    /// </summary>
    SuggestionShown,

    /// <summary>The user acted on a suggestion: the capture saved it as a private item.</summary>
    SuggestionActed,

    /// <summary>The user ignored a suggestion.</summary>
    SuggestionIgnored,
}

/// <summary>The noise log's counts over the last 7 and 30 days.</summary>
/// <param name="SuggestionTypesHidden">
/// The suggestion types hidden now: a count of the moment, not of a window.
/// </param>
public sealed record NoiseCounts(NoiseWindow Last7Days, NoiseWindow Last30Days, int SuggestionTypesHidden = 0);

/// <summary>
/// Counts of one window, ending now. A candidate counts in the window where it was presented, confirmed or
/// rejected, each event on its own.
/// </summary>
/// <param name="Presented">Candidates a read first returned to the user.</param>
/// <param name="ConfirmedUnedited">Candidates confirmed as loom proposed them.</param>
/// <param name="ConfirmedEdited">Candidates confirmed after the user changed them.</param>
/// <param name="ConfirmedAlreadyDone">
/// Candidates confirmed as already done: correct extractions the user fulfilled before answering. Counted
/// once, whether edited or not, and never among the other confirmations.
/// </param>
/// <param name="RejectedNotACommitment">Rejected: not a commitment.</param>
/// <param name="RejectedDuplicate">Rejected: a duplicate.</param>
/// <param name="RejectedAlreadyDone">Rejected: already done.</param>
/// <param name="RejectedOther">Rejected for another reason.</param>
/// <param name="UnreviewedOver48Hours">
/// Candidates proposed in the window that stayed without an answer for more than 48 hours after they were
/// proposed, whether answered later or still open.
/// </param>
/// <param name="PossibleDuplicatesPresented">
/// Steps marked as a possible duplicate in the candidates presented in the window.
/// </param>
/// <param name="PossibleDuplicatesNotKept">
/// Of those marked steps, the ones the user removed before confirming or rejected with their candidate, counted in the
/// window of the confirmation or the rejection.
/// </param>
/// <param name="FlyoutsShown">Flyouts the tray reported shown that showed something new.</param>
/// <param name="FlyoutsLater">Flyouts the user answered "later".</param>
/// <param name="FlyoutsDismissed">Flyouts the user closed without answering, which counts as "later".</param>
/// <param name="Merged">
/// Candidates the user merged into another, counted apart from confirmations and
/// rejections.
/// </param>
/// <param name="SuggestionsShown">Suggestions shown on the panel for the first time.</param>
/// <param name="SuggestionsActed">Suggestions the user acted on through the capture.</param>
/// <param name="SuggestionsIgnored">Suggestions the user ignored.</param>
public sealed record NoiseWindow(
    int Presented,
    int ConfirmedUnedited,
    int ConfirmedEdited,
    int ConfirmedAlreadyDone,
    int RejectedNotACommitment,
    int RejectedDuplicate,
    int RejectedAlreadyDone,
    int RejectedOther,
    int UnreviewedOver48Hours,
    int PossibleDuplicatesPresented,
    int PossibleDuplicatesNotKept,
    int FlyoutsShown = 0,
    int FlyoutsLater = 0,
    int FlyoutsDismissed = 0,
    int Merged = 0,
    int SuggestionsShown = 0,
    int SuggestionsActed = 0,
    int SuggestionsIgnored = 0);
