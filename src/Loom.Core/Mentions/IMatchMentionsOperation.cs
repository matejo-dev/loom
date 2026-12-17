using Loom.Core.Extraction;

namespace Loom.Core.Mentions;

/// <summary>
/// The port through which the core asks whether new mentions say that conditions bound to mentions happened: the match
/// operation, one call per poll for everything left to check. Scenario tests fake it at the
/// level of its meaning: "given the match pairs condition C with the mention saying M".
/// </summary>
public interface IMatchMentionsOperation
{
    Task<MentionMatchOutcome> MatchAsync(MentionMatchRequest request, CancellationToken cancellationToken);
}

/// <summary>Everything one call checks: every condition and every mention left to check, each with an id of the call.</summary>
/// <param name="Conditions">The conditions bound to mentions still waiting, each with what the call needs to judge it.</param>
/// <param name="Mentions">The mentions to check them against.</param>
public sealed record MentionMatchRequest(IReadOnlyList<MentionCondition> Conditions, IReadOnlyList<MentionToCheck> Mentions);

/// <summary>One condition bound to mentions, as the match operation receives it.</summary>
/// <param name="Id">Its id in this call, chosen by the core; a match names it.</param>
/// <param name="Text">The condition's text.</param>
/// <param name="Step">The description of the step that waits on it.</param>
/// <param name="Source">The source of its plan: the context of the text the plan was extracted from.</param>
public sealed record MentionCondition(string Id, string Text, string Step, string Source);

/// <summary>One mention, as the match operation receives it.</summary>
/// <param name="Id">Its id in this call, chosen by the core; a match names it.</param>
/// <param name="Author">Who wrote it.</param>
/// <param name="WrittenAt">When it was written.</param>
/// <param name="Text">Its text; a match's quote must be found in it.</param>
/// <param name="Source">Where it was written: the PR and its title.</param>
public sealed record MentionToCheck(string Id, string Author, DateTimeOffset WrittenAt, string Text, string Source);

/// <summary>
/// The outcome of one match. <see cref="Matches"/> is set only when <see cref="Status"/> is
/// <see cref="ExtractionStatus.Ok"/>: an answer that names an id not sent, or quotes words not in its mention, is malformed,
/// so no unchecked match leaves the operation.
/// </summary>
/// <param name="Status">How the match ended, as every operation reports it.</param>
/// <param name="Matches">The matches, possibly none, or null when the status is not ok.</param>
/// <param name="PromptVersion">The version of the prompt and schema that produced it.</param>
/// <param name="Detail">Why the match failed, for diagnostics; null when it succeeded.</param>
/// <param name="Model">The model the service reported, or null.</param>
public sealed record MentionMatchOutcome(
    ExtractionStatus Status,
    IReadOnlyList<MentionMatch>? Matches,
    string PromptVersion,
    string? Detail,
    string? Model = null)
{
    /// <summary>
    /// Every call made to the provider for this outcome, one per attempt in the order made, retries and attempts that were
    /// not ok included; empty when no provider was called.
    /// </summary>
    public IReadOnlyList<ProviderCall> Calls { get; init; } = [];
}

/// <summary>A mention the operation found to say that a condition happened.</summary>
/// <param name="ConditionId">The condition's id in the call.</param>
/// <param name="MentionId">The mention's id in the call.</param>
/// <param name="EvidenceQuote">The words of the mention that say so, verbatim, with the mention's own characters.</param>
public sealed record MentionMatch(string ConditionId, string MentionId, string EvidenceQuote);
