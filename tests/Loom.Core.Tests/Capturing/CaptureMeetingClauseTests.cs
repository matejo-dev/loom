using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Plans;
using static Loom.Core.Tests.Capturing.CaptureReadTests;

namespace Loom.Core.Tests.Capturing;

/// <summary>
/// The meeting clause of the capture reading: <c>dopo</c>/<c>after</c>/
/// <c>quando finisce</c>/<c>when … ends</c> + <c>riunione</c>/<c>call</c>/<c>meeting</c>/<c>sync</c> + <c>con</c>/<c>with</c> +
/// a person, in Italian and English, read by <see cref="Capture.Read"/> as a condition that names the person. Nothing is
/// guessed: a clause with anything more or less stays a plain condition with its text, as before. It is
/// Wednesday 25 November 2026, 10:00 in the zone of <see cref="CaptureReadTests"/>.
/// </summary>
public sealed class CaptureMeetingClauseTests
{
    private static readonly LoomSettings Settings = new("Dario Conti", Zone, new TimeOnly(9, 0));

    private static CaptureReading Read(string text) => Capture.Read(text, Local(2026, 11, 25, 10, 0), Settings);

    [Theory]
    [InlineData("Mandare il verbale dopo la riunione con Ele", "dopo la riunione con Ele", "Ele")]
    [InlineData("Mandare il verbale dopo la call con Ele", "dopo la call con Ele", "Ele")]
    [InlineData("Mandare il verbale dopo il meeting con Ele", "dopo il meeting con Ele", "Ele")]
    [InlineData("Mandare il verbale dopo il sync con Ele", "dopo il sync con Ele", "Ele")]
    [InlineData("Mandare il verbale dopo riunione con Ele", "dopo riunione con Ele", "Ele")]
    [InlineData("Mandare il verbale quando finisce la riunione con Ele", "quando finisce la riunione con Ele", "Ele")]
    [InlineData("Mandare il verbale quando finisce la call con Ele", "quando finisce la call con Ele", "Ele")]
    [InlineData("Dopo la call con Sara, manda il verbale", "Dopo la call con Sara", "Sara")]
    [InlineData("Chiedi ad Anna del budget dopo la riunione con Luca", "dopo la riunione con Luca", "Luca")]
    [InlineData("Send the minutes after the meeting with Ele", "after the meeting with Ele", "Ele")]
    [InlineData("Send the minutes after the call with Ele", "after the call with Ele", "Ele")]
    [InlineData("Send the minutes after my sync with Ele", "after my sync with Ele", "Ele")]
    [InlineData("Send the minutes when the meeting with Ele ends", "when the meeting with Ele ends", "Ele")]
    [InlineData("Send the minutes when the call with Ele ends.", "when the call with Ele ends", "Ele")]
    // The words are read ignoring case; the person is kept as typed.
    [InlineData("SEND THE MINUTES AFTER THE MEETING WITH ele", "AFTER THE MEETING WITH ele", "ele")]
    public void A_clause_that_waits_on_a_meeting_with_someone_is_a_condition_that_names_the_person(string text, string clause, string person)
    {
        var reading = Read(text);

        var read = Assert.Single(reading.Clauses);
        Assert.Equal(new CaptureClause(clause) { MeetingWith = person }, read);
        Assert.Null(read.Kind);
        Assert.Null(reading.At);
        Assert.False(reading.TimeNotUsed);
    }

    [Theory]
    // No person, or more than one word after con/with: nothing to look up.
    [InlineData("Mandare il verbale dopo la riunione", "dopo la riunione")]
    [InlineData("Mandare il verbale dopo la riunione con Ele e Sara", "dopo la riunione con Ele e Sara")]
    [InlineData("Send the minutes after the meeting with the client", "after the meeting with the client")]
    // A time inside the clause is part of its text, so the clause is more than a meeting with someone.
    [InlineData("Mandare il verbale dopo la riunione con Ele domani", "dopo la riunione con Ele domani")]
    // No meeting word.
    [InlineData("Mandare il verbale dopo pranzo con Ele", "dopo pranzo con Ele")]
    [InlineData("Ask Anna about the budget after the review with Luca", "after the review with Luca")]
    // Not one of the forms: the person before the meeting, or "is over" for "ends".
    [InlineData("Mandare il verbale quando Ele finisce la riunione", "quando Ele finisce la riunione")]
    [InlineData("Send the minutes when the meeting with Ele is over", "when the meeting with Ele is over")]
    public void Any_other_clause_stays_a_plain_condition_with_its_text_and_names_nobody(string text, string condition)
    {
        var reading = Read(text);

        var read = Assert.Single(reading.Clauses);
        Assert.Equal(new CaptureClause(condition), read);
        Assert.Null(read.MeetingWith);
    }

    [Fact]
    public void A_time_outside_a_meeting_clause_does_not_go_with_it_unless_a_quick_time_is_picked()
    {
        var reading = Read("Mandare il verbale dopo la riunione con Ele, domani alle 10");

        Assert.Equal([new CaptureClause("dopo la riunione con Ele") { MeetingWith = "Ele" }], reading.Clauses);
        Assert.Equal((null, true), (reading.At, reading.TimeNotUsed));
    }

    [Fact]
    public void A_watched_pr_and_a_meeting_clause_in_one_line_are_two_clauses_in_the_order_of_the_line()
    {
        var reading = Read("Aggiorna la wiki quando la PR 7101 è mergiata, dopo la call con Sara");

        Assert.Equal(
            [
                new CaptureClause("quando la PR 7101 è mergiata", ReferenceKind.PullRequest, "PR 7101"),
                new CaptureClause("dopo la call con Sara") { MeetingWith = "Sara" },
            ],
            reading.Clauses);
    }
}
