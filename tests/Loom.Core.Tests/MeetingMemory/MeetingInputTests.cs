using Loom.Core.MeetingMemory;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The text the extraction reads for a meeting: a header with the subject, the
/// date, the start time in the user's zone and the attendees by name, then one line per passage, <c>Name: text</c>, joined
/// by LF whatever the platform.
/// </summary>
public sealed class MeetingInputTests
{
    private static readonly IReadOnlyList<Passage> Passages =
    [
        new(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention at ninety days."),
        new(2, "Dario Conti", TimeSpan.FromSeconds(9), "Fine. I will write the ADR tomorrow."),
        new(3, "Sara Galli", null, "I will review it by Friday."),
    ];

    private static readonly DateTimeOffset TuesdayTwo = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));

    [Fact]
    public void The_header_names_the_subject_the_date_the_start_and_the_attendees_then_one_line_per_passage()
    {
        var text = MeetingInput.Write("Export sync", TuesdayTwo, ["Dario Conti", "Elena Rossi", "Sara Galli"], Passages);

        Assert.Equal(
            "Meeting: Export sync\n"
            + "Date: 2026-11-03 (Tuesday)\n"
            + "Start: 14:00\n"
            + "Attendees: Dario Conti, Elena Rossi, Sara Galli\n"
            + "\n"
            + "Elena Rossi: We keep the retention at ninety days.\n"
            + "Dario Conti: Fine. I will write the ADR tomorrow.\n"
            + "Sara Galli: I will review it by Friday.",
            text);
    }

    [Fact]
    public void With_no_attendees_given_their_line_is_left_out()
    {
        var text = MeetingInput.Write("Export sync", TuesdayTwo, [], Passages.Take(1).ToList());

        Assert.Equal(
            "Meeting: Export sync\nDate: 2026-11-03 (Tuesday)\nStart: 14:00\n\nElena Rossi: We keep the retention at ninety days.",
            text);
    }

    [Fact]
    public void The_date_and_the_start_are_those_of_the_offset_given_never_converted()
    {
        var lateInTheUsersZone = new DateTimeOffset(2026, 11, 3, 23, 30, 0, TimeSpan.FromHours(1));

        var text = MeetingInput.Write("Late call", lateInTheUsersZone, [], Passages.Take(1).ToList());

        Assert.StartsWith("Meeting: Late call\nDate: 2026-11-03 (Tuesday)\nStart: 23:30\n", text, StringComparison.Ordinal);
    }
}
