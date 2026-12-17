using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;

namespace Loom.Llm.Operations.RewriteQuestion;

/// <summary>
/// The Rewrite question operation: one call reads a question and the languages of meeting
/// memory, and answers <c>{terms: [string]}</c>, the search terms a transcript would hold for it: the question's subject in
/// each language, its synonyms, and names as a transcript would spell them. Written once over the provider interface. Every
/// answer is checked by code: no term, more than 12, a null term, or a term of more
/// than three words, words being what white space separates, is malformed output, retried like any bad output.
/// The terms come back as the model wrote them: their normalisation is the core's. It never reads a passage.
/// </summary>
/// <param name="provider">The structured completion provider.</param>
/// <param name="retries">How many times truncated, refused or malformed output is asked again before giving up (default 2).</param>
public sealed class RewriteQuestionOperation(IStructuredCompletionProvider provider, int retries = 2) : IRewriteQuestionOperation
{
    private const string SchemaName = "loom_rewrite_question";

    /// <summary>The provider this operation calls.</summary>
    public IStructuredCompletionProvider Provider { get; } = provider ?? throw new ArgumentNullException(nameof(provider));

    /// <summary>The retry bound this operation was built with.</summary>
    public int Retries { get; } = retries >= 0 ? retries : throw new ArgumentOutOfRangeException(nameof(retries));

    /// <summary>The embedded prompt.</summary>
    public static string Prompt { get; } = ReadEmbedded("prompt.md");

    /// <summary>The embedded JSON schema the answer must match.</summary>
    public static string Schema { get; } = ReadEmbedded("schema.json");

    /// <summary>
    /// SHA-256 of the prompt followed by the schema, lowercase hex, as the other operations': returned with every
    /// outcome and written in every evaluation result file.
    /// </summary>
    public static string PromptVersion { get; } =
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Prompt + Schema)));

    // Strict reading: a missing or extra property, or a null where the types allow none, is a schema mismatch, hence
    // malformed output. A null inside the array is not one the annotations catch, so it is checked by code.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public async Task<RewriteOutcome> RewriteAsync(RewriteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Every attempt is one provider call, returned with the outcome whatever the attempt gave. A cancellation
        // throws, so the attempts already answered are lost with it, as for the other operations.
        var calls = new List<ProviderCall>();
        var outcome = await AttemptAsync(request, calls, cancellationToken).ConfigureAwait(false);
        for (var retry = 0; retry < Retries && IsBadOutput(outcome.Status); retry++)
        {
            outcome = await AttemptAsync(request, calls, cancellationToken).ConfigureAwait(false);
        }

        return outcome with { Calls = [.. calls] };
    }

    /// <summary>The text one call sends: the question as asked, then the languages the meetings were held in.</summary>
    public static string UserContent(RewriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new StringBuilder("Question: ").Append(request.Question).Append('\n')
            .Append("Languages of the meetings: ").Append(string.Join(", ", request.Languages)).Append('\n')
            .ToString();
    }

    private static bool IsBadOutput(ExtractionStatus status) =>
        status is ExtractionStatus.Truncated or ExtractionStatus.Refused or ExtractionStatus.Malformed;

    private async Task<RewriteOutcome> AttemptAsync(RewriteRequest request, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var completion = await Provider.CompleteAsync(
            new StructuredCompletionRequest(SchemaName, Prompt, UserContent(request), Schema),
            cancellationToken).ConfigureAwait(false);

        var outcome = completion.Outcome switch
        {
            CompletionOutcome.Ok => Parse(completion.Json, completion.Model),
            CompletionOutcome.Truncated => Failed(ExtractionStatus.Truncated, completion.Detail),
            CompletionOutcome.Refused => Failed(ExtractionStatus.Refused, completion.Detail),
            CompletionOutcome.Unavailable => Failed(ExtractionStatus.Unavailable, completion.Detail),
            _ => throw new InvalidOperationException($"Unknown completion outcome {completion.Outcome}."),
        };

        var usage = completion.Usage;
        calls.Add(new ProviderCall(
            Provider.Name, Provider.Billing, outcome.Status, completion.Model,
            usage?.InputTokens, usage?.CacheReadTokens, usage?.CacheWriteTokens, usage?.OutputTokens, usage?.CostUsd));
        return outcome;
    }

    // The checks: at least one term, at most MostTerms, none null, none
    // of more than MostWords words. A blank term or one of stop words passes: the core drops it.
    private static RewriteOutcome Parse(string? json, string? model)
    {
        if (string.IsNullOrEmpty(json))
        {
            return Failed(ExtractionStatus.Malformed, "empty answer");
        }

        Answer? answer;
        try
        {
            answer = JsonSerializer.Deserialize<Answer>(json, Json);
        }
        catch (JsonException ex)
        {
            return Failed(ExtractionStatus.Malformed, ex.Message);
        }

        if (answer?.Terms is not { } terms)
        {
            return Failed(ExtractionStatus.Malformed, "null answer");
        }

        if (AnswerLists.NullEntry(terms, "terms") is { } nullEntry)
        {
            return Failed(ExtractionStatus.Malformed, nullEntry);
        }

        if (terms.Count == 0)
        {
            return Failed(ExtractionStatus.Malformed, "no term");
        }

        if (terms.Count > RewriteOutcome.MostTerms)
        {
            return Failed(ExtractionStatus.Malformed, $"{terms.Count} terms, more than {RewriteOutcome.MostTerms}");
        }

        var checkedTerms = new List<string>(terms.Count);
        foreach (var term in terms)
        {
            if (term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > RewriteOutcome.MostWords)
            {
                return Failed(ExtractionStatus.Malformed, $"the term \"{term}\" has more than {RewriteOutcome.MostWords} words");
            }

            checkedTerms.Add(term);
        }

        return new RewriteOutcome(ExtractionStatus.Ok, checkedTerms, PromptVersion, null, model);
    }

    private static RewriteOutcome Failed(ExtractionStatus status, string? detail) => new(status, null, PromptVersion, detail);

    // Line endings are normalised so that the prompt version depends on the content, not on the checkout.
    private static string ReadEmbedded(string fileName)
    {
        var name = $"Loom.Llm.Operations.RewriteQuestion.{fileName}";
        using var stream = typeof(RewriteQuestionOperation).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private sealed record Answer(IReadOnlyList<string> Terms);
}
