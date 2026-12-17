using Loom.Core.MeetingMemory;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The in-repo transcript reader. WebVTT with voice tags as
/// Teams gives it (<c>&lt;v Surname, Name&gt;</c>), and plain lines in three forms: bare <c>Name: text</c>;
/// <c>[mm:ss] Name: text</c> or <c>[h:mm:ss] Name: text</c>; and the timed form under a header block, as a
/// pasted transcript has it. Consecutive cues or lines of one speaker
/// are one passage; a speaker written "Family, Given" is rewritten "Given Family"; a passage carries the offset of its first
/// cue or timed line, a bare line none; lines before the first utterance are a header and are skipped, since the subject and
/// the start come from the command, never from the text.
/// </summary>
public sealed class TranscriptPassagesTests
{
    // As Teams writes it: a header, a cue id before each timing line, the voice tag closed or not, a cue on two lines.
    private const string Teams = """
        WEBVTT

        0f3c2a1e-5b7d-4c11-9a0e-6d2f8b1c4e01/12-0
        00:00:03.120 --> 00:00:05.480
        <v Rossi, Elena>Good morning, let's start with the export.</v>

        0f3c2a1e-5b7d-4c11-9a0e-6d2f8b1c4e01/13-0
        00:00:05.480 --> 00:00:09.000
        <v Rossi, Elena>We keep the retention at ninety days.</v>

        0f3c2a1e-5b7d-4c11-9a0e-6d2f8b1c4e01/14-0
        00:00:09.200 --> 00:00:14.900
        <v Conti, Dario>Fine. I will write the ADR
        by Friday.</v>

        0f3c2a1e-5b7d-4c11-9a0e-6d2f8b1c4e01/15-0
        00:00:15.000 --> 00:00:17.000
        <v Rossi, Elena>Thanks.

        0f3c2a1e-5b7d-4c11-9a0e-6d2f8b1c4e01/16-0
        01:02:03.500 --> 01:02:05.000
        <v Sara Galli>One more thing from me.</v>
        """;

    [Fact]
    public void Consecutive_cues_of_one_speaker_are_one_passage_with_the_offset_of_its_first_cue_and_the_speaker_given_name_first()
    {
        var passages = TranscriptPassages.Read(Teams);

        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", new TimeSpan(0, 0, 0, 3, 120), "Good morning, let's start with the export. We keep the retention at ninety days."),
                new Passage(2, "Dario Conti", new TimeSpan(0, 0, 0, 9, 200), "Fine. I will write the ADR by Friday."),
                new Passage(3, "Elena Rossi", new TimeSpan(0, 0, 0, 15, 0), "Thanks."),
                new Passage(4, "Sara Galli", new TimeSpan(0, 1, 2, 3, 500), "One more thing from me."),
            ],
            passages);
    }

    [Fact]
    public void A_speaker_not_written_family_comma_given_is_kept_as_written()
    {
        const string text = """
            WEBVTT

            00:00:01.000 --> 00:00:04.000
            <v Elena Rossi (Northwind)>We can push to a queue.</v>

            00:00:05.000 --> 00:00:06.000
            <v Dario Conti>Queue works for us.</v>
            """;

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(["Elena Rossi (Northwind)", "Dario Conti"], passages.Select(p => p.Speaker));
    }

    [Fact]
    public void A_timing_without_hours_is_read_as_minutes_and_seconds()
    {
        const string text = """
            WEBVTT

            02:05.250 --> 02:07.000
            <v Galli, Sara>Agreed.</v>
            """;

        var passage = Assert.Single(TranscriptPassages.Read(text));

        Assert.Equal(new Passage(1, "Sara Galli", new TimeSpan(0, 0, 2, 5, 250), "Agreed."), passage);
    }

    [Fact]
    public void Windows_line_endings_read_as_the_same_passages()
    {
        var passages = TranscriptPassages.Read(Teams.ReplaceLineEndings("\r\n"));

        Assert.Equal(TranscriptPassages.Read(Teams.ReplaceLineEndings("\n")), passages);
        Assert.Equal(4, passages.Count);
    }

    [Fact]
    public void Plain_lines_give_passages_with_no_offset_consecutive_lines_of_one_speaker_merged_and_family_comma_given_rewritten()
    {
        const string text = """
            Elena Rossi: We keep the retention at ninety days.

            Dario Conti: Fine. I will write the ADR tomorrow.
            Dario Conti: And I send it to Sara.
            Galli, Sara: I will review it by Friday.
            Elena Rossi: Good.
            """;

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", null, "We keep the retention at ninety days."),
                new Passage(2, "Dario Conti", null, "Fine. I will write the ADR tomorrow. And I send it to Sara."),
                new Passage(3, "Sara Galli", null, "I will review it by Friday."),
                new Passage(4, "Elena Rossi", null, "Good."),
            ],
            passages);
    }

    [Fact]
    public void Timed_plain_lines_give_each_passage_the_offset_of_its_first_line_in_minutes_or_hours()
    {
        const string text = """
            [00:04] Elena Rossi: We keep the retention at ninety days.
            [00:11] Elena Rossi: That is decided.
            [00:16] Conti, Dario: I will write the ADR tomorrow.
            [59:58] Sara Galli: Last thing before we close.
            [1:00:03] Sara Galli: The review is on Friday.
            [1:02:15] Dario Conti: Thanks.
            """;

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(4), "We keep the retention at ninety days. That is decided."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(16), "I will write the ADR tomorrow."),
                new Passage(3, "Sara Galli", new TimeSpan(0, 59, 58), "Last thing before we close. The review is on Friday."),
                new Passage(4, "Dario Conti", new TimeSpan(1, 2, 15), "Thanks."),
            ],
            passages);
    }

    // The shape of the texts the user pasted (from the real store, shape only; invented
    // names and words): a title line, the subject, the date with the time range, the people invited, a blank line, then the
    // timed lines. The header is skipped, never read for a title or a date, even its line with a colon.
    [Fact]
    public void A_header_block_before_the_first_timed_line_is_skipped()
    {
        const string text = """
            Meeting transcript
            Export sync
            Tuesday 3 November 2026, 14:00 - 15:00
            Invited: Dario Conti, Elena Rossi, Sara Galli

            [00:04] Elena Rossi: We keep the retention at ninety days.
            [00:16] Dario Conti: I will write the ADR tomorrow.
            [00:16] Dario Conti: And I send it to Sara.
            """;

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(4), "We keep the retention at ninety days."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(16), "I will write the ADR tomorrow. And I send it to Sara."),
            ],
            passages);
    }

    [Fact]
    public void A_header_block_before_the_first_bare_line_is_skipped()
    {
        const string text = """
            Meeting transcript
            Export sync
            Tuesday 3 November 2026, 14:00 - 15:00

            Elena Rossi: We keep the retention at ninety days.
            Dario Conti: I will write the ADR tomorrow.
            """;

        Assert.Equal(["Elena Rossi", "Dario Conti"], TranscriptPassages.Read(text).Select(p => p.Speaker));
    }

    // Points the tests fix: a plain line with no "Name: " before its text continues the
    // passage before it, so that a line the paste wrapped is never lost; "10:30" and a link hold a colon but no ": ".
    [Fact]
    public void A_plain_line_with_no_speaker_continues_the_passage_before_it()
    {
        const string text = """
            Dario Conti: The plan for the release:
            10:30 freeze, then the smoke tests
            on https://build.example.com/export.
            Elena Rossi: Fine.
            """;

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Dario Conti", null, "The plan for the release: 10:30 freeze, then the smoke tests on https://build.example.com/export."),
                new Passage(2, "Elena Rossi", null, "Fine."),
            ],
            passages);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\n  ")]
    [InlineData("WEBVTT\n\n")]
    public void A_text_with_no_turn_has_no_passage(string text)
    {
        Assert.Empty(TranscriptPassages.Read(text));
    }

    // ---- The Teams .docx shape ----

    // As Teams writes a transcript downloaded as a .docx, its paragraphs as lines: the meeting's title and date line, a blank line, then a speaker line
    // "Name   0:03" (the name, three spaces, the offset as m:ss, or h:mm:ss past the hour) before each turn's text.
    private const string TeamsDocx = """
        Export sync
        November 3, 2026, 2:00PM

        Rossi, Elena   0:03
        We keep the retention at ninety days, that is decided.
        Dario Conti   0:09
        Fine. I will write the ADR tomorrow.
        Dario Conti   0:15
        And I send it to Sara.
        Sara Galli   12:34
        I will review it by Friday.
        Elena Rossi   1:02:03
        Thanks, see you next week.
        """;

    [Fact]
    public void A_teams_docx_transcript_reads_a_passage_per_speaker_line_with_its_offset_the_header_skipped_and_turns_of_one_speaker_merged()
    {
        var passages = TranscriptPassages.Read(TeamsDocx);

        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention at ninety days, that is decided."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(9), "Fine. I will write the ADR tomorrow. And I send it to Sara."),
                new Passage(3, "Sara Galli", new TimeSpan(0, 12, 34), "I will review it by Friday."),
                new Passage(4, "Elena Rossi", new TimeSpan(1, 2, 3), "Thanks, see you next week."),
            ],
            passages);
    }

    // A whole line "<Name> started transcription" or "<Name> stopped
    // transcription" is no one's words and is dropped wherever it is, in the header, between two turns (a pause) or after the
    // last; a sentence that says it with more words or a full stop is a turn's text.
    [Fact]
    public void A_teams_transcriptions_start_and_stop_are_dropped_before_between_and_after_the_turns()
    {
        const string text = "Export sync\nNovember 3, 2026, 2:00PM\n1h 2m 30s\nRossi, Elena started transcription\n"
            + "Rossi, Elena   0:03\nWe keep the retention at ninety days.\nRossi, Elena stopped transcription\n"
            + "Dario Conti started transcription\nDario Conti   0:41\nBack again. I stopped transcription by mistake.\n"
            + "Dario Conti stopped transcription";

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention at ninety days."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(41), "Back again. I stopped transcription by mistake."),
            ],
            passages);
    }
    // The words before "started" or "stopped transcription"
    // are a name only when they are, as written, the name of one of the transcript's speaker lines. A line of a turn that
    // says it of someone else is the turn's text.
    [Fact]
    public void A_line_of_a_turn_saying_someone_stopped_transcription_stays_in_its_passage()
    {
        const string text = "Export sync\nNovember 3, 2026, 2:00PM\n"
            + "Dario Conti   0:03\nWe agreed to keep the chat open after Sarah stopped transcription\n"
            + "Elena Rossi   0:20\nFine.";

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Dario Conti", TimeSpan.FromSeconds(3), "We agreed to keep the chat open after Sarah stopped transcription"),
                new Passage(2, "Elena Rossi", TimeSpan.FromSeconds(20), "Fine."),
            ],
            passages);
    }

    // The accepted cost: after the first turn, the status line of someone who never speaks is
    // read as the text of the turn before it.
    [Fact]
    public void After_the_first_turn_a_status_line_whose_name_is_no_speakers_stays_as_the_turns_text()
    {
        const string text = "Export sync\nNovember 3, 2026, 2:00PM\n"
            + "Dario Conti   0:03\nWe keep the retention at ninety days.\nAnna Ferri stopped transcription\n"
            + "Elena Rossi   0:20\nFine.";

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Dario Conti", TimeSpan.FromSeconds(3), "We keep the retention at ninety days. Anna Ferri stopped transcription"),
                new Passage(2, "Elena Rossi", TimeSpan.FromSeconds(20), "Fine."),
            ],
            passages);
    }

    // Guard: before the first turn, in the header, where no one speaks, a line of that form is dropped
    // whatever its words.
    [Fact]
    public void Before_the_first_turn_a_status_line_is_dropped_whatever_its_words()
    {
        const string text = "Export sync\nNovember 3, 2026, 2:00PM\n1h 2m 30s\nThe facilities room started transcription\n"
            + "Dario Conti   0:03\nWe keep the retention at ninety days.";

        var passages = TranscriptPassages.Read(text);

        Assert.Equal([new Passage(1, "Dario Conti", TimeSpan.FromSeconds(3), "We keep the retention at ninety days.")], passages);
    }


    // A turn's text Word wrapped over several paragraphs, a blank paragraph between them, and a tab between the name and the
    // offset where Word writes one: the text joined by one space, the blank lines ignored.
    [Fact]
    public void A_teams_turn_on_several_lines_is_joined_and_a_tab_separates_the_name_from_the_offset_as_spaces_do()
    {
        const string text = "Export sync\nNovember 3, 2026, 2:00PM\n\nDario Conti\t0:03\nThe plan for the release:\n\n10:30 freeze, then the smoke tests.\nElena Rossi    0:20\nFine.";

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Dario Conti", TimeSpan.FromSeconds(3), "The plan for the release: 10:30 freeze, then the smoke tests."),
                new Passage(2, "Elena Rossi", TimeSpan.FromSeconds(20), "Fine."),
            ],
            passages);
    }

    // A speaker line is a whole line: a name, two spaces or more or a tab, and an offset. One space before a time is a line of
    // text (a time said in a sentence), and an offset is never read from the middle of a line.
    [Theory]
    [InlineData("Export sync\nMeet at 10:30\nWe freeze at   10:30 tomorrow")]
    [InlineData("Export sync\nDario Conti 0:03\nFine.")]
    public void A_line_with_a_time_that_is_not_a_whole_speaker_line_opens_no_teams_turn(string text)
    {
        Assert.Empty(TranscriptPassages.Read(text));
    }

    // Timed plain lines, as the user pastes them, keep their reading when a line of text happens to end with a time
    // after spaces: that line continues the passage before it.
    [Fact]
    public void Timed_plain_lines_are_read_as_before_when_a_line_ends_with_a_time_after_spaces()
    {
        const string text = "[00:03] Dario Conti: The freeze is at\nthe usual time   10:30\n[00:09] Elena Rossi: Fine.";

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Dario Conti", TimeSpan.FromSeconds(3), "The freeze is at the usual time   10:30"),
                new Passage(2, "Elena Rossi", TimeSpan.FromSeconds(9), "Fine."),
            ],
            passages);
    }

    // Fireflies writes each sentence "[mm:ss - mm:ss] Family, Given: text",
    // "[hh:mm:ss - hh:mm:ss]" past the hour. Each line is one turn whose offset is the line's start; the speaker is written
    // "Given Family" as for Teams; consecutive lines of one speaker are one passage, as for every other shape.
    [Fact]
    public void Fireflies_sentence_lines_give_passages_with_the_start_of_their_first_line_and_the_speaker_given_name_first()
    {
        const string text = """
            [00:04 - 00:08] Rossi, Elena: We keep the retention at ninety days.
            [00:09 - 00:11] Rossi, Elena: That is decided.
            [00:16 - 00:21] Conti, Dario: I will write the ADR tomorrow.
            [59:58 - 01:00:02] Galli, Sara: Last thing before we close.
            [01:00:03 - 01:00:07] Galli, Sara: The review is on Friday.
            [01:02:15 - 01:02:16] Conti, Dario: Thanks.
            """;

        var passages = TranscriptPassages.Read(text);

        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(4), "We keep the retention at ninety days. That is decided."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(16), "I will write the ADR tomorrow."),
                new Passage(3, "Sara Galli", new TimeSpan(0, 59, 58), "Last thing before we close. The review is on Friday."),
                new Passage(4, "Dario Conti", new TimeSpan(1, 2, 15), "Thanks."),
            ],
            passages);
    }

    // A sentence's text may itself hold ": " or a time; only the first ": " after the range ends the speaker.
    [Fact]
    public void A_fireflies_sentence_whose_text_holds_a_colon_keeps_it_in_the_text()
    {
        var passages = TranscriptPassages.Read("[00:03 - 00:09] Conti, Dario: The freeze is at 10:30: before the release.");

        Assert.Equal([new Passage(1, "Dario Conti", TimeSpan.FromSeconds(3), "The freeze is at 10:30: before the release.")], passages);
    }
}
