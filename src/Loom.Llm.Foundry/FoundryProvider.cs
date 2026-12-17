using System.ClientModel;
using System.ClientModel.Primitives;
using Loom.Core.Extraction;
using OpenAI;
using OpenAI.Chat;

namespace Loom.Llm.Foundry;

/// <summary>
/// Structured completion on Microsoft Foundry through the <c>OpenAI</c> package against the Azure v1
/// endpoint (<c>https://&lt;resource&gt;.cognitiveservices.azure.com/openai/v1/</c>), API key, strict JSON schema.
/// Transport retries are the SDK's; the retry of a failed call belongs to the operation layer.
/// </summary>
public sealed class FoundryProvider : IStructuredCompletionProvider
{
    private readonly ChatClient _client;
    private readonly string? _pinnedModel;
    private readonly string? _reasoningEffort;

    /// <param name="resourceEndpoint">The resource URL, e.g. <c>https://my-resource.cognitiveservices.azure.com/</c>.</param>
    /// <param name="deployment">The deployment name, e.g. <c>gpt-5.4</c>.</param>
    /// <param name="apiKey">The resource's API key.</param>
    /// <param name="pinnedModel">
    /// The model version the deployment must answer with, e.g. <c>gpt-5.4-2026-03-05</c>. An answer from
    /// any other model is unavailable, not ok: its output was never measured by the evaluation. Null checks nothing,
    /// which only the evaluation tool does, since it records the model of every answer instead.
    /// </param>
    /// <param name="reasoningEffort">
    /// The <c>reasoning_effort</c> sent with every request (<c>none</c>, <c>low</c>, <c>medium</c>, <c>high</c>; which
    /// values a model accepts is the model's), or null to send none and get the model's default. The default differs
    /// by model: gpt-5.4 does not reason by default, gpt-6.1-terra does.
    /// </param>
    public FoundryProvider(Uri resourceEndpoint, string deployment, string apiKey, string? pinnedModel = null, string? reasoningEffort = null)
        : this(resourceEndpoint, deployment, apiKey, pinnedModel, transport: null, reasoningEffort)
    {
    }

    // The transport is replaceable so that a test can feed recorded HTTP responses.
    internal FoundryProvider(
        Uri resourceEndpoint, string deployment, string apiKey, string? pinnedModel, PipelineTransport? transport, string? reasoningEffort = null)
    {
        ArgumentNullException.ThrowIfNull(resourceEndpoint);
        _pinnedModel = pinnedModel;
        _reasoningEffort = string.IsNullOrEmpty(reasoningEffort) ? null : reasoningEffort;
        var options = new OpenAIClientOptions { Endpoint = new Uri(resourceEndpoint, "openai/v1/") };
        if (transport is not null)
        {
            options.Transport = transport;
        }

        _client = new ChatClient(deployment, new ApiKeyCredential(apiKey), options);
    }

    public string Name => "Foundry";

    public ProviderBilling Billing => ProviderBilling.PerToken;

    public async Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = new ChatCompletionOptions
        {
            ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(
                request.SchemaName, BinaryData.FromString(request.JsonSchema), jsonSchemaIsStrict: true),
        };
        if (_reasoningEffort is { } effort)
        {
            // NOTE: the SDK marks reasoning effort experimental (OPENAI001) in OpenAI 2.14.0; the wire field is the stable
            // reasoning_effort of chat completions. Revisit when the package is updated.
#pragma warning disable OPENAI001
            options.ReasoningEffortLevel = new ChatReasoningEffortLevel(effort);
#pragma warning restore OPENAI001
        }

        ChatMessage[] messages = [new SystemChatMessage(request.SystemPrompt), new UserChatMessage(request.UserContent)];

        ChatCompletion completion;
        try
        {
            completion = (await _client.CompleteChatAsync(messages, options, cancellationToken).ConfigureAwait(false)).Value;
        }
        catch (ClientResultException ex) when (IsInputContentFilter(ex))
        {
            return Failed(CompletionOutcome.Refused, "input blocked by the content filter");
        }
        catch (ClientResultException ex)
        {
            // HTTP errors after the SDK's own retries, and transport failures, which the SDK wraps.
            return Failed(CompletionOutcome.Unavailable, ex.Message);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(CompletionOutcome.Unavailable, "network timeout: " + ex.Message);
        }

        var usage = completion.Usage is { } u ? Usage(u) : null;
        var model = completion.Model;

        // Checked before anything is used: an answer from an unmeasured model is not ok, whatever it says.
        if (_pinnedModel is not null && !string.Equals(model, _pinnedModel, StringComparison.Ordinal))
        {
            return new StructuredCompletionResponse(
                CompletionOutcome.Unavailable, null, usage, model,
                $"the deployment answered with model {model}, but loom is pinned to {_pinnedModel}");
        }

        if (completion.Refusal is { Length: > 0 } || completion.FinishReason == ChatFinishReason.ContentFilter)
        {
            return new StructuredCompletionResponse(CompletionOutcome.Refused, null, usage, model, completion.Refusal ?? "output blocked by the content filter");
        }

        if (completion.FinishReason == ChatFinishReason.Length)
        {
            return new StructuredCompletionResponse(CompletionOutcome.Truncated, null, usage, model, "finish reason: length");
        }

        var json = completion.Content.Count > 0 ? completion.Content[0].Text : null;
        return new StructuredCompletionResponse(CompletionOutcome.Ok, json, usage, model, null);
    }

    // NOTE: inferred, not observed on the service: the prompt tokens include the cached ones, which the service reports
    // apart in prompt_tokens_details.cached_tokens (the OpenAI chat completions contract); it reports no cache write. Check
    // it on the user's endpoint before relying on the split.
    private static CompletionUsage Usage(ChatTokenUsage usage)
    {
        var cached = usage.InputTokenDetails?.CachedTokenCount;
        return new CompletionUsage(usage.InputTokenCount - (cached ?? 0), cached, null, usage.OutputTokenCount);
    }

    private static StructuredCompletionResponse Failed(CompletionOutcome outcome, string detail) =>
        new(outcome, null, null, null, detail);

    // Azure rejects a prompt its content filter blocks with HTTP 400 and the error code "content_filter".
    private static bool IsInputContentFilter(ClientResultException ex) =>
        ex.Status == 400
        && ex.GetRawResponse()?.Content?.ToString().Contains("content_filter", StringComparison.Ordinal) == true;
}
