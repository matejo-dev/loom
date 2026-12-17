using System.Globalization;

namespace Loom.Sources.Ado;

/// <summary>
/// How a pull request's threads and description are written in the text sent to the extraction.
/// </summary>
/// <remarks>
/// <para>
/// The description, when it is sent, comes first: the line <c>Description of the pull request:</c>, then the text.
/// Then each thread; blocks are separated by a blank line (<see cref="BlockSeparator"/>).
/// </para>
/// <para>
/// A thread starts with a header line: <c>Thread on &lt;file&gt;, line &lt;n&gt;</c>, or <c>lines &lt;a&gt;-&lt;b&gt;</c>
/// for a range, or <c>Thread on the pull request</c> when the thread has no file; then <c> (status: &lt;label&gt;)</c>
/// with the label ADO shows (<see cref="StatusLabel"/>), nothing when the thread has no status. Then one line per comment,
/// <c>[yyyy-MM-dd HH:mm zzz] &lt;author&gt;: &lt;text&gt;</c>, at the comment's time in the user's zone, so that a
/// relative date such as "Friday" resolves against the comment that says it. For example:
/// </para>
/// <code>
/// Thread on /src/Ledger/LedgerMigration.cs, line 42 (status: Resolved)
/// [2026-11-04 09:05 +01:00] Luca Moretti: Rename tmp to subtotal.
/// [2026-11-04 09:20 +01:00] Dario Conti: Done.
/// </code>
/// <para>
/// The PR feed and the evaluation (<c>Loom.Eval</c>) both write through this class, so that the extraction is measured on
/// the text the feed sends.
/// </para>
/// </remarks>
public static class PrThreadTranscript
{
    /// <summary>What separates the description and the threads.</summary>
    public const string BlockSeparator = "\n\n";

    /// <summary>
    /// The label ADO shows for a thread status as its API writes it: <c>active</c> Active, <c>fixed</c> Resolved,
    /// <c>wontFix</c> Won't fix, <c>closed</c> Closed, <c>byDesign</c> By design, <c>pending</c> Pending; any other value
    /// as written.
    /// </summary>
    public static string StatusLabel(string status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.ToUpperInvariant() switch
        {
            "ACTIVE" => "Active",
            "FIXED" => "Resolved",
            "WONTFIX" => "Won't fix",
            "CLOSED" => "Closed",
            "BYDESIGN" => "By design",
            "PENDING" => "Pending",
            _ => status,
        };
    }

    /// <summary>One thread: its header, then its comments in the order given.</summary>
    public static string Thread(PrTranscriptThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var text = new System.Text.StringBuilder("Thread on ");
        if (thread.File is null)
        {
            text.Append("the pull request");
        }
        else
        {
            text.Append(thread.File);
            if (thread.Line is { } line)
            {
                text.Append(thread.EndLine is { } end && end != line
                    ? string.Create(CultureInfo.InvariantCulture, $", lines {line}-{end}")
                    : string.Create(CultureInfo.InvariantCulture, $", line {line}"));
            }
        }

        if (thread.Status is not null)
        {
            text.Append(" (status: ").Append(StatusLabel(thread.Status)).Append(')');
        }

        foreach (var comment in thread.Comments)
        {
            text.Append('\n')
                .Append('[').Append(comment.LocalTime.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)).Append("] ")
                .Append(comment.Author).Append(": ").Append(comment.Text);
        }

        return text.ToString();
    }

    /// <summary>The description block.</summary>
    public static string Description(string description) => "Description of the pull request:\n" + description;

    /// <summary>Blocks already written by <see cref="Description"/> and <see cref="Thread"/>, as one text.</summary>
    public static string Join(IEnumerable<string> blocks) => string.Join(BlockSeparator, blocks);
}

/// <summary>A thread as written into the text.</summary>
/// <param name="Status">The status as ADO's API writes it (<c>active</c>, <c>fixed</c>, ...), or null when it has none.</param>
/// <param name="File">The file the thread is on, or null for a thread on the whole pull request.</param>
/// <param name="Line">The first line it is on, or null.</param>
/// <param name="EndLine">The last line, when the thread covers a range.</param>
/// <param name="Comments">Its comments, as they are written.</param>
public sealed record PrTranscriptThread(string? Status, string? File, int? Line, int? EndLine, IReadOnlyList<PrTranscriptComment> Comments);

/// <summary>A comment as written into the text.</summary>
/// <param name="LocalTime">When it was published, as the user's wall clock shows it.</param>
/// <param name="Author">Its author's display name.</param>
/// <param name="Text">Its text, mentions already resolved.</param>
public sealed record PrTranscriptComment(DateTimeOffset LocalTime, string Author, string Text);
