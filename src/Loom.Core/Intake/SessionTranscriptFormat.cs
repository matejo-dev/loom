using System.Globalization;

namespace Loom.Core.Intake;

/// <summary>
/// How the turns of a session, a Claude Code one or a Codex one, are written in the text sent to the
/// extraction: one turn per message, <c>[yyyy-MM-dd HH:mm zzz] USER: text</c>, <c>CLAUDE:</c>
/// or <c>CODEX:</c>, turns separated by a blank line, so that a relative date such as "Friday" resolves against the time of
/// the turn that says it.
/// </summary>
/// <remarks>
/// Both session feeds and the evaluation (<c>Loom.Eval</c>) write turns through this class, so that the extraction is
/// measured on the text the feeds send.
/// </remarks>
public static class SessionTranscriptFormat
{
    /// <summary>What separates two turns.</summary>
    public const string TurnSeparator = "\n\n";

    /// <summary>One turn.</summary>
    /// <param name="localTime">When the message was written, as the user's wall clock shows it.</param>
    /// <param name="speaker">Who wrote it.</param>
    /// <param name="text">The message.</param>
    public static string Turn(DateTimeOffset localTime, SessionSpeaker speaker, string text) =>
        "[" + localTime.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) + "] "
        + (speaker switch
        {
            SessionSpeaker.User => "USER",
            SessionSpeaker.Codex => "CODEX",
            _ => "CLAUDE",
        }) + ": " + text;

    /// <summary>Turns already written by <see cref="Turn"/>, as one text.</summary>
    public static string Join(IEnumerable<string> turns) => string.Join(TurnSeparator, turns);
}

/// <summary>Who wrote a turn of a session.</summary>
public enum SessionSpeaker
{
    /// <summary>The user, typing.</summary>
    User,

    /// <summary>Claude, in a text reply of a Claude Code session.</summary>
    Claude,

    /// <summary>Codex, in a reply of a Codex session.</summary>
    Codex,
}
