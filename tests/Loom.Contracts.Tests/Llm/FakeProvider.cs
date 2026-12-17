using System.Text;
using Loom.Core.Extraction;
using Loom.Llm;

namespace Loom.Contracts.Tests.Llm;

/// <summary>A provider that answers every call with one canned response and keeps the last request.</summary>
internal sealed class FakeProvider(StructuredCompletionResponse response) : IStructuredCompletionProvider
{
    public string Name => "Fake";

    public ProviderBilling Billing => ProviderBilling.PerToken;

    public StructuredCompletionRequest? LastRequest { get; private set; }

    public static FakeProvider Answering(string json) =>
        new(new StructuredCompletionResponse(CompletionOutcome.Ok, json, new CompletionUsage(1, 0, 0, 1), "fake-model", null));

    public static FakeProvider Failing(CompletionOutcome outcome) =>
        new(new StructuredCompletionResponse(outcome, null, null, null, "canned failure"));

    public Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken)
    {
        LastRequest = request;
        return Task.FromResult(response);
    }
}

/// <summary>A provider that answers calls with the given responses in order, the last one repeating, and counts calls.</summary>
internal sealed class SequenceProvider(params StructuredCompletionResponse[] responses) : IStructuredCompletionProvider
{
    public string Name { get; init; } = "Fake";

    public ProviderBilling Billing { get; init; } = ProviderBilling.PerToken;

    public int Calls { get; private set; }

    public static StructuredCompletionResponse Ok(string json) =>
        new(CompletionOutcome.Ok, json, new CompletionUsage(1, 0, 0, 1), "fake-model", null);

    public static StructuredCompletionResponse Failed(CompletionOutcome outcome) =>
        new(outcome, null, null, null, "canned failure");

    public Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken)
    {
        var response = responses[Math.Min(Calls, responses.Length - 1)];
        Calls++;
        return Task.FromResult(response);
    }
}

internal static class Fixture
{
    public static string Read(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Llm", "Fixtures", name), Encoding.UTF8);
}
