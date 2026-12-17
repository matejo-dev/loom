using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// <c>recall</c> through the application layer, over
/// the real store and the Answer recall operation stubbed at the level of its meaning. The search of <c>search_meetings</c>
/// runs first; what it found goes to the operation with ids of the call, the meetings latest first, passages <c>P1</c>... and
/// decisions <c>D1</c>...; when it finds nothing, recall answers not covered and calls nothing; when the operation fails,
/// recall answers the failure with the passages found. Every call is recorded as <c>answer_recall</c>, serving no excerpt.
/// </summary>
public sealed class RecallTests : IDisposable
{
    // In the user's zone (+01:00): the retention was set to thirty days in October, then to ninety in November.
    private static readonly DateTimeOffset October = new(2026, 10, 27, 10, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset November = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));

    private const string Question = "What did we decide about the retention?";

    private readonly CoreHarness _h = new();

    private MeetingId _november;
    private MeetingId _october;

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    // Two meetings on the retention, the later given first, each with its decisions.
    private async Task MeetingsAsync()
    {
        _h.Extraction.Yields(Extracted.Nothing() with
        {
            Decisions =
            [
                new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days"),
                new ExtractedDecision("The release moves to Friday", "release on Friday"),
            ],
        });
        _november = (await _h.App.AddTranscriptAsync(
            "[00:05] Elena Rossi: We keep the retention at ninety days.\n[00:12] Dario Conti: Fine.\n[00:20] Elena Rossi: Release on Friday.",
            "Export sync", November, November.AddHours(1), null, Ct)).Meeting;
        _h.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Retention is 30 days", "retention is thirty days")] });
        _october = (await _h.App.AddTranscriptAsync(
            "[01:00] Sara Galli: Retention is thirty days for now.\n[01:30] Dario Conti: Agreed.",
            "Retention review", October, October.AddHours(1), null, Ct)).Meeting;
    }

    private IReadOnlyList<ProviderCallRecord> RecallCalls()
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        return tx.ProviderCalls.Of(LlmOperation.AnswerRecall);
    }

    [Theory]
    [InlineData("What did we decide about the badge printer?")]
    [InlineData("What did we do about it?")]
    public async Task When_the_search_finds_nothing_recall_answers_not_covered_and_calls_no_provider(string question)
    {
        await MeetingsAsync();

        var answer = await _h.App.RecallAsync(question, Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)false), (answer.Status, answer.Covered));
        Assert.Empty(answer.Findings);
        Assert.Empty(answer.Found.Meetings);
        Assert.Null(answer.Detail);
        Assert.Empty(_h.Recall.Requests);
        Assert.Empty(RecallCalls());
    }

    [Fact]
    public async Task The_operation_reads_the_question_the_passages_found_latest_meeting_first_as_P1_on_and_the_decisions_of_their_meetings_as_D1_on()
    {
        await MeetingsAsync();

        await _h.App.RecallAsync(Question, Ct);

        var request = Assert.Single(_h.Recall.Requests);
        Assert.Equal(Question, request.Question);
        Assert.Equal(
            [
                new RecallPassage("P1", "Export sync", November, "Elena Rossi", TimeSpan.FromSeconds(5), "We keep the retention at ninety days."),
                new RecallPassage("P2", "Export sync", November, "Dario Conti", TimeSpan.FromSeconds(12), "Fine."),
                new RecallPassage("P3", "Export sync", November, "Elena Rossi", TimeSpan.FromSeconds(20), "Release on Friday."),
                new RecallPassage("P4", "Retention review", October, "Sara Galli", TimeSpan.FromMinutes(1), "Retention is thirty days for now."),
                new RecallPassage("P5", "Retention review", October, "Dario Conti", TimeSpan.FromSeconds(90), "Agreed."),
            ],
            request.Passages);

        // The release's passage was neither found nor context, but it holds a decision's quote: it is sent too, among its
        // meeting's passages in their order, so that every decision sent names a passage of the call.
        Assert.Equal(
            [
                new RecallDecision("D1", "Export sync", November, "Retention stays at 90 days", "We keep the retention at ninety days", "P1"),
                new RecallDecision("D2", "Export sync", November, "The release moves to Friday", "Release on Friday", "P3"),
                new RecallDecision("D3", "Retention review", October, "Retention is 30 days", "Retention is thirty days", "P4"),
            ],
            request.Decisions);
    }

    [Fact]
    public async Task A_decisions_passage_the_search_did_not_find_is_sent_as_context_and_a_finding_can_cite_it_while_what_the_search_found_is_unchanged()
    {
        await MeetingsAsync();
        _h.Recall.Shows("Release on Friday", "The release moves to Friday");

        var answer = await _h.App.RecallAsync(Question, Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)true), (answer.Status, answer.Covered));
        Assert.Equal(
            [new RecallFinding(_november, "Export sync", November, 3, "Elena Rossi", TimeSpan.FromSeconds(20), "The release moves to Friday", "Release on Friday", Superseded: false)],
            answer.Findings);

        // Retrieval is still what the search found: the passage sent for its decision is not among the passages found.
        Assert.Equal(
            [(1, false), (2, true)],
            answer.Found.Meetings[0].Passages.Select(p => (p.Number, p.Context)));
    }

    [Fact]
    public async Task Given_the_operation_answers_findings_recall_answers_covered_each_with_its_meeting_date_and_passage_latest_first_the_superseded_marked()
    {
        await MeetingsAsync();
        _h.Recall
            .Shows("Retention is thirty days", "The retention was set to 30 days", superseded: true)
            .Shows("We keep the retention at ninety days", "The retention is 90 days");

        var answer = await _h.App.RecallAsync(Question, Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)true, (string?)null), (answer.Status, answer.Covered, answer.Detail));
        Assert.Equal(
            [
                new RecallFinding(_november, "Export sync", November, 1, "Elena Rossi", TimeSpan.FromSeconds(5), "The retention is 90 days", "We keep the retention at ninety days", Superseded: false),
                new RecallFinding(_october, "Retention review", October, 1, "Sara Galli", TimeSpan.FromMinutes(1), "The retention was set to 30 days", "Retention is thirty days", Superseded: true),
            ],
            answer.Findings);
        Assert.Equal([_november, _october], answer.Found.Meetings.Select(m => m.Id));
        Assert.Equal(["decide", "retention"], answer.Found.Terms);
    }

    [Fact]
    public async Task Given_the_operation_answers_not_covered_recall_answers_so_with_the_passages_it_found()
    {
        await MeetingsAsync();

        var answer = await _h.App.RecallAsync("What did we decide about the retention of the badge photos?", Ct);

        Assert.Single(_h.Recall.Requests);
        Assert.Equal((ExtractionStatus.Ok, (bool?)false), (answer.Status, answer.Covered));
        Assert.Empty(answer.Findings);
        Assert.Equal([_november, _october], answer.Found.Meetings.Select(m => m.Id));
    }

    [Theory]
    [InlineData(ExtractionStatus.Malformed)]
    [InlineData(ExtractionStatus.Unavailable)]
    public async Task When_the_operation_fails_recall_answers_the_failure_and_the_passages_found_and_covers_nothing(ExtractionStatus status)
    {
        await MeetingsAsync();
        _h.Recall.Fails(status).Shows("We keep the retention at ninety days", "The retention is 90 days");

        var answer = await _h.App.RecallAsync(Question, Ct);

        Assert.Equal((status, (bool?)null), (answer.Status, answer.Covered));
        Assert.Empty(answer.Findings);
        Assert.Equal($"stubbed {status}", answer.Detail);
        Assert.Equal([_november, _october], answer.Found.Meetings.Select(m => m.Id));
        Assert.Equal(
            [(1, false), (2, true)],
            answer.Found.Meetings[0].Passages.Select(p => (p.Number, p.Context)));
    }

    [Fact]
    public async Task Every_call_of_the_operation_is_recorded_as_answer_recall_serving_no_excerpt_whatever_its_outcome()
    {
        await MeetingsAsync();
        _h.Recall.Fails(ExtractionStatus.Malformed);

        await _h.App.RecallAsync(Question, Ct);
        await _h.App.RecallAsync(Question, Ct);

        var calls = RecallCalls();
        Assert.Equal(
            [ExtractionStatus.Malformed, ExtractionStatus.Malformed, ExtractionStatus.Malformed, ExtractionStatus.Ok],
            calls.Select(c => c.Call.Outcome));
        Assert.All(calls, c => Assert.Null(c.Excerpt));

        // The totals count them with the two extractions of the meetings.
        Assert.Equal(6, Assert.Single((await _h.App.GetStatusAsync(Ct)).ProviderCalls.Last7Days).Calls);
    }
}
