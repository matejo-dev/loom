using Loom.Core.Extraction;
using Loom.Llm;
using Loom.Llm.Operations.Extract;

namespace Loom.Contracts.Tests.Llm;

/// <summary>The extract operation maps provider responses to typed outcomes.</summary>
public class ExtractOperationTests
{
    private static readonly string Source = Fixture.Read("extract-source.txt");

    // A Wednesday, so that "by Friday" is 2026-11-06.
    private static readonly ExtractionRequest Request = new(
        SourceKind.PrReview,
        new DateTimeOffset(2026, 11, 4, 9, 0, 0, TimeSpan.FromHours(1)),
        "PR 1234 'Split the export job'. Author: Dario Conti.",
        Source,
        "Dario Conti");

    [Fact]
    public async Task An_ok_response_becomes_the_typed_result()
    {
        var outcome = await new ExtractOperation(FakeProvider.Answering(Fixture.Read("extract-ok.json")))
            .ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        var result = Assert.IsType<ExtractionResult>(outcome.Result);
        var step = Assert.Single(result.Steps);
        Assert.Equal(ExtractedAction.Remind, step.Action);
        Assert.Equal(ExtractedTrigger.Time, step.Trigger);
        Assert.Equal(new DateOnly(2026, 11, 6), step.DueDate);
        Assert.Equal("Luca Moretti", Assert.Single(result.CommitmentsByOthers).Person);
        Assert.Equal(ExtractOperation.PromptVersion, outcome.PromptVersion);
    }

    [Fact]
    public async Task An_ok_outcome_carries_the_model_the_service_reported()
    {
        var outcome = await new ExtractOperation(FakeProvider.Answering(Fixture.Read("extract-ok.json")))
            .ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal("fake-model", outcome.Model);
    }

    [Theory]
    [InlineData(CompletionOutcome.Truncated, ExtractionStatus.Truncated)]
    [InlineData(CompletionOutcome.Refused, ExtractionStatus.Refused)]
    [InlineData(CompletionOutcome.Unavailable, ExtractionStatus.Unavailable)]
    public async Task A_failed_completion_yields_its_status_and_no_result(CompletionOutcome completion, ExtractionStatus expected)
    {
        var outcome = await new ExtractOperation(FakeProvider.Failing(completion))
            .ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(expected, outcome.Status);
        Assert.Null(outcome.Result);
    }

    [Fact]
    public async Task Json_that_does_not_parse_is_malformed()
    {
        var outcome = await new ExtractOperation(FakeProvider.Answering(Fixture.Read("extract-cut-off.txt")))
            .ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Null(outcome.Result);
    }

    [Fact]
    public async Task The_request_carries_the_user_the_source_metadata_and_the_schema()
    {
        var provider = FakeProvider.Answering(Fixture.Read("extract-ok.json"));

        await new ExtractOperation(provider).ExtractAsync(Request, TestContext.Current.CancellationToken);

        var sent = Assert.IsType<StructuredCompletionRequest>(provider.LastRequest);
        Assert.Contains("The user is **Dario Conti**", sent.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("{USER}", sent.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("Source kind: pr_review\n", sent.UserContent, StringComparison.Ordinal);
        Assert.Contains("Source timestamp: 2026-11-04T09:00:00+01:00 (Wednesday)\n", sent.UserContent, StringComparison.Ordinal);
        Assert.Contains("--- SOURCE TEXT ---\n" + Source + "\n--- END ---", sent.UserContent, StringComparison.Ordinal);
        Assert.Equal(ExtractOperation.Schema, sent.JsonSchema);
    }

    [Theory]
    [InlineData(CompletionOutcome.Truncated)]
    [InlineData(CompletionOutcome.Refused)]
    public async Task Bad_output_is_retried_and_a_later_good_answer_wins(CompletionOutcome bad)
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(bad), SequenceProvider.Ok(Fixture.Read("extract-cut-off.txt")), SequenceProvider.Ok(Fixture.Read("extract-ok.json")));

        var outcome = await new ExtractOperation(provider).ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal(3, provider.Calls);
    }

    // The annotations do not reach a list's elements, so a null inside any list of the answer is
    // checked by code and is malformed output, retried as every bad output is, each attempt recorded.
    public static TheoryData<SourceKind, string> NullInAList => new()
    {
        { SourceKind.PrReview, """{"steps":[null],"suggestions":[],"commitments_by_others":[]}""" },
        { SourceKind.PrReview, """{"steps":[],"suggestions":[null],"commitments_by_others":[]}""" },
        { SourceKind.PrReview, """{"steps":[],"suggestions":[],"commitments_by_others":[null]}""" },
        { SourceKind.PrReview, """{"steps":[{"action":"remind","trigger":"condition","conditions":[null],"references":[],"due_date":null,"description":"Check the export.","owner_stated":true}],"suggestions":[],"commitments_by_others":[]}""" },
        { SourceKind.PrReview, """{"steps":[{"action":"remind","trigger":"manual","conditions":[],"references":[null],"due_date":null,"description":"Check the export.","owner_stated":true}],"suggestions":[],"commitments_by_others":[]}""" },
        { SourceKind.Transcript, """{"steps":[],"suggestions":[],"commitments_by_others":[],"decisions":[null]}""" },
    };

    [Theory]
    [MemberData(nameof(NullInAList))]
    public async Task A_null_inside_any_list_of_the_answer_is_malformed_retried_twice_then_given_up_with_every_call_recorded(SourceKind kind, string answer)
    {
        var provider = new SequenceProvider(SequenceProvider.Ok(answer));

        var outcome = await new ExtractOperation(provider).ExtractAsync(Request with { SourceKind = kind }, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Null(outcome.Result);
        Assert.Equal(3, provider.Calls);
        Assert.Equal(3, outcome.Calls.Count);
        Assert.All(outcome.Calls, c => Assert.Equal(ExtractionStatus.Malformed, c.Outcome));
    }

    // Guard: empty lists, and a transcript's empty decisions, are an answer with nothing in it, not bad output.
    [Fact]
    public async Task Empty_lists_are_an_ok_answer_with_nothing_in_it()
    {
        var outcome = await new ExtractOperation(FakeProvider.Answering("""{"steps":[],"suggestions":[],"commitments_by_others":[],"decisions":[]}"""))
            .ExtractAsync(Request with { SourceKind = SourceKind.Transcript }, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Empty(outcome.Result!.Steps);
        Assert.Empty(outcome.Result.Decisions);
    }

    [Fact]
    public async Task Bad_output_is_retried_twice_by_default_then_given_up_with_the_last_status()
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(CompletionOutcome.Refused), SequenceProvider.Ok(Fixture.Read("extract-cut-off.txt")));

        var outcome = await new ExtractOperation(provider).ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Null(outcome.Result);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task The_number_of_retries_is_configurable()
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(CompletionOutcome.Truncated));

        var outcome = await new ExtractOperation(provider, retries: 0).ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Truncated, outcome.Status);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task An_unreachable_provider_is_not_retried_here_because_the_sdk_already_retried_the_transport()
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(CompletionOutcome.Unavailable), SequenceProvider.Ok(Fixture.Read("extract-ok.json")));

        var outcome = await new ExtractOperation(provider).ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Unavailable, outcome.Status);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Every_attempt_is_returned_as_a_provider_call_with_its_own_outcome_model_and_usage_retries_included()
    {
        var provider = new SequenceProvider(
            new StructuredCompletionResponse(CompletionOutcome.Truncated, null, new CompletionUsage(900, null, null, 16000), "model-a", "finish reason: length"),
            new StructuredCompletionResponse(CompletionOutcome.Ok, Fixture.Read("extract-cut-off.txt"), new CompletionUsage(300, 600, null, 40), "model-a", null),
            new StructuredCompletionResponse(CompletionOutcome.Ok, Fixture.Read("extract-ok.json"), new CompletionUsage(6, 687, 1452, 876, 0.03), "model-b", null))
        {
            Name = "ClaudeSubscription",
            Billing = ProviderBilling.Plan,
        };

        var outcome = await new ExtractOperation(provider).ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Ok, outcome.Status);
        Assert.Equal(
            [
                new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Truncated, "model-a", 900, null, null, 16000, null),
                new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Malformed, "model-a", 300, 600, null, 40, null),
                new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "model-b", 6, 687, 1452, 876, 0.03),
            ],
            outcome.Calls);
    }

    [Fact]
    public async Task An_extraction_given_up_after_its_retries_returns_every_attempt_it_made()
    {
        var provider = new SequenceProvider(SequenceProvider.Failed(CompletionOutcome.Refused), SequenceProvider.Ok(Fixture.Read("extract-cut-off.txt")));

        var outcome = await new ExtractOperation(provider).ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Malformed, outcome.Status);
        Assert.Equal(
            [ExtractionStatus.Refused, ExtractionStatus.Malformed, ExtractionStatus.Malformed],
            outcome.Calls.Select(c => c.Outcome));
    }

    [Fact]
    public async Task An_unreachable_provider_is_one_call_with_no_model_and_its_tokens_not_reported()
    {
        var outcome = await new ExtractOperation(FakeProvider.Failing(CompletionOutcome.Unavailable))
            .ExtractAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(
            [new ProviderCall("Fake", ProviderBilling.PerToken, ExtractionStatus.Unavailable, null, null, null, null, null, null)],
            outcome.Calls);
    }
}
