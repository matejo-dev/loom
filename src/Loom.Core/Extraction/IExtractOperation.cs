namespace Loom.Core.Extraction;

/// <summary>
/// The port through which the core asks for the extraction of one source text.
/// Scenario tests fake it at the level of its meaning: "given the extraction yields plan P".
/// </summary>
public interface IExtractOperation
{
    Task<ExtractionOutcome> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken);
}

/// <summary>One source text to extract from, with the metadata the extraction needs.</summary>
/// <param name="SourceKind">What kind of text this is.</param>
/// <param name="Timestamp">When the source was written; relative dates are resolved against it.</param>
/// <param name="Context">Metadata about the source (project, PR, participants), not part of the text.</param>
/// <param name="Text">The source text itself.</param>
/// <param name="UserName">The user whose commitments become steps.</param>
public sealed record ExtractionRequest(
    SourceKind SourceKind,
    DateTimeOffset Timestamp,
    string Context,
    string Text,
    string UserName);

/// <summary>The kinds of source text the extraction is told about.</summary>
public enum SourceKind
{
    PrReview,
    ClaudeSession,
    PastedText,
    Transcript,

    /// <summary>
    /// The description and the comments of an Azure DevOps work item in the watched set; told to the extraction as <c>work_item</c>.
    /// </summary>
    WorkItem,

    /// <summary>
    /// The user's new messages of one Teams chat with their chat's context; told to the
    /// extraction as <c>chat</c>. Its steps become suggestions, never a candidate.
    /// </summary>
    Chat,

    /// <summary>
    /// The new turns of one Codex session with the turns just before them; told to the
    /// extraction as <c>codex_session</c>.
    /// </summary>
    CodexSession,

    /// <summary>
    /// The new messages of one Slack thread, or of one channel's day of messages without replies, with the messages just
    /// before them as context; told to the extraction as <c>slack_thread</c>.
    /// </summary>
    SlackThread,
}

/// <summary>
/// The outcome of one extraction. <see cref="Result"/> is set only when <see cref="Status"/> is
/// <see cref="ExtractionStatus.Ok"/>: no partial result ever leaves the operation.
/// </summary>
/// <param name="Status">How the extraction ended.</param>
/// <param name="Result">The typed result, or null when the status is not ok.</param>
/// <param name="PromptVersion">The version of the prompt and schema that produced it, stored with every result.</param>
/// <param name="Detail">Why the extraction failed, for diagnostics; null when it succeeded.</param>
/// <param name="Model">
/// The model the service reported having used for the answer, or null when it reported none; kept with the
/// answer's analysis.
/// </param>
public sealed record ExtractionOutcome(
    ExtractionStatus Status,
    ExtractionResult? Result,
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

/// <summary>
/// Truncated, refused and malformed are bad output; unavailable is a provider that
/// could not be reached, which is not bad output.
/// </summary>
public enum ExtractionStatus
{
    Ok,
    Truncated,
    Refused,
    Malformed,
    Unavailable,
}
