using System.Globalization;
using System.Text.RegularExpressions;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// Transcript files as an adapter reads them: a <c>.vtt</c>,
/// <c>.docx</c> or <c>.pdf</c> read into its text, one line per cue line, paragraph or line of a page, with the title and the
/// creation time the document carries. The file itself is never kept: only its text goes on, through the readers of
/// <see cref="TranscriptPassages"/>, as a pasted transcript does.
/// </summary>
public interface ITranscriptFiles
{
    /// <summary>The local file at <paramref name="path"/>, as <c>add_transcript_file</c> gives it.</summary>
    Task<TranscriptFileRead> OpenAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// A file given whole, its name and its content, as the panel uploads it; the content is
    /// read, never written anywhere.
    /// </summary>
    Task<TranscriptFileRead> ReadAsync(string fileName, Stream content, CancellationToken cancellationToken);
}

/// <summary>What reading a transcript file gave: its text, or why it was refused.</summary>
/// <param name="File">The file's text and what the document says of itself; null when refused.</param>
/// <param name="Refusal">Why the file was not read, in the user's words; null when read.</param>
public sealed record TranscriptFileRead(TranscriptFileText? File, string? Refusal)
{
    /// <summary>The file read.</summary>
    public static TranscriptFileRead Of(TranscriptFileText file) => new(file, null);

    /// <summary>The file refused, with the reason: another extension, too large, unopenable, a PDF with no text layer.</summary>
    public static TranscriptFileRead Refused(string reason) => new(null, reason);
}

/// <summary>A transcript file read into text.</summary>
/// <param name="Name">The file's name, with its extension, without any folder.</param>
/// <param name="Text">Its text, one line per cue line, paragraph or line of a page, joined by LF.</param>
/// <param name="Title">The title the document carries (DOCX core properties, PDF information); null when it has none.</param>
/// <param name="Created">When the document says it was created (DOCX core properties, PDF information); null when it does not.</param>
public sealed record TranscriptFileText(string Name, string Text, string? Title, DateTimeOffset? Created);

/// <summary>
/// What loom proposes for a transcript file before the user confirms it: nothing of it
/// is stored until the user adds the file with the subject and start they confirmed or corrected.
/// </summary>
/// <param name="Subject">The title proposed: a Teams <c>.docx</c>'s header, else the document's title, else the file's name.</param>
/// <param name="Start">
/// The start proposed, in the user's zone: the date line of a Teams <c>.docx</c>'s header, else the document's creation time;
/// null when the file says neither.
/// </param>
/// <param name="End">The end proposed, in the user's zone: the start plus the duration a Teams <c>.docx</c>'s header gives under
/// its date line; null when the file says no duration or no start.</param>
/// <param name="Attendees">The speakers the file reads, in the order they first speak.</param>
/// <param name="Passages">How many passages the file reads into.</param>
public sealed record TranscriptFileProposal(string Subject, DateTimeOffset? Start, DateTimeOffset? End, IReadOnlyList<string> Attendees, int Passages);

/// <summary>
/// What a transcript file proposes, each field on its own: the
/// Teams header first, then the document's properties, then the file's name. Never stored: the user confirms or corrects it.
/// </summary>
internal static partial class TranscriptFileProposals
{
    // The date line Teams writes under a downloaded transcript's title, in its en-US form ("November 3, 2026, 2:00PM").
    // Another form proposes no start from the header.
    private static readonly string[] TeamsDateForms = ["MMMM d, yyyy, h:mmtt", "MMMM d, yyyy, h:mm tt"];

    public static TranscriptFileProposal Of(TranscriptFileText file, IReadOnlyList<Passage> passages, TimeZoneInfo zone)
    {
        var header = TranscriptPassages.TeamsHeader(file.Text) ?? [];
        var title = file.Title?.Trim();
        var subject = header.Count > 0 ? WithoutRecordingSuffix(header[0])
            : title is { Length: > 0 } ? title
            : Path.GetFileNameWithoutExtension(file.Name);
        var headerStart = header.Count > 1 ? TeamsDate(header[1], zone) : null;
        var start = headerStart ?? (file.Created is { } created ? TimeZoneInfo.ConvertTime(created, zone) : null);
        var end = headerStart is { } from && header.Count > 2 && TeamsDuration(header[2]) is { } duration ? from + duration : (DateTimeOffset?)null;
        return new TranscriptFileProposal(
            subject,
            start,
            end,
            [.. passages.Select(p => p.Speaker).Distinct(StringComparer.Ordinal)],
            passages.Count);
    }

    // The title Teams gives the download ends with the recording's name, "-yyyyMMdd_HHmmss-Meeting Recording":
    // dropped from the proposal when it is exactly that, the title kept as it is otherwise.
    private static string WithoutRecordingSuffix(string title) =>
        RecordingSuffix().Match(title) is { Success: true } suffix && suffix.Index > 0 ? title[..suffix.Index].TrimEnd() : title;

    // The duration under the date line, "1h 31m 14s" (as Teams writes it in a .docx): hours, minutes and seconds, each
    // optional, in that order, one space apart; null in any other form.
    private static TimeSpan? TeamsDuration(string line)
    {
        if (DurationLine().Match(line) is not { Success: true } read)
        {
            return null;
        }

        static int Part(Group group) => group.Success ? int.Parse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture) : 0;
        return new TimeSpan(Part(read.Groups["h"]), Part(read.Groups["m"]), Part(read.Groups["s"]));
    }

    [GeneratedRegex(@"-\d{8}_\d{6}-Meeting Recording$", RegexOptions.CultureInvariant)]
    private static partial Regex RecordingSuffix();

    [GeneratedRegex(@"^(?=\d)(?:(?<h>\d{1,3})h(?: |$))?(?:(?<m>\d{1,2})m(?: |$))?(?:(?<s>\d{1,2})s)?$", RegexOptions.CultureInvariant)]
    private static partial Regex DurationLine();

    // The header's date line on the user's wall clock, or null when it is in no form loom reads.
    private static DateTimeOffset? TeamsDate(string line, TimeZoneInfo zone) =>
        DateTime.TryParseExact(line, TeamsDateForms, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)
            ? new DateTimeOffset(wall, zone.GetUtcOffset(wall))
            : null;
}
