using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loom.Core.Extraction;
using Loom.Core.Mentions;

namespace Loom.Llm.Operations.MatchMentions;

/// <summary>
/// The match operation: one call checks every condition bound to mentions left to check
/// against every mention left to check, written once over the provider interface. Every answer is checked by code: a match
/// naming a condition or a mention that was not sent, or quoting words not found in its own mention, is malformed output,
/// retried like any bad output.
/// </summary>
/// <param name="provider">The structured completion provider.</param>
/// <param name="retries">
/// How many times truncated, refused or malformed output is asked again before giving up (default 2). An
/// unreachable provider is not retried here.
/// </param>
public sealed class MatchMentionsOperation(IStructuredCompletionProvider provider, int retries = 2) : IMatchMentionsOperation
{
    /// <summary>The retry bound this operation was built with.</summary>
    public int Retries { get; } = retries >= 0 ? retries : throw new ArgumentOutOfRangeException(nameof(retries));

    private const string SchemaName = "loom_mention_match";

    /// <summary>The embedded prompt.</summary>
    public static string Prompt { get; } = ReadEmbedded("prompt.md");

    /// <summary>The embedded JSON schema the answer must match.</summary>
    public static string Schema { get; } = ReadEmbedded("schema.json");

    /// <summary>
    /// SHA-256 of the prompt followed by the schema, lowercase hex, as the extract operation's own: returned with
    /// every outcome and written in every evaluation result file.
    /// </summary>
    public static string PromptVersion { get; } =
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Prompt + Schema)));

    // Strict reading: a missing or extra property, or a null where the types allow none, is a schema mismatch, hence
    // malformed output.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public async Task<MentionMatchOutcome> MatchAsync(MentionMatchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Every attempt is one provider call, returned with the outcome whatever the attempt gave. A cancellation
        // throws, so the attempts already answered are lost with it, as for the extraction.
        var calls = new List<ProviderCall>();
        var outcome = await AttemptAsync(request, calls, cancellationToken).ConfigureAwait(false);
        for (var retry = 0; retry < Retries && IsBadOutput(outcome.Status); retry++)
        {
            outcome = await AttemptAsync(request, calls, cancellationToken).ConfigureAwait(false);
        }

        return outcome with { Calls = [.. calls] };
    }

    /// <summary>
    /// The text one call sends: each condition with its id, its step and the source it was planned from, then each mention
    /// with its id, author, time and source, its text on the lines after, exactly as kept, so that a quote can be found in it.
    /// </summary>
    public static string UserContent(MentionMatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = new StringBuilder("Conditions:\n");
        foreach (var condition in request.Conditions)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n[{condition.Id}] {condition.Text}\n")
                .Append(CultureInfo.InvariantCulture, $"Step waiting on it: {condition.Step}\n")
                .Append(CultureInfo.InvariantCulture, $"Planned from: {condition.Source}\n");
        }

        text.Append("\nMentions:\n");
        foreach (var mention in request.Mentions)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n[{mention.Id}] {mention.Author}, {mention.WrittenAt:yyyy-MM-ddTHH:mm:sszzz} ({mention.WrittenAt.DayOfWeek}), on {mention.Source}:\n")
                .Append(mention.Text)
                .Append('\n');
        }

        return text.ToString();
    }

    private static bool IsBadOutput(ExtractionStatus status) =>
        status is ExtractionStatus.Truncated or ExtractionStatus.Refused or ExtractionStatus.Malformed;

    private async Task<MentionMatchOutcome> AttemptAsync(MentionMatchRequest request, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var completion = await provider.CompleteAsync(
            new StructuredCompletionRequest(SchemaName, Prompt, UserContent(request), Schema),
            cancellationToken).ConfigureAwait(false);

        var outcome = completion.Outcome switch
        {
            CompletionOutcome.Ok => Parse(request, completion.Json, completion.Model),
            CompletionOutcome.Truncated => Failed(ExtractionStatus.Truncated, completion.Detail),
            CompletionOutcome.Refused => Failed(ExtractionStatus.Refused, completion.Detail),
            CompletionOutcome.Unavailable => Failed(ExtractionStatus.Unavailable, completion.Detail),
            _ => throw new InvalidOperationException($"Unknown completion outcome {completion.Outcome}."),
        };

        var usage = completion.Usage;
        calls.Add(new ProviderCall(
            provider.Name, provider.Billing, outcome.Status, completion.Model,
            usage?.InputTokens, usage?.CacheReadTokens, usage?.CacheWriteTokens, usage?.OutputTokens, usage?.CostUsd));
        return outcome;
    }

    // Every id must be one the call sent, and every quote must be found in the text of the mention its match names: found as written, or ignoring case and then kept with the mention's own characters, since models change the case
    // of a word they quote from mid-sentence.
    private static MentionMatchOutcome Parse(MentionMatchRequest request, string? json, string? model)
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

        if (answer is null)
        {
            return Failed(ExtractionStatus.Malformed, "null answer");
        }

        if (AnswerLists.NullEntry(answer.Matches, "matches") is { } nullEntry)
        {
            return Failed(ExtractionStatus.Malformed, nullEntry);
        }

        var conditions = request.Conditions.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var mentions = request.Mentions.ToDictionary(m => m.Id, m => m.Text, StringComparer.Ordinal);
        var matches = new List<MentionMatch>();
        foreach (var match in answer.Matches)
        {
            if (!conditions.Contains(match.ConditionId))
            {
                return Failed(ExtractionStatus.Malformed, $"the condition {match.ConditionId} was not sent");
            }

            if (!mentions.TryGetValue(match.MentionId, out var text))
            {
                return Failed(ExtractionStatus.Malformed, $"the mention {match.MentionId} was not sent");
            }

            if (Verbatim(text, match.EvidenceQuote) is not { } quote)
            {
                return Failed(ExtractionStatus.Malformed, $"the quote of the match of {match.ConditionId} and {match.MentionId} is not in that mention");
            }

            matches.Add(new MentionMatch(match.ConditionId, match.MentionId, quote));
        }

        return new MentionMatchOutcome(ExtractionStatus.Ok, matches, PromptVersion, null, model);
    }

    private static string? Verbatim(string text, string quote)
    {
        if (string.IsNullOrWhiteSpace(quote))
        {
            return null;
        }

        var at = text.IndexOf(quote, StringComparison.Ordinal);
        if (at < 0)
        {
            at = text.IndexOf(quote, StringComparison.OrdinalIgnoreCase);
        }

        return at < 0 ? null : text.Substring(at, quote.Length);
    }

    private static MentionMatchOutcome Failed(ExtractionStatus status, string? detail) => new(status, null, PromptVersion, detail);

    // Line endings are normalised so that the prompt version depends on the content, not on the checkout.
    private static string ReadEmbedded(string fileName)
    {
        var name = $"Loom.Llm.Operations.MatchMentions.{fileName}";
        using var stream = typeof(MatchMentionsOperation).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private sealed record Answer(IReadOnlyList<AnswerMatch> Matches);

    private sealed record AnswerMatch(string ConditionId, string MentionId, string EvidenceQuote);
}
