using Loom.Core.Extraction;

namespace Loom.Core.Intake;

/// <summary>
/// One text handed to the extraction, kept as evidence because some sources delete their
/// files. Identified within its source by the hash of its content, so the same content is never analysed twice.
/// </summary>
/// <param name="Id">The excerpt's id.</param>
/// <param name="Source">The source the text comes from.</param>
/// <param name="Kind">The kind of source, as told to the extraction.</param>
/// <param name="Timestamp">When the source was written.</param>
/// <param name="Context">Metadata about the source sent with the text.</param>
/// <param name="Text">The text itself.</param>
/// <param name="ContentHash">SHA-256 of the text, lowercase hex; for a chat excerpt, of the text and the ids of its new
/// messages.</param>
/// <param name="Status">Whether the excerpt has been analysed.</param>
/// <param name="Detail">Why the last analysis failed, for the user; null when it did not.</param>
/// <param name="AddedAt">When loom received the excerpt.</param>
/// <param name="Candidate">The candidate plan the analysis produced, if it produced one.</param>
/// <param name="Origin">
/// The repository and branch the text was written in, as its feed reported them, or null; kept so that a retry
/// resolves references as the first analysis did.
/// </param>
public sealed record Excerpt(
    ExcerptId Id,
    SourceKey Source,
    SourceKind Kind,
    DateTimeOffset Timestamp,
    string Context,
    string Text,
    string ContentHash,
    ExcerptStatus Status,
    string? Detail,
    DateTimeOffset AddedAt,
    PlanId? Candidate,
    GitOrigin? Origin = null);

/// <summary>
/// <see cref="Pending"/>: not analysed yet, or the provider could not be reached, so the next poll
/// tries again. <see cref="NotAnalysed"/>: the extraction gave bad output; only the user's retry
/// tries again.
/// </summary>
public enum ExcerptStatus
{
    Pending,
    Analysed,
    NotAnalysed,
}

/// <summary>
/// Optional text from a source: something worth tracking that nobody committed to. The user
/// acts on it through the capture, which makes a private item of it, or ignores it; ignoring the suggestions of
/// one type feeds its suppression.
/// </summary>
/// <param name="Id">The suggestion's id.</param>
/// <param name="Excerpt">The excerpt whose analysis returned it.</param>
/// <param name="Type">
/// Its type, the key suggestions are counted by: <c>&lt;source kind&gt;:note</c> for a suggestion the extraction returned as one, the source
/// kind as the extraction is told it (<c>pasted_text:note</c>); chats add <c>chat:&lt;kind of work&gt;</c> for a chat's steps.
/// </param>
/// <param name="Text">The text, as the extraction returned it.</param>
/// <param name="CreatedAt">When loom stored it.</param>
public sealed record Suggestion(SuggestionId Id, ExcerptId Excerpt, string Type, string Text, DateTimeOffset CreatedAt)
{
    /// <summary>Open until the user answers it, then acted on or ignored, once.</summary>
    public SuggestionState State { get; init; } = SuggestionState.Open;

    /// <summary>When the user acted on it or ignored it; null while it is open.</summary>
    public DateTimeOffset? AnsweredAt { get; init; }

    /// <summary>Acted on, the plan of the private item the capture made of it; else null.</summary>
    public PlanId? Plan { get; init; }
}

/// <summary>
/// Where a suggestion is. An open suggestion older than 14 days is not a state of its own: it
/// is read as expired, never written so.
/// </summary>
public enum SuggestionState
{
    Open,
    Acted,
    Ignored,
}

/// <summary>What happened to one text handed to loom.</summary>
/// <param name="Excerpt">The excerpt that holds the text.</param>
/// <param name="Status">The excerpt's status after this command.</param>
/// <param name="Candidate">The candidate plan, when the analysis produced one.</param>
/// <param name="Suggestions">How many suggestions the analysis recorded: one the same source already made is not counted again.</param>
/// <param name="AlreadySeen">True when the same content from the same source was already handed to loom; nothing new was analysed.</param>
public sealed record IntakeResult(
    ExcerptId Excerpt,
    ExcerptStatus Status,
    PlanId? Candidate,
    int Suggestions,
    bool AlreadySeen);
