namespace Loom.Core.MeetingMemory;

/// <summary>
/// The source of a meeting's text: <c>meeting:&lt;id&gt;</c>, the key of the excerpt the extraction
/// reads and of the candidate made from it, through which meeting memory finds both again.
/// </summary>
public static class MeetingSource
{
    private const string Prefix = "meeting:";

    /// <summary>The source key of <paramref name="meeting"/>.</summary>
    public static SourceKey Of(MeetingId meeting) => new(Prefix + meeting);

    /// <summary>The meeting <paramref name="source"/> is the text of, or null for any other source.</summary>
    public static MeetingId? Meeting(SourceKey source) =>
        source.Value.StartsWith(Prefix, StringComparison.Ordinal) && Guid.TryParse(source.Value.AsSpan(Prefix.Length), out var id)
            ? new MeetingId(id)
            : null;
}
