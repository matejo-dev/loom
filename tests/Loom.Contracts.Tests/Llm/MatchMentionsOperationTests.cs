using Loom.Core.Extraction;
using Loom.Core.Mentions;
using Loom.Llm;
using Loom.Llm.Operations.MatchMentions;

namespace Loom.Contracts.Tests.Llm;

/// <summary>
/// The match operation maps provider responses to typed outcomes: the answer is
/// <c>matches: [{condition_id, mention_id, evidence_quote}]</c>; every id must be one the call sent and every quote must be
/// found in its own mention's text, or the answer is malformed, and bad output is retried as the extraction's
/// is. Not the prompt's quality: that is the evaluation's.
/// </summary>
public class MatchMentionsOperationTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 6, 10, 15, 0, TimeSpan.FromHours(1));

    private static readonly MentionMatchRequest Request = new(
        [
            new MentionCondition("c1", "Files 04, 05 and 22 are in PR 1301", "Review the migration files", "Text pasted by the user"),
            new MentionCondition("c2", "The ADR is approved", "Start the tenant migration", "Pull request 1402 'ADR-021: tenant isolation'"),
        ],
        [
            new MentionToCheck("m1", "Luca Moretti", At, "@Dario Conti Added the three files, 04, 05 and 22.", "PR 1301 \"Migrate the ledger tables\""),
            new MentionToCheck("m2", "Anna Ferri", At.AddMinutes(20), "@Dario Conti not yet, the ADR needs one more review.", "PR 1402 \"ADR-021: tenant isolation\""),
        ]);

    private static string Answer(params (string Condition, string Mention, string Quote)[] matches) =>
        "{\"matches\":[" + string.Join(",", matches.Select(m => $"{{\"condition_id\":\"{m.Condition}\",\"mention_id\":\"{m.Mention}\",\"evidence_quote\":\"{m.Quote}\"}}")) + "]}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_ok_response_becomes_the_typed_matches_with_one_provider_call()
    {
        var outcome = await new MatchMentionsOperation(FakeProvider.Answering(Answer(("c1", "m1", "Added the three files"))))
            .MatchAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal([new MentionMatch("c1", "m1", "Added the three files")], outcome.Matches);
        Assert.Equal("fake-model", outcome.Model);
        Assert.False(string.IsNullOrWhiteSpace(outcome.PromptVersion));
        var call = Assert.Single(outcome.Calls);
        Assert.Equal(("Fake", ExtractionStatus.Ok, "fake-model"), (call.Provider, call.Outcome, call.Model));
    }

    [Fact]
    public async Task An_answer_with_no_match_is_ok_and_empty()
    {
        var outcome = await new MatchMentionsOperation(FakeProvider.Answering("{\"matches\":[]}")).MatchAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.NotNull(outcome.Matches);
        Assert.Empty(outcome.Matches);
    }

    [Fact]
    public async Task The_request_carries_every_condition_with_its_step_and_source_and_every_mention_with_its_author_time_and_source()
    {
        var provider = FakeProvider.Answering("{\"matches\":[]}");

        await new MatchMentionsOperation(provider).MatchAsync(Request, Ct);

        var request = Assert.IsType<StructuredCompletionRequest>(provider.LastRequest);
        foreach (var condition in Request.Conditions)
        {
            Assert.Contains(condition.Id, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(condition.Text, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(condition.Step, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(condition.Source, request.UserContent, StringComparison.Ordinal);
        }

        foreach (var mention in Request.Mentions)
        {
            Assert.Contains(mention.Id, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(mention.Author, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(mention.Text, request.UserContent, StringComparison.Ordinal);
            Assert.Contains(mention.Source, request.UserContent, StringComparison.Ordinal);
        }

        Assert.Contains("2026-11-06T10:15:00+01:00", request.UserContent, StringComparison.Ordinal);
        Assert.Contains("matches", request.JsonSchema, StringComparison.Ordinal);
        Assert.Contains("evidence_quote", request.JsonSchema, StringComparison.Ordinal);
    }

    public static TheoryData<string> Unchecked => new()
    {
        // A condition the call did not send.
        Answer(("c9", "m1", "Added the three files")),

        // A mention the call did not send.
        Answer(("c1", "m9", "Added the three files")),

        // Words that are in no mention.
        Answer(("c1", "m1", "the files are merged")),

        // Words of another mention than the one the match names.
        Answer(("c1", "m1", "not yet, the ADR needs one more review")),

        // A property the schema does not have.
        "{\"matches\":[{\"condition_id\":\"c1\",\"mention_id\":\"m1\",\"evidence_quote\":\"Added the three files\",\"confidence\":0.9}]}",

        // Not JSON.
        "matches: c1 m1",
    };

    // A null match, alone or beside a good one, is malformed output: retried, then given up, every
    // call recorded, and never an exception.
    [Theory]
    [InlineData("{\"matches\":[null]}")]
    [InlineData("{\"matches\":[{\"condition_id\":\"c1\",\"mention_id\":\"m1\",\"evidence_quote\":\"Added the three files\"},null]}")]
    public async Task A_null_match_is_malformed_retried_twice_then_given_up_with_every_call_recorded(string answer)
    {
        var provider = new SequenceProvider(SequenceProvider.Ok(answer));

        var outcome = await new MatchMentionsOperation(provider).MatchAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Null(outcome.Matches);
        Assert.Equal(3, provider.Calls);
        Assert.Equal(3, outcome.Calls.Count);
        Assert.All(outcome.Calls, c => Assert.Equal(ExtractionStatus.Malformed, c.Outcome));
    }

    [Theory]
    [MemberData(nameof(Unchecked))]
    public async Task An_answer_that_names_an_id_not_sent_or_quotes_words_not_in_its_mention_is_malformed_retried_twice_then_given_up(string answer)
    {
        var provider = new SequenceProvider(SequenceProvider.Ok(answer));

        var outcome = await new MatchMentionsOperation(provider).MatchAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Null(outcome.Matches);
        Assert.Equal(3, provider.Calls);
        Assert.Equal(3, outcome.Calls.Count);
        Assert.All(outcome.Calls, c => Assert.Equal(ExtractionStatus.Malformed, c.Outcome));
    }

    [Fact]
    public async Task A_quote_found_ignoring_case_is_kept_with_the_mentions_own_characters()
    {
        var outcome = await new MatchMentionsOperation(FakeProvider.Answering(Answer(("c1", "m1", "added the three files"))))
            .MatchAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal("Added the three files", Assert.Single(outcome.Matches!).EvidenceQuote);
    }

    [Theory]
    [InlineData(CompletionOutcome.Truncated)]
    [InlineData(CompletionOutcome.Refused)]
    public async Task Bad_output_is_retried_and_a_later_good_answer_wins(CompletionOutcome bad)
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(bad), SequenceProvider.Ok(Answer(("c1", "m1", "Added the three files"))));

        var outcome = await new MatchMentionsOperation(provider).MatchAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal(2, provider.Calls);
        Assert.Equal(2, outcome.Calls.Count);
    }

    [Fact]
    public async Task An_unreachable_provider_is_not_retried_here_and_is_one_call()
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(CompletionOutcome.Unavailable));

        var outcome = await new MatchMentionsOperation(provider).MatchAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Unavailable, outcome.Status);
        Assert.Null(outcome.Matches);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(ExtractionStatus.Unavailable, Assert.Single(outcome.Calls).Outcome);
    }
}
