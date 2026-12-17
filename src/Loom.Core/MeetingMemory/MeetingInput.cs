using System.Globalization;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// The text the extraction reads for a meeting (<c>SourceKind.Transcript</c>): a
/// header with the subject, the date, the start time in the user's zone and the attendees by name, then one line per
/// passage, <c>Name: text</c>. Public so that the evaluation sends a transcript case exactly as the daemon does.
/// </summary>
public static class MeetingInput
{
    /// <summary>The header and the passages, joined by LF whatever the platform.</summary>
    /// <param name="subject">The meeting's subject.</param>
    /// <param name="start">When it started, already in the user's zone: its date and time are written as they are.</param>
    /// <param name="attendees">The attendees by name, as given; none leaves their line out.</param>
    /// <param name="passages">The meeting's passages, in order.</param>
    public static string Write(string subject, DateTimeOffset start, IReadOnlyList<string> attendees, IReadOnlyList<Passage> passages)
    {
        ArgumentNullException.ThrowIfNull(attendees);
        ArgumentNullException.ThrowIfNull(passages);
        var lines = new List<string>
        {
            $"Meeting: {subject}",
            string.Create(CultureInfo.InvariantCulture, $"Date: {start:yyyy-MM-dd} ({start.DayOfWeek})"),
            string.Create(CultureInfo.InvariantCulture, $"Start: {start:HH:mm}"),
        };
        if (attendees.Count > 0)
        {
            lines.Add($"Attendees: {string.Join(", ", attendees)}");
        }

        lines.Add(string.Empty);
        lines.AddRange(passages.Select(p => $"{p.Speaker}: {p.Text}"));
        return string.Join("\n", lines);
    }
}
