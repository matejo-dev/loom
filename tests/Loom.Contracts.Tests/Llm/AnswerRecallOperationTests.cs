using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Llm;
using Loom.Llm.Operations.AnswerRecall;

namespace Loom.Contracts.Tests.Llm;

/// <summary>
/// The Answer recall operation maps provider responses to typed outcomes: the answer is
/// <c>{covered, findings: [{passage_id, decision, quote, superseded}]}</c>; it is malformed, and retried as every operation's
/// bad output is, when a finding names a passage not sent, its quote is not a verbatim part of its own passage
/// (found ignoring case, kept with the passage's characters), covered disagrees with the findings, or a finding is marked
/// superseded while no finding comes from a later meeting. The findings come latest meeting first, whatever the model's
/// order. Not the prompt's quality: that is the recall set's.
/// </summary>
public class AnswerRecallOperationTests
{
    private static readonly DateTimeOffset November = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset October = new(2026, 10, 27, 10, 0, 0, TimeSpan.FromHours(1));

    private static readonly RecallRequest Request = new(
        "What did we decide about the retention?",
        [
            new RecallPassage("P1", "Export sync", November, "Elena Rossi", TimeSpan.FromSeconds(5), "We keep the retention at ninety days."),
            new RecallPassage("P2", "Export sync", November, "Dario Conti", TimeSpan.FromSeconds(12), "Fine, ninety it is."),
            new RecallPassage("P3", "Retention review", October, "Sara Galli", TimeSpan.FromMinutes(1), "Retention is thirty days for now."),

            // A decision's passage the search did not find is sent too, so that every decision names a passage of the call. The operation does not read the order of
            // the passages, which is the core's: it is last here so that no other row changes.
            new RecallPassage("P4", "Export sync", November, "Elena Rossi", TimeSpan.FromSeconds(20), "Release on Friday."),
        ],
        [
            new RecallDecision("D1", "Export sync", November, "Retention stays at 90 days", "We keep the retention at ninety days", "P1"),
            new RecallDecision("D2", "Export sync", November, "The release moves to Friday", "Release on Friday", "P4"),
            new RecallDecision("D3", "Retention review", October, "Retention is 30 days", "Retention is thirty days", "P3"),
        ]);

    private static string Answer(bool covered, params (string Passage, string Decision, string Quote, bool Superseded)[] findings) =>
        $"{{\"covered\":{(covered ? "true" : "false")},\"findings\":["
        + string.Join(",", findings.Select(f => $"{{\"passage_id\":\"{f.Passage}\",\"decision\":\"{f.Decision}\",\"quote\":\"{f.Quote}\",\"superseded\":{(f.Superseded ? "true" : "false")}}}"))
        + "]}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_ok_response_becomes_the_typed_findings_with_one_provider_call()
    {
        var outcome = await new AnswerRecallOperation(FakeProvider.Answering(Answer(true, ("P1", "The retention is 90 days", "retention at ninety days", false))))
            .AnswerAsync(Request, Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)true), (outcome.Status, outcome.Covered));
        Assert.Equal([new RecallFindingAnswer("P1", "The retention is 90 days", "retention at ninety days", false)], outcome.Findings);
        Assert.Equal("fake-model", outcome.Model);
        Assert.False(string.IsNullOrWhiteSpace(outcome.PromptVersion));
        var call = Assert.Single(outcome.Calls);
        Assert.Equal(("Fake", ExtractionStatus.Ok, "fake-model"), (call.Provider, call.Outcome, call.Model));
    }

    [Fact]
    public async Task Not_covered_with_no_finding_is_ok_and_empty()
    {
        var outcome = await new AnswerRecallOperation(FakeProvider.Answering(Answer(false))).AnswerAsync(Request, Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)false), (outcome.Status, outcome.Covered));
        Assert.NotNull(outcome.Findings);
        Assert.Empty(outcome.Findings);
    }

    [Fact]
    public async Task The_findings_come_latest_meeting_first_whatever_the_models_order_and_a_finding_superseded_by_a_later_meeting_is_kept_so()
    {
        var outcome = await new AnswerRecallOperation(FakeProvider.Answering(Answer(
                true,
                ("P3", "The retention was set to 30 days", "Retention is thirty days", true),
                ("P2", "Ninety it is", "ninety it is", false),
                ("P1", "The retention is 90 days", "We keep the retention at ninety days", false))))
            .AnswerAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal(
            [
                new RecallFindingAnswer("P2", "Ninety it is", "ninety it is", false),
                new RecallFindingAnswer("P1", "The retention is 90 days", "We keep the retention at ninety days", false),
                new RecallFindingAnswer("P3", "The retention was set to 30 days", "Retention is thirty days", true),
            ],
            outcome.Findings);
    }

    [Fact]
    public async Task A_quote_found_ignoring_case_is_kept_with_the_passages_own_characters()
    {
        var outcome = await new AnswerRecallOperation(FakeProvider.Answering(Answer(true, ("P3", "The retention is 30 days", "retention is THIRTY days", false))))
            .AnswerAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal("Retention is thirty days", Assert.Single(outcome.Findings!).Quote);
    }

    [Fact]
    public async Task The_request_carries_the_question_every_passage_with_its_id_meeting_date_speaker_and_text_and_every_decision_with_its_id_quote_and_passage()
    {
        var provider = FakeProvider.Answering(Answer(false));

        await new AnswerRecallOperation(provider).AnswerAsync(Request, Ct);

        var request = Assert.IsType<StructuredCompletionRequest>(provider.LastRequest);
        Assert.Contains(Request.Question, request.UserContent, StringComparison.Ordinal);
        foreach (var passage in Request.Passages)
        {
            Assert.Contains($"[{passage.Id}]", request.UserContent, StringComparison.Ordinal);
            Assert.Contains(passage.Meeting, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(passage.Speaker, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(passage.Text, request.UserContent, StringComparison.Ordinal);
        }

        foreach (var decision in Request.Decisions)
        {
            Assert.Contains($"[{decision.Id}]", request.UserContent, StringComparison.Ordinal);
            Assert.Contains(decision.Text, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(decision.Quote, request.UserContent, StringComparison.Ordinal);
        }

        Assert.Contains("2026-11-03", request.UserContent, StringComparison.Ordinal);
        Assert.Contains("2026-10-27", request.UserContent, StringComparison.Ordinal);
        foreach (var field in new[] { "covered", "findings", "passage_id", "decision", "quote", "superseded" })
        {
            Assert.Contains($"\"{field}\"", request.JsonSchema, StringComparison.Ordinal);
        }
    }

    public static TheoryData<string> Unchecked => new()
    {
        // A passage the call did not send, or a decision's id where a passage's is asked.
        Answer(true, ("P9", "The retention is 90 days", "retention at ninety days", false)),
        Answer(true, ("D1", "The retention is 90 days", "retention at ninety days", false)),

        // Words that are in no passage, or in another passage than the one the finding names.
        Answer(true, ("P1", "The retention is 90 days", "retention is ninety days", false)),
        Answer(true, ("P2", "The retention is 90 days", "We keep the retention at ninety days", false)),

        // A blank quote supports nothing.
        Answer(true, ("P1", "The retention is 90 days", " ", false)),

        // Covered with no finding, or not covered with one.
        Answer(true),
        Answer(false, ("P1", "The retention is 90 days", "retention at ninety days", false)),

        // Superseded while no finding comes from a later meeting: the latest meeting's own, one alone, or one beside a finding
        // of its own meeting.
        Answer(true, ("P1", "The retention is 90 days", "retention at ninety days", true), ("P3", "The retention was 30 days", "Retention is thirty days", false)),
        Answer(true, ("P3", "The retention was 30 days", "Retention is thirty days", true)),
        Answer(true, ("P2", "Ninety it is", "ninety it is", true), ("P1", "The retention is 90 days", "retention at ninety days", false)),

        // A property the schema does not have, one missing, or not JSON.
        "{\"covered\":true,\"findings\":[{\"passage_id\":\"P1\",\"decision\":\"Retention 90\",\"quote\":\"ninety days\",\"superseded\":false,\"confidence\":0.9}]}",
        "{\"covered\":true,\"findings\":[{\"passage_id\":\"P1\",\"decision\":\"Retention 90\",\"superseded\":false}]}",
        "covered: yes",
    };

    // A null finding, alone or beside a good one, is malformed output: retried, then given up,
    // every call recorded, and never an exception.
    [Theory]
    [InlineData("{\"covered\":true,\"findings\":[null]}")]
    [InlineData("{\"covered\":true,\"findings\":[{\"passage_id\":\"P1\",\"decision\":\"Retention 90\",\"quote\":\"retention at ninety days\",\"superseded\":false},null]}")]
    public async Task A_null_finding_is_malformed_retried_twice_then_given_up_with_every_call_recorded(string answer)
    {
        var provider = new SequenceProvider(SequenceProvider.Ok(answer));

        var outcome = await new AnswerRecallOperation(provider).AnswerAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Null(outcome.Findings);
        Assert.Equal(3, provider.Calls);
        Assert.Equal(3, outcome.Calls.Count);
        Assert.All(outcome.Calls, c => Assert.Equal(ExtractionStatus.Malformed, c.Outcome));
    }

    [Theory]
    [MemberData(nameof(Unchecked))]
    public async Task An_answer_that_fails_a_check_by_code_is_malformed_retried_twice_then_given_up(string answer)
    {
        var provider = new SequenceProvider(SequenceProvider.Ok(answer));

        var outcome = await new AnswerRecallOperation(provider).AnswerAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Null(outcome.Covered);
        Assert.Null(outcome.Findings);
        Assert.Equal(3, provider.Calls);
        Assert.Equal(3, outcome.Calls.Count);
        Assert.All(outcome.Calls, c => Assert.Equal(ExtractionStatus.Malformed, c.Outcome));
    }

    [Theory]
    [InlineData(CompletionOutcome.Truncated)]
    [InlineData(CompletionOutcome.Refused)]
    public async Task Bad_output_is_retried_and_a_later_good_answer_wins(CompletionOutcome bad)
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(bad), SequenceProvider.Ok(Answer(false)));

        var outcome = await new AnswerRecallOperation(provider).AnswerAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal(2, provider.Calls);
        Assert.Equal(2, outcome.Calls.Count);
    }

    [Fact]
    public async Task An_unreachable_provider_is_not_retried_here_and_is_one_call()
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(CompletionOutcome.Unavailable));

        var outcome = await new AnswerRecallOperation(provider).AnswerAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Unavailable, outcome.Status);
        Assert.Null(outcome.Covered);
        Assert.Null(outcome.Findings);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(ExtractionStatus.Unavailable, Assert.Single(outcome.Calls).Outcome);
    }
}
