using System.Globalization;

namespace Loom.Core.Intake;

/// <summary>
/// How the description and the comments of a source of kind <see cref="SourceKind.WorkItem"/> are written in the text sent
/// to the extraction, whichever tracker they come from: an Azure DevOps work item and a GitHub issue are the same kind to the extraction, so their feeds write the
/// same text.
/// </summary>
/// <remarks>
/// The description, when it is sent, comes first: the line <c>Description of the work item:</c>, then the text. Then,
/// after a blank line, the comments, oldest first, one per line: <c>[yyyy-MM-dd HH:mm zzz] &lt;author&gt;: &lt;text&gt;</c>,
/// at the comment's time in the user's zone, so that a relative date resolves against the comment that says it.
/// The texts given are already plain; each feed decides how an author is named (a display name on Azure
/// DevOps, a login on GitHub).
/// </remarks>
public static class WorkItemTranscriptFormat
{
    /// <summary>What separates the description from the comments.</summary>
    public const string BlockSeparator = "\n\n";

    /// <summary>What separates two comment lines.</summary>
    public const char CommentSeparator = '\n';

    /// <summary>The description block.</summary>
    public static string Description(string description) => "Description of the work item:\n" + description;

    /// <summary>One comment, on one line (its own line breaks kept).</summary>
    /// <param name="localTime">When it was written, as the user's wall clock shows it.</param>
    /// <param name="author">Its author, as the feed names people.</param>
    /// <param name="text">Its plain text.</param>
    public static string Comment(DateTimeOffset localTime, string author, string text) =>
        "[" + localTime.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) + "] " + author + ": " + text;

    /// <summary>
    /// The description block, when there is one, then the comment lines in the order given; either may be absent, not both.
    /// </summary>
    /// <param name="descriptionBlock">A block written by <see cref="Description"/>, or null when no description is sent.</param>
    /// <param name="commentLines">Lines written by <see cref="Comment"/>, oldest first.</param>
    public static string Join(string? descriptionBlock, IEnumerable<string> commentLines)
    {
        ArgumentNullException.ThrowIfNull(commentLines);
        var comments = string.Join(CommentSeparator, commentLines);
        return descriptionBlock is null ? comments
            : comments.Length == 0 ? descriptionBlock
            : descriptionBlock + BlockSeparator + comments;
    }
}
