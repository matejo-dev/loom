using Loom.Core.Intake;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// The turns of a session as the text sent to the extraction writes them: the core's one format for both session feeds and the evaluation.
/// </summary>
public sealed class SessionTranscriptFormatTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 4, 9, 5, 0, TimeSpan.FromHours(1));

    [Theory]
    [InlineData(SessionSpeaker.User, "[2026-11-04 09:05 +01:00] USER: I will write the ADR by Friday.")]
    [InlineData(SessionSpeaker.Claude, "[2026-11-04 09:05 +01:00] CLAUDE: I will write the ADR by Friday.")]
    [InlineData(SessionSpeaker.Codex, "[2026-11-04 09:05 +01:00] CODEX: I will write the ADR by Friday.")]
    public void A_turn_is_written_at_its_time_with_its_speaker(SessionSpeaker speaker, string turn) =>
        Assert.Equal(turn, SessionTranscriptFormat.Turn(At, speaker, "I will write the ADR by Friday."));

    [Fact]
    public void Turns_are_separated_by_a_blank_line() =>
        Assert.Equal(
            "[2026-11-04 09:05 +01:00] USER: I will write the ADR.\n\n[2026-11-04 09:05 +01:00] CODEX: Noted.",
            SessionTranscriptFormat.Join([
                SessionTranscriptFormat.Turn(At, SessionSpeaker.User, "I will write the ADR."),
                SessionTranscriptFormat.Turn(At, SessionSpeaker.Codex, "Noted."),
            ]));
}
