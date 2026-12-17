using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Loom.Core.Extraction;

namespace Loom.Llm.Operations.Extract;

/// <summary>
/// The extract operation: one prompt for every source kind, written once over the provider
/// interface. Every answer is checked by code; a failed check is malformed output.
/// </summary>
/// <param name="provider">The structured completion provider.</param>
/// <param name="retries">
/// How many times truncated, refused or malformed output is asked again before giving up (default 2).
/// An unreachable provider is not retried here: the SDK already retried the transport.
/// </param>
public sealed class ExtractOperation(IStructuredCompletionProvider provider, int retries = 2) : IExtractOperation
{
    /// <summary>The retry bound this operation was built with.</summary>
    public int Retries { get; } = retries >= 0 ? retries : throw new ArgumentOutOfRangeException(nameof(retries));

    private const string SchemaName = "loom_extraction";
    private const string UserPlaceholder = "{USER}";

    /// <summary>The embedded prompt, with the <c>{USER}</c> placeholder still in it.</summary>
    public static string PromptTemplate { get; } = ReadEmbedded("prompt.md");

    /// <summary>The embedded JSON schema the answer must match.</summary>
    public static string Schema { get; } = ReadEmbedded("schema.json");

    // The shared schema with a required "decisions" property: the transcript's. Built here from the shared one, so
    // that the two cannot differ by more than the decisions.
    private static readonly string TranscriptSchema = WithDecisions(Schema, ReadEmbedded("decisions.json"));

    /// <summary>
    /// The JSON schema the answer for <paramref name="kind"/> must match: <see cref="Schema"/> for every kind but a transcript,
    /// which also asks for <c>decisions: [{text, quote}]</c>.
    /// </summary>
    public static string SchemaFor(SourceKind kind) => kind == SourceKind.Transcript ? TranscriptSchema : Schema;

    /// <summary>
    /// SHA-256 of the prompt followed by the shared schema and the transcript's, lowercase hex. Stored with every result: a
    /// change to either schema is a new version, as a change to the prompt is.
    /// </summary>
    public static string PromptVersion { get; } =
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PromptTemplate + Schema + TranscriptSchema)));

    // Strict reading: an unknown enum value, a missing or extra property, or a null where the
    // types do not allow one is a schema mismatch, hence malformed output. Decisions are not in the schema of these kinds, so
    // an answer that carries them is malformed too.
    private static readonly JsonSerializerOptions Json = Strict(WithoutDecisions);

    // A transcript's answer must carry its decisions, as it carries every other property of its schema.
    private static readonly JsonSerializerOptions TranscriptJson = Strict(RequireDecisions);

    private static JsonSerializerOptions Strict(Action<JsonTypeInfo> decisions) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RequireOwnerStated, decisions } },
    };

    // The owner flag has a default in the core, so that an answer stored before it existed reads back as stated.
    // An answer from the provider must state it, as it states every other property of the schema.
    private static void RequireOwnerStated(JsonTypeInfo info)
    {
        if (info.Type != typeof(ExtractedStep))
        {
            return;
        }

        foreach (var property in info.Properties.Where(p => p.Name == "owner_stated"))
        {
            property.IsRequired = true;
        }
    }

    // The decisions have a default in the core, empty, so that every other kind's answer and every answer stored before them
    // read back with none.
    private static void RequireDecisions(JsonTypeInfo info)
    {
        foreach (var property in DecisionsOf(info))
        {
            property.IsRequired = true;
        }
    }

    private static void WithoutDecisions(JsonTypeInfo info)
    {
        foreach (var property in DecisionsOf(info))
        {
            info.Properties.Remove(property);
        }
    }

    private static List<JsonPropertyInfo> DecisionsOf(JsonTypeInfo info) =>
        info.Type == typeof(ExtractionResult) ? [.. info.Properties.Where(p => p.Name == "decisions")] : [];

    private static string WithDecisions(string schema, string decisions)
    {
        var shared = JsonNode.Parse(schema)!.AsObject();
        shared["properties"]!.AsObject()["decisions"] = JsonNode.Parse(decisions);
        shared["required"]!.AsArray().Add("decisions");
        return shared.ToJsonString();
    }

    public async Task<ExtractionOutcome> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Every attempt is one provider call, returned with the outcome whatever the attempt gave. A cancellation
        // throws, so the attempts already answered are lost with it: a known limit.
        var calls = new List<ProviderCall>();
        var outcome = await AttemptAsync(request, calls, cancellationToken).ConfigureAwait(false);
        for (var retry = 0; retry < Retries && IsBadOutput(outcome.Status); retry++)
        {
            outcome = await AttemptAsync(request, calls, cancellationToken).ConfigureAwait(false);
        }

        return outcome with { Calls = [.. calls] };
    }

    private static bool IsBadOutput(ExtractionStatus status) =>
        status is ExtractionStatus.Truncated or ExtractionStatus.Refused or ExtractionStatus.Malformed;

    private async Task<ExtractionOutcome> AttemptAsync(ExtractionRequest request, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var completion = await provider.CompleteAsync(
            new StructuredCompletionRequest(
                SchemaName,
                PromptTemplate.Replace(UserPlaceholder, request.UserName, StringComparison.Ordinal),
                UserContent(request),
                SchemaFor(request.SourceKind)),
            cancellationToken).ConfigureAwait(false);

        var outcome = completion.Outcome switch
        {
            CompletionOutcome.Ok => Parse(completion.Json, completion.Model, request.SourceKind == SourceKind.Transcript ? TranscriptJson : Json),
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

    private static string UserContent(ExtractionRequest r) => string.Create(CultureInfo.InvariantCulture,
        $"Source kind: {JsonNamingPolicy.SnakeCaseLower.ConvertName(r.SourceKind.ToString())}\n"
        + $"Source timestamp: {r.Timestamp:yyyy-MM-ddTHH:mm:sszzz} ({r.Timestamp.DayOfWeek})\n"
        + $"Context: {r.Context}\n\n--- SOURCE TEXT ---\n{r.Text}\n--- END ---");

    private static ExtractionOutcome Parse(string? json, string? model, JsonSerializerOptions options)
    {
        if (string.IsNullOrEmpty(json))
        {
            return Failed(ExtractionStatus.Malformed, "empty answer");
        }

        ExtractionResult? result;
        try
        {
            result = JsonSerializer.Deserialize<ExtractionResult>(json, options);
        }
        catch (JsonException ex)
        {
            return Failed(ExtractionStatus.Malformed, ex.Message);
        }

        if (result is null)
        {
            return Failed(ExtractionStatus.Malformed, "null answer");
        }

        if ((AnswerLists.NullEntry(result.Steps, "steps")
            ?? AnswerLists.NullEntry(result.Suggestions, "suggestions")
            ?? AnswerLists.NullEntry(result.CommitmentsByOthers, "commitments_by_others")
            ?? AnswerLists.NullEntry(result.Decisions, "decisions")) is { } nullEntry)
        {
            return Failed(ExtractionStatus.Malformed, nullEntry);
        }

        foreach (var step in result.Steps)
        {
            if ((AnswerLists.NullEntry(step.Conditions, "steps.conditions")
                ?? AnswerLists.NullEntry(step.References, "steps.references")) is { } nullStepEntry)
            {
                return Failed(ExtractionStatus.Malformed, nullStepEntry);
            }
        }

        return new ExtractionOutcome(ExtractionStatus.Ok, result, PromptVersion, null, model);
    }

    private static ExtractionOutcome Failed(ExtractionStatus status, string? detail) =>
        new(status, null, PromptVersion, detail);

    // Line endings are normalised so that the prompt version depends on the content, not on the checkout.
    private static string ReadEmbedded(string fileName)
    {
        var name = $"Loom.Llm.Operations.Extract.{fileName}";
        using var stream = typeof(ExtractOperation).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
