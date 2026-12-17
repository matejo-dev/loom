using Loom.Core.Intake;

namespace Loom.Sources.ClaudeCode;

/// <summary>
/// How the turns of a Claude Code session are written in the text sent to the extraction: one turn per
/// message, <c>[yyyy-MM-dd HH:mm zzz] USER: text</c> or <c>CLAUDE:</c>, turns separated by a blank line, so that a
/// relative date such as "Friday" resolves against the time of the turn that says it.
/// </summary>
/// <remarks>
/// NOTE: this wrapper can go once its callers use the core's <see cref="SessionTranscriptFormat"/> directly.
/// </remarks>
public static class SessionTranscript
{
    /// <summary>What separates two turns.</summary>
    public const string TurnSeparator = SessionTranscriptFormat.TurnSeparator;

    /// <summary>One turn.</summary>
    /// <param name="localTime">When the message was written, as the user's wall clock shows it.</param>
    /// <param name="speaker">Who wrote it.</param>
    /// <param name="text">The message.</param>
    public static string Turn(DateTimeOffset localTime, SessionSpeaker speaker, string text) =>
        SessionTranscriptFormat.Turn(localTime, speaker, text);

    /// <summary>Turns already written by <see cref="Turn"/>, as one text.</summary>
    public static string Join(IEnumerable<string> turns) => SessionTranscriptFormat.Join(turns);
}
