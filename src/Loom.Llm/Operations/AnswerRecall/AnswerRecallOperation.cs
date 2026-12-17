using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;

namespace Loom.Llm.Operations.AnswerRecall;

/// <summary>
/// The Answer recall operation: one call reads a question, the passages a search of meeting
/// memory found with their ids <c>P1</c>, <c>P2</c>, ..., and the decisions of their meetings with their ids <c>D1</c>, ...,
/// and answers <c>{covered, findings: [{passage_id, decision, quote, superseded}]}</c>, written once over the provider
/// interface. Every answer is checked by code: a finding naming a passage that was
/// not sent, a quote that is blank or not in its own passage, <c>covered</c> disagreeing with the findings, or a finding
/// marked superseded while no finding comes from a meeting that started later, is malformed output, retried like any bad
/// output. The findings come latest meeting first, by code, whatever the model's order.
/// </summary>
/// <param name="provider">The structured completion provider.</param>
/// <param name="retries">How many times truncated, refused or malformed output is asked again before giving up (default 2).</param>
public sealed class AnswerRecallOperation(IStructuredCompletionProvider provider, int retries = 2) : IAnswerRecallOperation
{
    private const string SchemaName = "loom_answer_recall";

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
    // malformed output.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public async Task<RecallOutcome> AnswerAsync(RecallRequest request, CancellationToken cancellationToken)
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

    /// <summary>
    /// The text one call sends: the question, then each meeting in the request's order (latest first) with its subject and
    /// start, its passages with their ids, speakers and offsets, each passage's text on its own line exactly as kept so that a
    /// quote can be found in it, then the decisions recorded from that meeting with their ids, quotes and passages.
    /// </summary>
    public static string UserContent(RecallRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var text = new StringBuilder("Question: ").Append(request.Question).Append('\n');
        var meetings = request.Passages.Select(p => (p.Meeting, p.Start))
            .Concat(request.Decisions.Select(d => (d.Meeting, d.Start)))
            .Distinct()
            .ToList();
        foreach (var (meeting, start) in meetings)
        {
            text.Append(CultureInfo.InvariantCulture, $"\nMeeting \"{meeting}\", started {start:yyyy-MM-dd HH:mm} ({start.DayOfWeek}, UTC{start:zzz})\n");
            var passages = request.Passages.Where(p => p.Meeting == meeting && p.Start == start).ToList();
            if (passages.Count > 0)
            {
                text.Append("Passages:\n");
                foreach (var passage in passages)
                {
                    var at = passage.Offset is { } offset
                        ? string.Create(CultureInfo.InvariantCulture, $" at {offset:hh\\:mm\\:ss}")
                        : string.Empty;
                    text.Append(CultureInfo.InvariantCulture, $"[{passage.Id}] {passage.Speaker}{at}:\n")
                        .Append(passage.Text)
                        .Append('\n');
                }
            }

            var decisions = request.Decisions.Where(d => d.Meeting == meeting && d.Start == start).ToList();
            if (decisions.Count > 0)
            {
                text.Append("Decisions recorded from this meeting:\n");
                foreach (var decision in decisions)
                {
                    text.Append(CultureInfo.InvariantCulture, $"[{decision.Id}] {decision.Text} (supported in {decision.PassageId} by: \"{decision.Quote}\")\n");
                }
            }
        }

        return text.ToString();
    }

    private static bool IsBadOutput(ExtractionStatus status) =>
        status is ExtractionStatus.Truncated or ExtractionStatus.Refused or ExtractionStatus.Malformed;

    private async Task<RecallOutcome> AttemptAsync(RecallRequest request, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var completion = await Provider.CompleteAsync(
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
            Provider.Name, Provider.Billing, outcome.Status, completion.Model,
            usage?.InputTokens, usage?.CacheReadTokens, usage?.CacheWriteTokens, usage?.OutputTokens, usage?.CostUsd));
        return outcome;
    }

    // The checks, in the order an answer is read: each finding's passage
    // and quote, then covered against the findings, then the superseded marks against the meetings' starts.
    private static RecallOutcome Parse(RecallRequest request, string? json, string? model)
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

        if (AnswerLists.NullEntry(answer.Findings, "findings") is { } nullEntry)
        {
            return Failed(ExtractionStatus.Malformed, nullEntry);
        }

        // Only a passage's id is one a finding may name: a decision's id is not.
        var passages = request.Passages.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var findings = new List<(RecallFindingAnswer Finding, DateTimeOffset Start)>();
        foreach (var finding in answer.Findings)
        {
            if (!passages.TryGetValue(finding.PassageId, out var passage))
            {
                return Failed(ExtractionStatus.Malformed, $"the passage {finding.PassageId} was not sent");
            }

            if (Verbatim(passage.Text, finding.Quote) is not { } quote)
            {
                return Failed(ExtractionStatus.Malformed, $"the quote of the finding at {finding.PassageId} is not in that passage");
            }

            findings.Add((new RecallFindingAnswer(passage.Id, finding.Decision, quote, finding.Superseded), passage.Start));
        }

        if (answer.Covered != findings.Count > 0)
        {
            return Failed(ExtractionStatus.Malformed, answer.Covered ? "covered with no finding" : "not covered with findings");
        }

        // Superseded only by a finding of a meeting that started strictly later, compared as instants.
        foreach (var (finding, start) in findings.Where(f => f.Finding.Superseded))
        {
            if (!findings.Any(other => other.Start > start))
            {
                return Failed(
                    ExtractionStatus.Malformed,
                    $"the finding at {finding.PassageId} is superseded while no finding comes from a later meeting");
            }
        }

        // Latest meeting first, by a stable sort: within one meeting the model's order is kept.
        List<RecallFindingAnswer> ordered = [.. findings.OrderByDescending(f => f.Start.UtcTicks).Select(f => f.Finding)];
        return new RecallOutcome(ExtractionStatus.Ok, answer.Covered, ordered, PromptVersion, null, model);
    }

    // Found as written, or ignoring case and then kept with the passage's own characters, since models change the case of a
    // word they quote from mid-sentence; a blank quote supports nothing; no space is trimmed.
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

    private static RecallOutcome Failed(ExtractionStatus status, string? detail) => new(status, null, null, PromptVersion, detail);

    // Line endings are normalised so that the prompt version depends on the content, not on the checkout.
    private static string ReadEmbedded(string fileName)
    {
        var name = $"Loom.Llm.Operations.AnswerRecall.{fileName}";
        using var stream = typeof(AnswerRecallOperation).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private sealed record Answer(bool Covered, IReadOnlyList<AnswerFinding> Findings);

    private sealed record AnswerFinding(string PassageId, string Decision, string Quote, bool Superseded);
}
