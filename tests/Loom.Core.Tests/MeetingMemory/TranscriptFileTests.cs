using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// A transcript file given to loom through the application layer, over
/// the real store on a temporary file, the extraction stubbed at the level of its meaning and the file reader faked (the
/// readers of real files are the adapter's contract tests). A file read into its text is given exactly as a pasted transcript
/// is: meeting memory, the extraction, the same refusals, <c>event</c> linking a missing transcript, the
/// meeting's origin <c>file</c>. Its subject and start are always the caller's, never the file's; the panel's preview proposes
/// them from the file and keeps nothing. A file the reader refuses, or whose text holds no speaker turn, is refused with the
/// reason and nothing is kept. The user's zone is +01:00; the clock is Wednesday 4 November 2026, 10:30 there.
/// </summary>
public sealed class TranscriptFileTests : IDisposable
{
    private const string Subject = "Export sync";

    // In the user's zone (+01:00): Tuesday, the day before the harness's clock.
    private static readonly DateTimeOffset Start = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset End = new(2026, 11, 3, 15, 0, 0, TimeSpan.FromHours(1));
    private static readonly string[] Attendees = ["Dario Conti", "Elena Rossi", "Sara Galli"];

    // The transcript as Teams downloads it as a .docx, read into lines: a header with the title and the date line, then a
    // speaker line before each turn.
    private static readonly string Teams = string.Join('\n', TestTranscriptFiles.TeamsLines);

    // Timed plain lines, as a .pdf or a .docx written by hand holds them: no header.
    private const string Plain = """
        [00:03] Elena Rossi: We keep the retention at ninety days, that is decided.
        [00:09] Dario Conti: Fine. I will write the ADR tomorrow.
        [00:15] Dario Conti: And I send it to Sara.
        [1:02:03] Sara Galli: I will review it by Friday.
        """;

    // Meeting minutes: a text, but no speaker turn.
    private const string Minutes = """
        Minutes of the export sync
        Retention stays at ninety days.
        Next meeting on Friday.
        """;

    private static readonly string FilePath = Path.Combine(Path.GetTempPath(), "loom-transcript-files", "export-sync.docx");

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static ExtractionResult Answer(
        IReadOnlyList<ExtractedStep>? steps = null,
        IReadOnlyList<ExtractedDecision>? decisions = null,
        IReadOnlyList<CommitmentByOther>? others = null) =>
        Extracted.With(steps: steps, commitmentsByOthers: others) with { Decisions = decisions ?? [] };

    private Task<TranscriptIntake> AddFileAsync(string subject = Subject, DateTimeOffset? start = null, string path = "") =>
        _h.App.AddTranscriptFileAsync(path.Length > 0 ? path : FilePath, subject, start ?? Start, End, Attendees, null, Ct);

    private async Task AssertNothingKeptOrSentAsync()
    {
        Assert.Empty((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        Assert.Empty(_h.Extraction.Requests);
    }

    // ---- add_transcript_file ----

    [Fact]
    public async Task A_teams_docx_is_read_into_passages_and_given_as_a_pasted_transcript_is_with_origin_file()
    {
        _h.Files.Holding(FilePath, Teams);
        _h.Extraction.Yields(Answer());

        var intake = await AddFileAsync();

        Assert.Equal([FilePath], _h.Files.Reads);
        var request = Assert.Single(_h.Extraction.Requests);
        Assert.Equal((SourceKind.Transcript, End), (request.SourceKind, request.Timestamp));
        Assert.Equal(
            "Meeting: Export sync\nDate: 2026-11-03 (Tuesday)\nStart: 14:00\nAttendees: Dario Conti, Elena Rossi, Sara Galli\n\n"
            + "Elena Rossi: We keep the retention at ninety days, that is decided.\n"
            + "Dario Conti: Fine. I will write the ADR tomorrow. And I send it to Sara.\n"
            + "Sara Galli: I will review it by Friday.",
            request.Text);
        Assert.Equal((3, ExcerptStatus.Analysed), (intake.Passages, intake.Status));
        var meeting = Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal(new MeetingSummary(intake.Meeting, Subject, Start, End, Attendees, MeetingOrigin.File, 3, 0), meeting);
        var detail = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        // Two assertions, since a tuple compares the attendee lists by reference.
        Assert.Equal(Attendees, detail.Meeting.Attendees);
        Assert.Null(detail.Meeting.EventId);
    }

    // Whatever title and date the file carries (its header, its document properties), the meeting is the one the
    // caller names, and the extraction's dates are read from the caller's times.
    [Fact]
    public async Task The_subject_and_start_are_the_callers_never_the_title_or_date_the_file_carries()
    {
        _h.Files.Holding(FilePath, Teams, title: "Weekly notes", created: new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero));
        _h.Extraction.Yields(Answer());
        var given = Start.AddDays(-7);

        var intake = await _h.App.AddTranscriptFileAsync(FilePath, "Retention follow-up", given, null, null, null, Ct);

        var meeting = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct)).Meeting;
        Assert.Equal(("Retention follow-up", given, (DateTimeOffset?)null), (meeting.Subject, meeting.Start, meeting.End));
        Assert.Empty(meeting.Attendees);
        var request = Assert.Single(_h.Extraction.Requests);
        Assert.StartsWith("Meeting: Retention follow-up\nDate: 2026-10-27 (Tuesday)\nStart: 14:00\n\nElena Rossi: ", request.Text, StringComparison.Ordinal);
        Assert.Equal(given, request.Timestamp);
    }

    [Fact]
    public async Task The_users_steps_become_one_candidate_of_the_meeting_and_its_decisions_are_kept_as_for_a_pasted_transcript()
    {
        var sara = new CommitmentByOther("Sara Galli", "Review the ADR by Friday");
        _h.Files.Holding(FilePath, Plain);
        _h.Extraction.Yields(Answer(
            steps: [Extracted.Manual("Write the ADR"), Extracted.AfterPrevious("Send the ADR to Sara", ExtractedAction.SendMessage)],
            decisions: [new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days"), new ExtractedDecision("Invented", "nobody said this")],
            others: [sara]));

        var intake = await AddFileAsync();

        Assert.Equal((1, 1), (intake.Decisions, intake.DecisionsDropped));
        var card = Assert.Single((await _h.App.GetPanelAsync(Ct)).Candidates);
        Assert.Equal((intake.Candidate, "meeting \"Export sync\", Tue 3 Nov, 14:00"), (card.Id, card.SourceLine));
        var detail = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        Assert.Equal([("Retention stays at 90 days", "We keep the retention at ninety days", 1)], detail.Decisions.Select(d => (d.Text, d.Quote, d.Passage)));
        Assert.Equal([sara], detail.CommitmentsByOthers);
        Assert.Equal(intake.Candidate, detail.Plan);
    }

    [Fact]
    public async Task A_file_the_reader_refuses_is_refused_with_the_readers_reason_and_nothing_is_kept_or_sent()
    {
        const string reason = "The file export-sync.docx is larger than 10 MB, the most loom reads.";
        _h.Files.Refusing(FilePath, reason);

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => AddFileAsync());

        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        await AssertNothingKeptOrSentAsync();
    }

    // Meeting memory stays made of turns with a speaker; minutes
    // go through add_source_text.
    [Fact]
    public async Task A_file_whose_text_holds_no_speaker_turn_is_refused_as_no_speaker_turns_found_and_nothing_is_kept_or_sent()
    {
        _h.Files.Holding(FilePath, Minutes);

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => AddFileAsync());

        Assert.Contains("no speaker turns found", refused.Message, StringComparison.Ordinal);
        Assert.Contains("export-sync.docx", refused.Message, StringComparison.Ordinal);
        await AssertNothingKeptOrSentAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_subject_is_refused_and_nothing_is_kept_or_sent(string subject)
    {
        _h.Files.Holding(FilePath, Teams);

        await Assert.ThrowsAsync<LoomCommandException>(() => AddFileAsync(subject: subject));

        await AssertNothingKeptOrSentAsync();
    }

    // The same meeting: a file of a meeting loom holds, pasted or given as a file before, is refused with the
    // held meeting's id, and nothing is added.
    [Fact]
    public async Task A_file_of_a_meeting_loom_already_holds_is_refused_with_its_id_and_nothing_is_added()
    {
        _h.Files.Holding(FilePath, Teams);
        _h.Extraction.AlwaysYields(Answer(steps: [Extracted.Manual("Write the ADR")]));
        var pasted = await _h.App.AddTranscriptAsync(Plain, Subject, Start, End, null, Ct);

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => AddFileAsync(subject: " export SYNC", start: Start.ToUniversalTime()));

        Assert.Contains(pasted.Meeting.ToString(), refused.Message, StringComparison.Ordinal);
        Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Single(_h.Extraction.Requests);
        Assert.Single(await _h.App.ListCandidatesAsync(Ct));
    }

    // The panel's upload: the file's name and content, read by the same reader and given the same way as a path.
    [Fact]
    public async Task A_file_given_whole_by_its_name_and_content_is_given_as_one_given_by_its_path()
    {
        _h.Files.Holding("export-sync.docx", Teams);
        _h.Extraction.Yields(Answer());
        using var content = new MemoryStream([1, 2, 3]);

        var intake = await _h.App.AddTranscriptFileAsync("export-sync.docx", content, Subject, Start, End, Attendees, null, Ct);

        Assert.Equal(["export-sync.docx"], _h.Files.Reads);
        Assert.Equal(3, intake.Passages);
        var meeting = Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal((intake.Meeting, MeetingOrigin.File), (meeting.Id, meeting.Origin));
        Assert.Single(_h.Extraction.Requests);
    }

    // ---- "Give a file" on a missing transcript ----

    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly CalendarEvent Export =
        FakeCalendar.Meeting("evt-export", "Export sync", Today.AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);

    // A harness with today's calendar and no Teams transcript: the export sync, 10:00 to 11:00 UTC, is missing from 12:00.
    private static async Task<CoreHarness> MissingAsync()
    {
        var h = new CoreHarness(calendar: new FakeCalendar().Holding(Export), transcripts: new FakeTranscripts());
        h.Extraction.AlwaysYields(Extracted.Nothing());
        await h.App.ReadCalendarAsync(Ct);
        await h.PollAtAsync(Today.AddHours(9).AddMinutes(30));
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await h.PollAtAsync(Today.AddHours(10).AddMinutes(minutes));
        }

        Assert.Equal(TranscriptWatchState.Missing, Assert.Single((await h.App.ListMeetingsAsync(Ct)).Watches).State);
        return h;
    }

    // A file answering a missing transcript ends its watch as pasted: the transcript was given by hand, whatever its form.
    [Fact]
    public async Task A_file_given_with_the_event_of_a_missing_transcript_links_the_meeting_to_the_event_and_the_watch_stops()
    {
        using var h = await MissingAsync();
        h.Files.Holding(FilePath, Teams);

        var intake = await h.App.AddTranscriptFileAsync(FilePath, "Export sync", Export.Start, Export.End, ["Paolo Neri", "Sara Galli"], Export.Id, Ct);

        var meeting = Assert.IsType<MeetingDetail>(await h.App.GetMeetingAsync(intake.Meeting, Ct)).Meeting;
        Assert.Equal((Export.Id, MeetingOrigin.File), (meeting.EventId, meeting.Origin));
        Assert.Empty((await h.App.ListMeetingsAsync(Ct)).Watches);
        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        var watch = tx.TranscriptWatches.Get(Export.Id);
        Assert.Equal((TranscriptWatchState.Pasted, (MeetingId?)intake.Meeting), (watch?.State, watch?.Meeting));
    }

    [Fact]
    public async Task A_file_given_with_an_event_loom_does_not_watch_is_refused_and_nothing_is_kept_or_sent()
    {
        using var h = await MissingAsync();
        h.Files.Holding(FilePath, Teams);
        var sent = h.Extraction.Requests.Count;

        await Assert.ThrowsAsync<LoomCommandException>(
            () => h.App.AddTranscriptFileAsync(FilePath, "Export sync", Export.Start, Export.End, null, "evt-unknown", Ct));

        Assert.Empty((await h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal(sent, h.Extraction.Requests.Count);
        Assert.Equal(TranscriptWatchState.Missing, Assert.Single((await h.App.ListMeetingsAsync(Ct)).Watches).State);
    }

    // ---- The panel's proposal ----

    private Task<TranscriptFileProposal> PreviewAsync(string name) => _h.App.PreviewTranscriptFileAsync(name, Stream.Null, Ct);

    [Fact]
    public async Task A_teams_docx_proposes_its_headers_title_and_date_in_the_users_zone_its_speakers_and_its_passages_and_keeps_nothing()
    {
        _h.Files.Holding("export-sync.docx", Teams, title: "Weekly notes", created: new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero));

        var proposal = await PreviewAsync("export-sync.docx");

        Assert.Equal(("Export sync", (DateTimeOffset?)Start, 3), (proposal.Subject, proposal.Start, proposal.Passages));
        Assert.Equal(TimeSpan.FromHours(1), proposal.Start!.Value.Offset);
        Assert.Equal(["Elena Rossi", "Dario Conti", "Sara Galli"], proposal.Attendees);
        await AssertNothingKeptOrSentAsync();
    }

    // On a real download the title loses the suffix the recording gives it, and the
    // duration under the date line proposes the end. The header's date and duration are read as a whole: the end is the start
    // plus the duration, in the user's zone.
    [Fact]
    public async Task A_teams_download_proposes_its_title_without_the_recordings_suffix_and_its_end_from_the_duration()
    {
        _h.Files.Holding("Export sync.docx", string.Join('\n', TestTranscriptFiles.TeamsDownloadParagraphs));

        var proposal = await PreviewAsync("Export sync.docx");

        Assert.Equal(("Export sync", (DateTimeOffset?)Start, (DateTimeOffset?)Start.Add(new TimeSpan(1, 2, 30)), 3), (proposal.Subject, proposal.Start, proposal.End, proposal.Passages));
        Assert.Equal(["Elena Rossi", "Dario Conti", "Sara Galli"], proposal.Attendees);
        await AssertNothingKeptOrSentAsync();
    }

    // Only the form Teams writes is read: hours, minutes and seconds, each optional, in that order, separated by one space.
    // Any other third line, or none, proposes no end; the start is proposed all the same.
    [Theory]
    [InlineData("1h 2m 30s", 3750)]
    [InlineData("58m 30s", 3510)]
    [InlineData("2h", 7200)]
    [InlineData("45s", 45)]
    [InlineData("1h 0m 5s", 3605)]
    [InlineData("about an hour", null)]
    [InlineData("30s 2m", null)]
    [InlineData("1h2m", null)]
    public async Task A_teams_headers_duration_proposes_the_end_only_in_the_form_teams_writes(string duration, int? seconds)
    {
        var paragraphs = TestTranscriptFiles.TeamsDownloadParagraphs.ToArray();
        paragraphs[2] = duration;
        _h.Files.Holding("Export sync.docx", string.Join('\n', paragraphs));

        var proposal = await PreviewAsync("Export sync.docx");

        Assert.Equal((DateTimeOffset?)Start, proposal.Start);
        Assert.Equal(seconds is { } s ? Start.AddSeconds(s) : null, proposal.End);
    }

    [Fact]
    public async Task A_teams_header_with_no_duration_proposes_no_end()
    {
        _h.Files.Holding("export-sync.docx", Teams);

        var proposal = await PreviewAsync("export-sync.docx");

        Assert.Equal(((DateTimeOffset?)Start, (DateTimeOffset?)null), (proposal.Start, proposal.End));
    }

    // Only the exact suffix "-yyyyMMdd_HHmmss-Meeting Recording" at the end of the header's title is dropped; a title in
    // another form is proposed as it is. A '&' Teams turned into '_' stays: the user corrects it in the form.
    [Theory]
    [InlineData("Export sync-20261103_150712-Meeting Recording", "Export sync")]
    [InlineData("Product _ Architecture-20260930_173443-Meeting Recording", "Product _ Architecture")]
    [InlineData("Export sync - Meeting Recording", "Export sync - Meeting Recording")]
    [InlineData("Export sync-20261103-Meeting Recording", "Export sync-20261103-Meeting Recording")]
    [InlineData("Export sync-20261103_150712-Meeting Recording notes", "Export sync-20261103_150712-Meeting Recording notes")]
    public async Task A_teams_headers_title_loses_only_the_recordings_exact_suffix(string title, string subject)
    {
        var paragraphs = TestTranscriptFiles.TeamsDownloadParagraphs.ToArray();
        paragraphs[0] = title;
        _h.Files.Holding("Export sync.docx", string.Join('\n', paragraphs));

        var proposal = await PreviewAsync("Export sync.docx");

        Assert.Equal(subject, proposal.Subject);
    }

    [Fact]
    public async Task Without_a_teams_header_the_proposal_is_the_documents_title_and_creation_time_in_the_users_zone()
    {
        _h.Files.Holding("minutes.pdf", Plain, title: "  Export sync ", created: new DateTimeOffset(2026, 11, 3, 13, 0, 0, TimeSpan.Zero));

        var proposal = await PreviewAsync("minutes.pdf");

        Assert.Equal(("Export sync", (DateTimeOffset?)Start, 3), (proposal.Subject, proposal.Start, proposal.Passages));
        Assert.Equal(TimeSpan.FromHours(1), proposal.Start!.Value.Offset);
        Assert.Equal(["Elena Rossi", "Dario Conti", "Sara Galli"], proposal.Attendees);
    }

    // The file's name is the last proposal: without its extension, and with no date, which the user then gives.
    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task With_no_title_in_the_document_the_proposal_is_the_files_name_without_its_extension_and_no_date(string? title)
    {
        _h.Files.Holding("Export sync 2026-11-03.vtt", Plain, title: title);

        var proposal = await PreviewAsync("Export sync 2026-11-03.vtt");

        Assert.Equal(("Export sync 2026-11-03", (DateTimeOffset?)null), (proposal.Subject, proposal.Start));
    }

    // Each field falls back on its own: a Teams header whose date line is in no form loom reads still gives the title.
    [Fact]
    public async Task A_teams_header_whose_date_line_loom_cannot_read_gives_its_title_and_the_documents_creation_time()
    {
        var text = Teams.Replace("November 3, 2026, 2:00PM", "the third of November", StringComparison.Ordinal);
        _h.Files.Holding("export-sync.docx", text, title: "Weekly notes", created: new DateTimeOffset(2026, 11, 3, 13, 0, 0, TimeSpan.Zero));

        var proposal = await PreviewAsync("export-sync.docx");

        Assert.Equal(("Export sync", (DateTimeOffset?)Start), (proposal.Subject, proposal.Start));
    }

    [Fact]
    public async Task A_preview_is_refused_as_the_file_would_be_and_keeps_nothing()
    {
        const string reason = "The file scan.pdf has no text layer, and loom does not read scanned pages.";
        _h.Files.Refusing("scan.pdf", reason).Holding("minutes.docx", Minutes);

        var unreadable = await Assert.ThrowsAsync<LoomCommandException>(() => PreviewAsync("scan.pdf"));
        var noTurns = await Assert.ThrowsAsync<LoomCommandException>(() => PreviewAsync("minutes.docx"));

        Assert.Contains(reason, unreadable.Message, StringComparison.Ordinal);
        Assert.Contains("no speaker turns found", noTurns.Message, StringComparison.Ordinal);
        await AssertNothingKeptOrSentAsync();
    }
}
