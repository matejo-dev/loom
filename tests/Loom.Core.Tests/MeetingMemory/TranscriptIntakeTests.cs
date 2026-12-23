using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// A transcript given to loom through the application layer, over the
/// real store on a temporary file and the extraction stubbed at the level of its meaning. The meeting is kept as passages;
/// the extraction reads its header and passages as a <c>transcript</c>, timed at the meeting's end; the user's steps become
/// one candidate whose source line is the meeting; other people's commitments are kept as context; a decision is kept only
/// when its quote is found in a passage, ignoring case, and then with the passage's own characters; a meeting given twice
/// is refused with the id of the one loom holds; deleting it leaves the plan made from it.
/// </summary>
public sealed class TranscriptIntakeTests : IDisposable
{
    private const string Subject = "Export sync";

    // In the user's zone (+01:00): Tuesday, the day before the harness's clock.
    private static readonly DateTimeOffset Start = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset End = new(2026, 11, 3, 15, 0, 0, TimeSpan.FromHours(1));
    private static readonly string[] Attendees = ["Dario Conti", "Elena Rossi", "Sara Galli"];

    private const string Text = """
        Elena Rossi: We keep the retention at ninety days, that is decided.
        Dario Conti: Fine. I will write the ADR tomorrow.
        Dario Conti: And I send it to Sara.
        Sara Galli: I will review it by Friday.
        """;

    private static readonly CommitmentByOther SaraReviews = new("Sara Galli", "Review the ADR by Friday");

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static ExtractionResult Answer(
        IReadOnlyList<ExtractedStep>? steps = null,
        IReadOnlyList<ExtractedDecision>? decisions = null,
        IReadOnlyList<CommitmentByOther>? others = null) =>
        Extracted.With(steps: steps, commitmentsByOthers: others) with { Decisions = decisions ?? [] };

    private Task<TranscriptIntake> AddAsync(string subject = Subject, DateTimeOffset? start = null, string text = Text) =>
        _h.App.AddTranscriptAsync(text, subject, start ?? Start, End, Attendees, Ct);

    [Fact]
    public async Task The_extraction_reads_the_meeting_as_a_transcript_timed_at_its_end_with_its_header_and_one_line_per_passage()
    {
        _h.Extraction.Yields(Answer());

        var intake = await AddAsync();

        var request = Assert.Single(_h.Extraction.Requests);
        Assert.Equal(SourceKind.Transcript, request.SourceKind);
        Assert.Equal(End, request.Timestamp);
        Assert.Equal(End.Offset, request.Timestamp.Offset);
        Assert.Equal(
            "Meeting: Export sync\nDate: 2026-11-03 (Tuesday)\nStart: 14:00\nAttendees: Dario Conti, Elena Rossi, Sara Galli\n\n"
            + "Elena Rossi: We keep the retention at ninety days, that is decided.\n"
            + "Dario Conti: Fine. I will write the ADR tomorrow. And I send it to Sara.\n"
            + "Sara Galli: I will review it by Friday.",
            request.Text);
        Assert.Equal(3, intake.Passages);
        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal((intake.Excerpt, new SourceKey("meeting:" + intake.Meeting), SourceKind.Transcript, End), (excerpt.Id, excerpt.Source, excerpt.Kind, excerpt.Timestamp));
        Assert.Equal(ExcerptStatus.Analysed, intake.Status);
    }

    [Fact]
    public async Task A_meeting_given_in_another_offset_is_read_in_the_users_zone_and_with_no_end_is_timed_at_its_start()
    {
        _h.Extraction.Yields(Answer());
        var startInUtc = Start.ToUniversalTime();

        await _h.App.AddTranscriptAsync(Text, Subject, startInUtc, null, null, Ct);

        var request = Assert.Single(_h.Extraction.Requests);
        Assert.Equal(Start, request.Timestamp);
        Assert.Equal(TimeSpan.FromHours(1), request.Timestamp.Offset);
        Assert.StartsWith("Meeting: Export sync\nDate: 2026-11-03 (Tuesday)\nStart: 14:00\n\nElena Rossi: ", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_users_steps_become_one_candidate_of_the_meeting_and_other_peoples_commitments_are_kept_as_its_context()
    {
        _h.Extraction.Yields(Answer(
            steps: [Extracted.OnDate("Write the ADR", new DateOnly(2026, 11, 4), ExtractedAction.WriteDocument), Extracted.AfterPrevious("Send the ADR to Sara", ExtractedAction.SendMessage)],
            others: [SaraReviews]));

        var intake = await AddAsync();

        var candidate = Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        Assert.Equal(intake.Candidate, candidate.Id);
        Assert.Equal(new SourceKey("meeting:" + intake.Meeting), candidate.Source);
        Assert.Equal(["Write the ADR", "Send the ADR to Sara"], candidate.Steps.Select(s => s.Description));
        Assert.Equal([SaraReviews], candidate.CommitmentsByOthers);
        var meeting = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        Assert.Equal([SaraReviews], meeting.CommitmentsByOthers);
        Assert.Equal(candidate.Id, meeting.Plan);
    }

    [Fact]
    public async Task With_no_step_for_the_user_there_is_no_candidate_and_other_peoples_commitments_are_still_kept_with_the_meeting()
    {
        _h.Extraction.Yields(Answer(others: [SaraReviews]));

        var intake = await AddAsync();

        Assert.Null(intake.Candidate);
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        var meeting = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        Assert.Equal([SaraReviews], meeting.CommitmentsByOthers);
        Assert.Null(meeting.Plan);
    }

    [Fact]
    public async Task The_candidates_source_line_is_the_meetings_subject_and_start()
    {
        _h.Extraction.Yields(Answer(steps: [Extracted.Manual("Write the ADR")]));

        var intake = await AddAsync();

        var card = Assert.Single((await _h.App.GetPanelAsync(Ct)).Candidates);
        Assert.Equal(intake.Candidate, card.Id);
        Assert.Equal("meeting \"Export sync\", Tue 3 Nov, 14:00", card.SourceLine);
    }

    [Fact]
    public async Task A_decision_whose_quote_is_found_ignoring_case_is_kept_with_the_passages_characters_and_its_passage()
    {
        _h.Extraction.Yields(Answer(decisions: [new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days")]));

        var intake = await AddAsync();

        Assert.Equal((1, 0), (intake.Decisions, intake.DecisionsDropped));
        var meeting = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        var decision = Assert.Single(meeting.Decisions);
        Assert.Equal(("Retention stays at 90 days", "We keep the retention at ninety days", 1), (decision.Text, decision.Quote, decision.Passage));
        Assert.Equal(0, meeting.DecisionsDropped);
    }

    [Fact]
    public async Task A_decision_whose_quote_is_in_no_passage_is_dropped_and_counted_and_the_answer_keeps_it_as_returned()
    {
        var found = new ExtractedDecision("Sara reviews the ADR", "I WILL REVIEW IT BY FRIDAY");
        var invented = new ExtractedDecision("The export moves to a queue", "we move the export to a queue");
        _h.Extraction.Yields(Answer(decisions: [invented, found]));

        var intake = await AddAsync();

        Assert.Equal((1, 1), (intake.Decisions, intake.DecisionsDropped));
        var meeting = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        Assert.Equal([("Sara reviews the ADR", "I will review it by Friday", 3)], meeting.Decisions.Select(d => (d.Text, d.Quote, d.Passage)));
        Assert.Equal(1, meeting.DecisionsDropped);
        var analysis = Assert.Single(Assert.IsType<ExcerptAnalyses>(await _h.App.ListAnalysesAsync(intake.Excerpt, Ct)).Analyses);
        Assert.Equal([invented, found], analysis.Result.Decisions);
    }

    // A quote is looked for in one passage's text, never across two, nor in the speaker's name the extraction's input puts
    // before it.
    [Theory]
    [InlineData("that is decided. Fine.")]
    [InlineData("Dario Conti: Fine.")]
    public async Task A_quote_across_two_passages_or_with_the_speakers_name_is_not_found(string quote)
    {
        _h.Extraction.Yields(Answer(decisions: [new ExtractedDecision("Something decided", quote)]));

        var intake = await AddAsync();

        Assert.Equal((0, 1), (intake.Decisions, intake.DecisionsDropped));
    }

    [Fact]
    public async Task A_transcript_whose_extraction_fails_is_kept_with_its_passages_and_its_retry_brings_the_candidate_and_the_decisions()
    {
        _h.Extraction.Fails(ExtractionStatus.Malformed)
            .Yields(Answer(steps: [Extracted.Manual("Write the ADR")], decisions: [new ExtractedDecision("Retention stays", "We keep the retention at ninety days")]));

        var intake = await AddAsync();

        Assert.Equal((ExcerptStatus.NotAnalysed, (PlanId?)null, 0), (intake.Status, intake.Candidate, intake.Decisions));
        var kept = Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal((intake.Meeting, 3, 0), (kept.Id, kept.Passages, kept.Decisions));

        var retried = await _h.App.RetryExcerptAsync(intake.Excerpt, Ct);

        Assert.NotNull(retried.Candidate);
        var meeting = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        Assert.Equal(retried.Candidate, meeting.Plan);
        Assert.Equal(["Retention stays"], meeting.Decisions.Select(d => d.Text));
    }

    [Fact]
    public async Task Meetings_are_listed_latest_start_first_with_their_attendees_their_counts_and_where_they_came_from()
    {
        _h.Extraction
            .Yields(Answer(decisions: [new ExtractedDecision("Retention stays", "We keep the retention at ninety days")]))
            .Yields(Answer());
        var earlier = await AddAsync();
        var later = await AddAsync(subject: "Release review", start: Start.AddDays(1), text: "Sara Galli: The release goes out on Monday.");

        var meetings = (await _h.App.ListMeetingsAsync(Ct)).Meetings;

        Assert.Equal(
            [
                new MeetingSummary(later.Meeting, "Release review", Start.AddDays(1), End, Attendees, MeetingOrigin.Pasted, 1, 0),
                new MeetingSummary(earlier.Meeting, Subject, Start, End, Attendees, MeetingOrigin.Pasted, 3, 1),
            ],
            meetings);
        var detail = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(earlier.Meeting, Ct));
        Assert.Equal((Subject, Start, (DateTimeOffset?)End, MeetingOrigin.Pasted, (string?)null), (detail.Meeting.Subject, detail.Meeting.Start, detail.Meeting.End, detail.Meeting.Origin, detail.Meeting.EventId));
        Assert.Equal(Attendees, detail.Meeting.Attendees);
        Assert.Equal(_h.Time.GetUtcNow(), detail.Meeting.AddedAt);
        Assert.Equal(3, detail.Passages);
        Assert.Null(await _h.App.GetMeetingAsync(MeetingId.New(), Ct));
    }

    // The same subject and start is the same meeting, given again
    // it is refused with the id of the one loom holds, and nothing is added. The subject is compared ignoring case and outer
    // spaces, the start as an instant.
    [Theory]
    [InlineData("Export sync", false)]
    [InlineData("  EXPORT SYNC ", false)]
    [InlineData("Export sync", true)]
    public async Task The_same_meeting_given_again_is_refused_with_the_id_of_the_one_loom_holds_and_nothing_is_added(string subject, bool inUtc)
    {
        _h.Extraction.Yields(Answer(steps: [Extracted.Manual("Write the ADR")]));
        var first = await AddAsync();

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => AddAsync(subject: subject, start: inUtc ? Start.ToUniversalTime() : Start));

        Assert.Contains(first.Meeting.ToString(), refused.Message, StringComparison.Ordinal);
        Assert.Single(_h.Extraction.Requests);
        Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        Assert.Single(await _h.App.ListExcerptsAsync(Ct));
    }

    [Fact]
    public async Task Another_subject_or_another_start_is_another_meeting()
    {
        _h.Extraction.AlwaysYields(Answer());

        await AddAsync();
        await AddAsync(subject: "Export sync, part two");
        await AddAsync(start: Start.AddMinutes(30));

        Assert.Equal(3, ((await _h.App.ListMeetingsAsync(Ct)).Meetings).Count);
    }

    [Theory]
    [InlineData("", Text)]
    [InlineData("   ", Text)]
    [InlineData(Subject, "")]
    [InlineData(Subject, "WEBVTT\n\n")]
    public async Task A_transcript_with_no_subject_or_no_passage_is_refused_and_nothing_is_kept_or_sent(string subject, string text)
    {
        await Assert.ThrowsAsync<LoomCommandException>(() => AddAsync(subject: subject, text: text));

        Assert.Empty(_h.Extraction.Requests);
        Assert.Empty((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
    }

    [Fact]
    public async Task Deleting_a_meeting_removes_it_with_its_passages_and_decisions_and_leaves_the_plan_made_from_it()
    {
        _h.Extraction
            .Yields(Answer(steps: [Extracted.Manual("Write the ADR")], decisions: [new ExtractedDecision("Retention stays", "We keep the retention at ninety days")]))
            .Yields(Answer());
        var intake = await AddAsync();
        var plan = await _h.App.ConfirmCandidateAsync(intake.Candidate!.Value, null, Ct);

        var deleted = await _h.App.DeleteMeetingAsync(intake.Meeting, Ct);

        Assert.Equal((intake.Meeting, Subject), (deleted.Id, deleted.Subject));
        Assert.Null(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        Assert.Empty((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal(PlanStatus.Confirmed, (await _h.PlanAsync(plan.Id)).Status);
        // The excerpt's row stays, so that counts and the noise log stay whole, but the transcript's text goes with the
        // meeting: a deleted meeting leaves no copy of what was said.
        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct), e => e.Id == intake.Excerpt);
        Assert.Equal("", excerpt.Text);
        // Nor in the extraction's answer about it, which quotes it; the call it cost stays counted.
        var kept = Assert.IsType<ExcerptAnalyses>(await _h.App.ListAnalysesAsync(intake.Excerpt, Ct));
        Assert.Empty(kept.Analyses);
        Assert.NotEmpty(kept.ProviderCalls);
        _h.Restart();
        Assert.Empty((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal("", Assert.Single(await _h.App.ListExcerptsAsync(Ct), e => e.Id == intake.Excerpt).Text);
        Assert.Equal(PlanStatus.Confirmed, (await _h.PlanAsync(plan.Id)).Status);

        // Deleted, it can be given again, as a new meeting.
        var again = await AddAsync();
        Assert.NotEqual(intake.Meeting, again.Meeting);
        Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
    }

    [Fact]
    public async Task Deleting_a_meeting_loom_does_not_hold_is_refused()
    {
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.DeleteMeetingAsync(MeetingId.New(), Ct));
    }

    [Fact]
    public async Task A_meeting_its_decisions_and_the_commitments_of_others_survive_a_restart()
    {
        _h.Extraction.Yields(Answer(
            steps: [Extracted.Manual("Write the ADR")],
            decisions: [new ExtractedDecision("Retention stays", "We keep the retention at ninety days")],
            others: [SaraReviews]));
        var intake = await AddAsync();
        var listed = (await _h.App.ListMeetingsAsync(Ct)).Meetings;
        var detail = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));

        _h.Restart();

        Assert.Equal(listed, (await _h.App.ListMeetingsAsync(Ct)).Meetings);
        var again = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct));
        Assert.Equal(detail.Meeting with { Attendees = [] }, again.Meeting with { Attendees = [] });
        Assert.Equal(detail.Meeting.Attendees, again.Meeting.Attendees);
        Assert.Equal(detail.Decisions, again.Decisions);
        Assert.Equal(detail.CommitmentsByOthers, again.CommitmentsByOthers);
        Assert.Equal((detail.Passages, detail.DecisionsDropped, detail.Plan), (again.Passages, again.DecisionsDropped, again.Plan));
    }
}
