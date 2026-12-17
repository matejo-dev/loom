namespace Loom.Core.Extraction;

/// <summary>How a provider is billed.</summary>
public enum ProviderBilling
{
    /// <summary>Paid per token: Foundry, the Anthropic API.</summary>
    PerToken,

    /// <summary>Paid through a plan: the Claude subscription, Cursor. A reported cost is an API-equivalent, not money spent.</summary>
    Plan,

    /// <summary>Not billed at all: the file mode.</summary>
    None,
}

/// <summary>
/// One call an operation made to the LLM provider, as the operation returns it beside its outcome:
/// one per attempt, retries included, whatever the attempt's outcome. The core records it with the excerpt it served.
/// </summary>
/// <param name="Provider">The provider's name, as the configuration selects it (e.g. <c>Foundry</c>, <c>ClaudeSubscription</c>).</param>
/// <param name="Billing">How the provider is billed.</param>
/// <param name="Outcome">How the attempt ended, as the operation judged it (a provider's ok answer can be malformed).</param>
/// <param name="Model">The model the service reported, or null when it reported none.</param>
/// <param name="InputTokens">Input tokens not read from cache, as the service reported them; null when it reported none.</param>
/// <param name="CacheReadTokens">Input tokens read from cache; null when the service did not report them.</param>
/// <param name="CacheWriteTokens">Input tokens written to cache; null when the service did not report them.</param>
/// <param name="OutputTokens">Output tokens; null when the service did not report them.</param>
/// <param name="CostUsd">The cost the provider reported, in US dollars, or null when it reports none.</param>
public sealed record ProviderCall(
    string Provider,
    ProviderBilling Billing,
    ExtractionStatus Outcome,
    string? Model,
    int? InputTokens,
    int? CacheReadTokens,
    int? CacheWriteTokens,
    int? OutputTokens,
    double? CostUsd);
