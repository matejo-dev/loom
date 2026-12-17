using System.Globalization;
using System.Text;

namespace Loom.Sources.GitHub;

/// <summary>
/// How a GitHub pull request's description, review threads, conversation and reviews are written in the text sent to
/// the extraction: the shape of the Azure DevOps transcript, with GitHub's parts.
/// </summary>
/// <remarks>
/// <para>
/// The description, when it is sent, comes first: the line <c>Description of the pull request:</c>, then the text. Then
/// each review thread, the conversation, each review; blocks are separated by a blank line (<see cref="BlockSeparator"/>).
/// </para>
/// <para>
/// A review thread starts with <c>Thread on &lt;path&gt;, line &lt;n&gt;</c>, <c>lines &lt;a&gt;-&lt;b&gt;</c> for a
/// range, or <c>Thread on &lt;path&gt;</c> when it is on the whole file. No status follows: GitHub's REST API does not say
/// whether a thread is resolved. The conversation starts with <c>Conversation on the pull request</c>; a review with
/// <c>Review by &lt;login&gt; (&lt;state&gt;)</c>. Then one line per comment, and the review's body as one,
/// <c>[yyyy-MM-dd HH:mm zzz] &lt;login&gt;: &lt;text&gt;</c>, at its time in the user's zone, so that a relative date
/// such as "Friday" resolves against the comment that says it. Logins and mentions are written as GitHub
/// gives them. For example:
/// </para>
/// <code>
/// Thread on src/Ledger/LedgerMigration.cs, line 42
/// [2026-11-04 09:05 +01:00] luca-moretti: Rename tmp to subtotal.
/// [2026-11-04 09:20 +01:00] dario-conti: Done.
///
/// Review by luca-moretti (changes requested)
/// [2026-11-04 09:15 +01:00] luca-moretti: Two remarks before this can go in.
/// </code>
/// </remarks>
public static class GitHubPrTranscript
{
    /// <summary>What separates the blocks: the description, each thread, the conversation, each review.</summary>
    public const string BlockSeparator = "\n\n";

    /// <summary>
    /// The label of a review state as GitHub's API writes it: <c>APPROVED</c> approved, <c>CHANGES_REQUESTED</c> changes
    /// requested, <c>COMMENTED</c> commented, <c>DISMISSED</c> dismissed; any other value as written.
    /// </summary>
    public static string ReviewStateLabel(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state switch
        {
            "APPROVED" => "approved",
            "CHANGES_REQUESTED" => "changes requested",
            "COMMENTED" => "commented",
            "DISMISSED" => "dismissed",
            _ => state,
        };
    }

    /// <summary>One review thread: its header, then its comments in the order given.</summary>
    public static string Thread(GitHubTranscriptThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var text = new StringBuilder("Thread on ").Append(thread.Path);
        if (thread.Line is { } line)
        {
            text.Append(thread.StartLine is { } start && start != line
                ? string.Create(CultureInfo.InvariantCulture, $", lines {start}-{line}")
                : string.Create(CultureInfo.InvariantCulture, $", line {line}"));
        }

        return Lines(text, thread.Comments);
    }

    /// <summary>The conversation block: its header, then its comments in the order given.</summary>
    public static string Conversation(IReadOnlyList<GitHubTranscriptComment> comments)
    {
        ArgumentNullException.ThrowIfNull(comments);
        return Lines(new StringBuilder("Conversation on the pull request"), comments);
    }

    /// <summary>One review: its header, then its body as a timed line.</summary>
    public static string Review(GitHubTranscriptReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var text = new StringBuilder("Review by ").Append(review.Login).Append(" (").Append(ReviewStateLabel(review.State)).Append(')');
        return Lines(text, [new GitHubTranscriptComment(review.LocalTime, review.Login, review.Body)]);
    }

    /// <summary>The description block.</summary>
    public static string Description(string description) => "Description of the pull request:\n" + description;

    /// <summary>Blocks already written by this class, as one text.</summary>
    public static string Join(IEnumerable<string> blocks) => string.Join(BlockSeparator, blocks);

    private static string Lines(StringBuilder text, IEnumerable<GitHubTranscriptComment> comments)
    {
        foreach (var comment in comments)
        {
            text.Append('\n')
                .Append('[').Append(comment.LocalTime.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)).Append("] ")
                .Append(comment.Login).Append(": ").Append(comment.Text);
        }

        return text.ToString();
    }
}

/// <summary>A review thread as written into the text.</summary>
/// <param name="Path">The file it is on.</param>
/// <param name="Line">The line it is on (the last one of a range), or null when it is on the file.</param>
/// <param name="StartLine">The first line of a range, or null.</param>
/// <param name="Comments">Its comments, as they are written.</param>
public sealed record GitHubTranscriptThread(string Path, int? Line, int? StartLine, IReadOnlyList<GitHubTranscriptComment> Comments);

/// <summary>A comment as written into the text.</summary>
/// <param name="LocalTime">When it was written, as the user's wall clock shows it.</param>
/// <param name="Login">Its author's login, as GitHub gives it.</param>
/// <param name="Text">Its text, as GitHub gives it.</param>
public sealed record GitHubTranscriptComment(DateTimeOffset LocalTime, string Login, string Text);

/// <summary>A review as written into the text.</summary>
/// <param name="LocalTime">When it was submitted, as the user's wall clock shows it.</param>
/// <param name="Login">Its author's login.</param>
/// <param name="State">Its state as GitHub's API writes it (<c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, ...).</param>
/// <param name="Body">Its summary.</param>
public sealed record GitHubTranscriptReview(DateTimeOffset LocalTime, string Login, string State, string Body);
