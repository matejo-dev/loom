using Loom.Core.Extraction;

namespace Loom.Llm;

/// <summary>
/// The one provider interface beneath every semantic operation: a structured completion.
/// Providers know nothing about operations; operations know nothing about providers.
/// </summary>
public interface IStructuredCompletionProvider
{
    /// <summary>
    /// The provider's name in every call it makes, as the configuration selects it: <c>Foundry</c>, <c>Anthropic</c>,
    /// <c>ClaudeSubscription</c>, <c>Cursor</c>, <c>File</c>.
    /// </summary>
    string Name { get; }

    /// <summary>How the provider is billed.</summary>
    ProviderBilling Billing { get; }

    Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken);
}

/// <param name="SchemaName">A short name for the schema, sent to the service.</param>
/// <param name="SystemPrompt">The operation's prompt, already filled in.</param>
/// <param name="UserContent">The input of this call.</param>
/// <param name="JsonSchema">The JSON schema the answer must match, enforced strictly when the service can.</param>
public sealed record StructuredCompletionRequest(string SchemaName, string SystemPrompt, string UserContent, string JsonSchema);

/// <param name="Outcome">How the call ended, as far as the provider can tell; it does not validate the JSON.</param>
/// <param name="Json">The raw answer; set when the outcome is ok.</param>
/// <param name="Usage">Token usage, when the service reports it.</param>
/// <param name="Model">The model id the service reports having used, when it reports one.</param>
/// <param name="Detail">Why the call did not succeed, for diagnostics.</param>
public sealed record StructuredCompletionResponse(
    CompletionOutcome Outcome,
    string? Json,
    CompletionUsage? Usage,
    string? Model,
    string? Detail);

/// <summary>
/// The usage of one call, each count as the service reports it. A service that does not split its
/// input reports it all as not read from cache.
/// </summary>
/// <param name="InputTokens">Input tokens not read from cache; null when the service did not report them.</param>
/// <param name="CacheReadTokens">Input tokens read from cache; null when the service did not report them.</param>
/// <param name="CacheWriteTokens">Input tokens written to cache; null when the service did not report them.</param>
/// <param name="OutputTokens">Output tokens; null when the service did not report them.</param>
/// <param name="CostUsd">The cost the service reported, in US dollars; null when it reports none (only the Claude subscription does).</param>
public sealed record CompletionUsage(int? InputTokens, int? CacheReadTokens, int? CacheWriteTokens, int? OutputTokens, double? CostUsd = null);

public enum CompletionOutcome
{
    Ok,
    Truncated,
    Refused,
    Unavailable,
}
