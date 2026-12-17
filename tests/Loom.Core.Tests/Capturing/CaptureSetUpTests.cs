using Loom.Core.Application;
using Loom.Core.Capturing;
using static Loom.Core.Tests.Capturing.CaptureReadTests;

namespace Loom.Core.Tests.Capturing;

/// <summary>
/// A line that asks to set up a meeting with someone, read by <see cref="Capture.Read"/>:
/// <c>mettere</c>/<c>fissare</c>/
/// <c>organizzare</c>/<c>prenotare</c>/<c>set up</c>/<c>schedule</c>/<c>book</c> + an article or none +
/// <c>riunione</c>/<c>call</c>/<c>meeting</c>/<c>sync</c> + <c>con</c>/<c>with</c> + a person. The reading gives the person, the
/// draft's subject (the line minus the set-up words and its day and time, else "Meeting with &lt;person&gt;"), and the day and
/// time the line gives, which are the meeting's: the line itself reminds as one with no date. It is Wednesday 25 November
/// 2026, 10:00 in the zone of <see cref="CaptureReadTests"/>.
/// </summary>
public sealed class CaptureSetUpTests
{
    private static readonly LoomSettings Settings = new("Dario Conti", Zone, new TimeOnly(9, 0));

    private static CaptureReading Read(string text, QuickTime? quick = null) => Capture.Read(text, Local(2026, 11, 25, 10, 0), Settings, quick);

    [Theory]
    [InlineData("Fissare una call con Sara sul budget giovedì", "Sara", "sul budget", "2026-11-26", null)]
    [InlineData("Fissare una call con Sara sul budget giovedì alle 10", "Sara", "sul budget", "2026-11-26", "10:00")]
    [InlineData("Organizzare la riunione con Luca", "Luca", "Meeting with Luca", null, null)]
    [InlineData("Mettere una riunione con Anna domani alle 15", "Anna", "Meeting with Anna", "2026-11-26", "15:00")]
    [InlineData("organizzare un meeting con Sara: retro dello sprint", "Sara", "retro dello sprint", null, null)]
    [InlineData("Domani fissare la call con Luca sul layout", "Luca", "sul layout", "2026-11-26", null)]
    [InlineData("Set up a meeting with Sara about the roadmap tomorrow at 10:30", "Sara", "about the roadmap", "2026-11-26", "10:30")]
    [InlineData("Schedule a call with Luca on Friday", "Luca", "Meeting with Luca", "2026-11-27", null)]
    [InlineData("set up the meeting with Anna.", "Anna", "Meeting with Anna", null, null)]
    // The words are read ignoring case; the person is kept as typed.
    [InlineData("SCHEDULE A MEETING WITH sara", "sara", "Meeting with sara", null, null)]
    // "sync" among the meetings, "prenotare" and "book" among the verbs.
    [InlineData("Fissare un sync con Sara", "Sara", "Meeting with Sara", null, null)]
    [InlineData("Prenotare una call con Luca venerdì", "Luca", "Meeting with Luca", "2026-11-27", null)]
    [InlineData("Book a call with Anna about the budget", "Anna", "about the budget", null, null)]
    [InlineData("book a sync with Sara tomorrow at 9", "Sara", "Meeting with Sara", "2026-11-26", "09:00")]
    public void A_line_that_sets_up_a_meeting_gives_the_person_the_subject_and_the_day_and_time_it_says(
        string text, string person, string subject, string? day, string? time)
    {
        var reading = Read(text);

        Assert.Equal(
            new MeetingSetUp(
                person,
                subject,
                day is null ? null : DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                time is null ? null : TimeOnly.ParseExact(time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture)),
            reading.SetUp);
        Assert.Equal(text.Trim(), reading.Text);
        Assert.Empty(reading.Clauses);
    }

    [Theory]
    [InlineData("Fissare il budget con Sara")]
    [InlineData("Chiamare Sara per fissare la call")]
    [InlineData("Mandare il verbale dopo la riunione con Sara")]
    [InlineData("Set up the build with Luca")]
    [InlineData("Schedule the meeting room")]
    [InlineData("Book the flight with Luca")]
    public void Any_other_line_sets_up_no_meeting(string text)
    {
        Assert.Null(Read(text).SetUp);
    }

    // The day and time a set-up line gives are the meeting's, for the draft only; the
    // line reminds as a line with no date (QuickAdd:NoDate), and says nothing of a time not used.
    [Fact]
    public void The_day_and_time_a_set_up_line_gives_are_the_meetings_and_the_line_itself_has_no_date()
    {
        var reading = Read("Fissare una call con Sara sul budget giovedì alle 10");

        Assert.Equal(new MeetingSetUp("Sara", "sul budget", new DateOnly(2026, 11, 26), new TimeOnly(10, 0)), reading.SetUp);
        Assert.Null(reading.At);
        Assert.False(reading.TimeNotUsed);
    }

    // A quick time is when the step reminds, not the meeting's slot: the draft keeps the line's day.
    [Fact]
    public void A_quick_time_picked_is_not_the_meetings_day()
    {
        var reading = Read("Organizzare la riunione con Sara giovedì", QuickTime.Monday);

        Assert.Equal(new MeetingSetUp("Sara", "Meeting with Sara", new DateOnly(2026, 11, 26), null), reading.SetUp);
        Assert.Equal(Local(2026, 11, 30, 9, 0), reading.At);
    }
}
