using Loom.Core.Intake;

namespace Loom.Sources.Ado;

/// <summary>
/// How a work item's description and comments are written in the text sent to the extraction.
/// </summary>
/// <remarks>
/// <para>
/// The description, when it is sent, comes first: the line <c>Description of the work item:</c>, then the text. Then,
/// after a blank line, the comments, oldest first, one per line as a PR thread writes them:
/// <c>[yyyy-MM-dd HH:mm zzz] &lt;author&gt;: &lt;text&gt;</c>, at the comment's time in the user's zone, so that a
/// relative date such as "Friday" resolves against the comment that says it. For example:
/// </para>
/// <code>
/// Description of the work item:
/// Split the export job into a reader and a writer.
///
/// [2026-11-04 09:00 +01:00] Anna Ferri: The writer needs the new retry policy.
/// [2026-11-04 09:20 +01:00] Dario Conti: I will add it once PR 1301 is merged.
/// </code>
/// <para>
/// The text is already plain: the work item feed turns the HTML of a description or a comment into text and writes the
/// mentions with names before it writes them here. The feed and the evaluation (<c>Loom.Eval</c>) both write through
/// this class, so that the extraction is measured on the text the feed sends.
/// </para>
/// <para>
/// The format itself is <see cref="WorkItemTranscriptFormat"/> in the core, since the GitHub issue feed writes the
/// same kind of source; this class writes through it.
/// NOTE: kept as the Azure DevOps side's entry point so that its callers (the work item feed, <c>Loom.Eval</c> and the
/// transcript's contract tests) did not change; it can go once they write through the core's class.
/// </para>
/// </remarks>
public static class WorkItemTranscript
{
    /// <summary>What separates the description from the comments.</summary>
    public const string BlockSeparator = WorkItemTranscriptFormat.BlockSeparator;

    /// <summary>What separates two comment lines.</summary>
    public const char CommentSeparator = WorkItemTranscriptFormat.CommentSeparator;

    /// <summary>The description block.</summary>
    public static string Description(string description) => WorkItemTranscriptFormat.Description(description);

    /// <summary>One comment, on one line (its own line breaks kept).</summary>
    public static string Comment(WorkItemTranscriptComment comment)
    {
        ArgumentNullException.ThrowIfNull(comment);
        return WorkItemTranscriptFormat.Comment(comment.LocalTime, comment.Author, comment.Text);
    }

    /// <summary>
    /// The description block, when there is one, then the comment lines in the order given; either may be absent, not both.
    /// </summary>
    /// <param name="descriptionBlock">A block written by <see cref="Description"/>, or null when no description is sent.</param>
    /// <param name="commentLines">Lines written by <see cref="Comment"/>, oldest first.</param>
    public static string Join(string? descriptionBlock, IEnumerable<string> commentLines) =>
        WorkItemTranscriptFormat.Join(descriptionBlock, commentLines);

    /// <summary>A whole text: the description, when given, then the comments in the order given.</summary>
    public static string Text(string? description, IEnumerable<WorkItemTranscriptComment> comments)
    {
        ArgumentNullException.ThrowIfNull(comments);
        return Join(description is null ? null : Description(description), comments.Select(Comment));
    }
}

/// <summary>A work item's comment as written into the text.</summary>
/// <param name="LocalTime">When it was written, as the user's wall clock shows it.</param>
/// <param name="Author">Its author's display name.</param>
/// <param name="Text">Its text, plain, mentions already written with names.</param>
public sealed record WorkItemTranscriptComment(DateTimeOffset LocalTime, string Author, string Text);
