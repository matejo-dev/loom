using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Loom.Core.Extraction;

namespace Loom.Llm.AnthropicApi;

/// <summary>
/// Structured completion on the Anthropic Messages API through the official <c>Anthropic</c> package:
/// the schema sent as structured output (<c>output_config.format</c>). Transport retries are the SDK's; the
/// retry of a failed call belongs to the operation layer.
/// </summary>
public sealed class AnthropicProvider : IStructuredCompletionProvider, IDisposable
{
    // An extraction answer is a few thousand tokens at most; this keeps a non-streaming call well within the SDK's
    // HTTP timeout while leaving room, so that a cut answer means a runaway, reported as truncated.
    private const int MaxTokens = 16000;

    private readonly string _model;
    private readonly string? _pinnedModel;
    private readonly IAnthropicClient _client;

    /// <param name="model">The model id, e.g. <c>claude-haiku-5-5</c>.</param>
    /// <param name="apiKey">The API key.</param>
    /// <param name="pinnedModel">
    /// The model the response must report. An answer from any other model is unavailable, not ok. Null
    /// checks nothing, which only the evaluation tool does.
    /// </param>
    public AnthropicProvider(string model, string apiKey, string? pinnedModel = null)
        : this(model, apiKey, pinnedModel, httpClient: null, maxRetries: null)
    {
    }

    // The HTTP client is replaceable so that a test can feed recorded responses; retries can be turned off there.
    internal AnthropicProvider(string model, string apiKey, string? pinnedModel, HttpClient? httpClient, int? maxRetries)
    {
        _model = model;
        _pinnedModel = pinnedModel;
        _client = httpClient is null
            ? new AnthropicClient { ApiKey = apiKey }
            : new AnthropicClient { ApiKey = apiKey, HttpClient = httpClient };
        if (maxRetries is { } retries)
        {
            _client = _client.WithOptions(options => options with { MaxRetries = retries });
        }
    }

    public string Name => "Anthropic";

    public ProviderBilling Billing => ProviderBilling.PerToken;

    public async Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var parameters = new MessageCreateParams
        {
            Model = _model,
            MaxTokens = MaxTokens,
            System = request.SystemPrompt,
            Messages = [new UserMessageParam { Content = request.UserContent }],
            OutputConfig = new OutputConfig { Format = new JsonOutputFormat { Schema = SchemaOf(request.JsonSchema) } },
        };

        Message message;
        try
        {
            message = await _client.Messages.Create(parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (AnthropicException ex)
        {
            // HTTP errors after the SDK's own retries, and transport failures, which the SDK wraps.
            return Failed(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return Failed(ex.Message);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed("network timeout: " + ex.Message);
        }

        var model = message.Model.Raw();
        var usage = message.Usage is { } u
            // The API reports its input apart from the cache reads and writes, and no cost.
            ? new CompletionUsage((int)u.InputTokens, (int?)u.CacheReadInputTokens, (int?)u.CacheCreationInputTokens, (int)u.OutputTokens)
            : null;

        // Checked before anything is used: an answer from an unmeasured model is not ok, whatever it says.
        if (_pinnedModel is not null && !string.Equals(model, _pinnedModel, StringComparison.Ordinal))
        {
            return new StructuredCompletionResponse(CompletionOutcome.Unavailable, null, usage, model,
                $"the API answered with model {model}, but loom is pinned to {_pinnedModel}");
        }

        var text = string.Concat(message.Content.Select(block => block.Value).OfType<TextBlock>().Select(block => block.Text));
        return message.StopReason?.Raw() switch
        {
            "max_tokens" => new StructuredCompletionResponse(CompletionOutcome.Truncated, null, usage, model, "stop reason: max_tokens"),
            "refusal" => new StructuredCompletionResponse(CompletionOutcome.Refused, null, usage, model,
                message.StopDetails?.Explanation ?? "stop reason: refusal"),
            _ => new StructuredCompletionResponse(CompletionOutcome.Ok, text, usage, model, null),
        };
    }

    private static Dictionary<string, JsonElement> SchemaOf(string jsonSchema)
    {
        using var document = JsonDocument.Parse(jsonSchema);
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
    }

    public void Dispose() => (_client as IDisposable)?.Dispose();

    private static StructuredCompletionResponse Failed(string detail) =>
        new(CompletionOutcome.Unavailable, null, null, null, detail);
}
