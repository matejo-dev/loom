using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Llm;
using Loom.Llm.Operations.RewriteQuestion;

namespace Loom.Contracts.Tests.Llm;

/// <summary>
/// The Rewrite question operation maps provider responses to typed outcomes: the request
/// is the question and the languages of meeting memory, never a passage; the answer is <c>{terms: [string]}</c>, returned as
/// the model wrote it (the core normalises it); it is malformed, and retried as every operation's bad output is,
/// when it has no term, more than 12, or a term of more than three words, words being what white space separates. Not the
/// prompt's quality: that is the recall set's retrieval.
/// </summary>
public class RewriteQuestionOperationTests
{
    private static readonly RewriteRequest Request = new("Cosa abbiamo deciso sulla conservazione dei dati?", ["English", "Italian"]);

    private static string Answer(params string[] terms) =>
        "{\"terms\":[" + string.Join(",", terms.Select(t => $"\"{t}\"")) + "]}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_ok_response_becomes_the_terms_as_written_with_one_provider_call()
    {
        var outcome = await new RewriteQuestionOperation(FakeProvider.Answering(Answer("Data Retention", "retention", "conservazione dei dati")))
            .RewriteAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal(["Data Retention", "retention", "conservazione dei dati"], outcome.Terms);
        Assert.Equal("fake-model", outcome.Model);
        Assert.Null(outcome.Detail);
        Assert.False(string.IsNullOrWhiteSpace(outcome.PromptVersion));
        var call = Assert.Single(outcome.Calls);
        Assert.Equal(("Fake", ExtractionStatus.Ok, "fake-model"), (call.Provider, call.Outcome, call.Model));
    }

    public static TheoryData<string[]> WithinBounds => new()
    {
        // Twelve terms, the most an answer may hold.
        { ["retention", "data retention", "conservazione", "export", "files", "ninety days", "novanta giorni", "policy", "archive", "archivio", "storage", "backup"] },

        // A phrase of three words; an elided article is part of its word, since white space separates words.
        { ["retention of exports", "dell'export policy review"] },

        // A blank term or one of stop words is not malformed: the core drops it.
        { ["retention", " ", "of the"] },
    };

    [Theory]
    [MemberData(nameof(WithinBounds))]
    public async Task Up_to_twelve_terms_each_of_up_to_three_words_are_ok(string[] terms)
    {
        var outcome = await new RewriteQuestionOperation(FakeProvider.Answering(Answer(terms))).RewriteAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal(terms, outcome.Terms);
    }

    [Fact]
    public async Task The_request_carries_the_question_and_the_languages_and_asks_for_terms()
    {
        var provider = FakeProvider.Answering(Answer("retention"));

        await new RewriteQuestionOperation(provider).RewriteAsync(Request, Ct);

        var request = Assert.IsType<StructuredCompletionRequest>(provider.LastRequest);
        Assert.Contains(Request.Question, request.UserContent, StringComparison.Ordinal);
        Assert.Contains("English", request.UserContent, StringComparison.Ordinal);
        Assert.Contains("Italian", request.UserContent, StringComparison.Ordinal);
        Assert.Contains("\"terms\"", request.JsonSchema, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(request.SystemPrompt));
    }

    // The rewrite never sees a passage: the request has no field that could carry one.
    [Fact]
    public void A_rewrite_request_holds_the_question_and_the_languages_and_nothing_of_meeting_memory()
    {
        Assert.Equal(
            ["Languages", "Question"],
            typeof(RewriteRequest).GetProperties().Select(p => p.Name).Where(n => n != "EqualityContract").Order(StringComparer.Ordinal));
    }

    public static TheoryData<string> Unchecked => new()
    {
        // No term.
        Answer(),

        // Thirteen terms.
        Answer("a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8", "a9", "a10", "a11", "a12", "a13"),

        // A term of four words, however short.
        Answer("retention", "retention of export files"),
        Answer("a b c d"),

        // A property the schema does not have, the terms missing, not an array of strings, or not JSON.
        "{\"terms\":[\"retention\"],\"language\":\"en\"}",
        "{}",
        "{\"terms\":\"retention\"}",
        "{\"terms\":[\"retention\",null]}",
        "terms: retention",
    };

    [Theory]
    [MemberData(nameof(Unchecked))]
    public async Task An_answer_that_fails_a_check_by_code_is_malformed_retried_twice_then_given_up(string answer)
    {
        var provider = new SequenceProvider(SequenceProvider.Ok(answer));

        var outcome = await new RewriteQuestionOperation(provider).RewriteAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Null(outcome.Terms);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Detail));
        Assert.Equal(3, provider.Calls);
        Assert.Equal(3, outcome.Calls.Count);
        Assert.All(outcome.Calls, c => Assert.Equal(ExtractionStatus.Malformed, c.Outcome));
    }

    [Theory]
    [InlineData(CompletionOutcome.Truncated)]
    [InlineData(CompletionOutcome.Refused)]
    public async Task Bad_output_is_retried_and_a_later_good_answer_wins(CompletionOutcome bad)
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(bad), SequenceProvider.Ok(Answer("retention")));

        var outcome = await new RewriteQuestionOperation(provider).RewriteAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal(["retention"], outcome.Terms);
        Assert.Equal(2, provider.Calls);
        Assert.Equal(2, outcome.Calls.Count);
    }

    [Fact]
    public async Task An_unreachable_provider_is_not_retried_here_and_is_one_call()
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(CompletionOutcome.Unavailable));

        var outcome = await new RewriteQuestionOperation(provider).RewriteAsync(Request, Ct);

        Assert.Equal(ExtractionStatus.Unavailable, outcome.Status);
        Assert.Null(outcome.Terms);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(ExtractionStatus.Unavailable, Assert.Single(outcome.Calls).Outcome);
    }
}
