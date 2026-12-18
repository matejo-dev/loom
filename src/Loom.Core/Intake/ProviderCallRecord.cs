using Loom.Core.Extraction;

namespace Loom.Core.Intake;

/// <summary>The LLM operation a provider call served.</summary>
public enum LlmOperation
{
    Extract,

    /// <summary>The match of new mentions against the conditions bound to mentions.</summary>
    MatchMentions,

    /// <summary>A read of the user's calendar through Claude Code; it serves no excerpt.</summary>
    ReadCalendar,

    /// <summary>
    /// A read of a meeting's Teams transcript through Claude Code, on the calendar read's model;
    /// it serves no excerpt.
    /// </summary>
    ReadTranscript,

    /// <summary>
    /// The Answer recall operation over the passages a search of meeting memory found; it serves
    /// no excerpt.
    /// </summary>
    AnswerRecall,

    /// <summary>
    /// The Rewrite question operation, which gives <c>recall</c> search terms before it searches;
    /// it serves no excerpt.
    /// </summary>
    RewriteQuestion,

    /// <summary>
    /// A read of the user's Teams chats through Claude Code, its <c>get_me</c> call included, on the calendar read's model;
    /// it serves no excerpt.
    /// </summary>
    ReadChats,

    /// <summary>
    /// A try, a look or a check of a meeting's Fireflies transcript through Claude Code, on its own model
    /// (<c>Operations:ReadFireflies:Model</c>); it serves no excerpt.
    /// </summary>
    ReadFireflies,

    /// <summary>
    /// A read of Linear through Claude Code's Linear connector, on its own model (<c>Operations:ReadLinear:Model</c>): a lookup, a team's states, the watched issues or the team keys. A lookup or a team's states asked
    /// for an excerpt's analysis serve that excerpt; every other read serves none.
    /// </summary>
    ReadLinear,

    /// <summary>
    /// A read of the listed Slack channels and their threads through Claude Code's Slack connector, on its own model
    /// (<c>Operations:ReadSlack:Model</c>); it serves no excerpt.
    /// </summary>
    ReadSlack,
}

/// <summary>
/// One provider call as the store keeps it: when, the operation and the excerpt it served, and
/// what the operation returned for it. Written in the transaction that records what the call's outcome changed, and
/// never changed. It never leaves the PC.
/// </summary>
/// <param name="Excerpt">
/// The excerpt the call served; null for a call of <see cref="LlmOperation.MatchMentions"/>, which serves the mentions and
/// conditions of one poll rather than one excerpt.
/// </param>
/// <param name="At">When loom recorded the call.</param>
/// <param name="Operation">The operation that made the call.</param>
/// <param name="Call">The provider, its billing, the reported model, the outcome, the tokens and the reported cost.</param>
public sealed record ProviderCallRecord(ExcerptId? Excerpt, DateTimeOffset At, LlmOperation Operation, ProviderCall Call);

/// <summary>The provider calls of the last 7 and 30 days, per provider and model.</summary>
/// <param name="Last7Days">The totals of the calls of the last 7 days.</param>
/// <param name="Last30Days">The totals of the calls of the last 30 days.</param>
public sealed record ProviderCallWindows(IReadOnlyList<ProviderCallTotals> Last7Days, IReadOnlyList<ProviderCallTotals> Last30Days);

/// <summary>The calls of one provider and one reported model in a window, whatever their outcome.</summary>
/// <param name="Provider">The provider's name.</param>
/// <param name="Billing">How the provider is billed: through a plan, a reported cost is an API-equivalent.</param>
/// <param name="Model">The reported model, or null for calls that reported none.</param>
/// <param name="Calls">How many calls.</param>
/// <param name="CallsWithNoReportedTokens">Of those, the calls for which the service reported none of the four counts.</param>
/// <param name="InputTokens">The input tokens not read from cache that were reported, or null when no call reported them.</param>
/// <param name="CacheReadTokens">The input tokens read from cache that were reported, or null when no call reported them.</param>
/// <param name="CacheWriteTokens">The input tokens written to cache that were reported, or null when no call reported them.</param>
/// <param name="OutputTokens">The output tokens that were reported, or null when no call reported them.</param>
/// <param name="CostUsd">The sum of the reported costs, or null when no call reported one.</param>
public sealed record ProviderCallTotals(
    string Provider,
    ProviderBilling Billing,
    string? Model,
    int Calls,
    int CallsWithNoReportedTokens,
    long? InputTokens,
    long? CacheReadTokens,
    long? CacheWriteTokens,
    long? OutputTokens,
    double? CostUsd);

/// <summary>
/// What loom kept about the analysis of one excerpt: the ok answers of the extraction, and every call
/// made to the provider for it, whatever its outcome.
/// </summary>
/// <param name="Analyses">Every ok answer, oldest first.</param>
/// <param name="ProviderCalls">Every provider call made for the excerpt, oldest first.</param>
public sealed record ExcerptAnalyses(IReadOnlyList<Analysis> Analyses, IReadOnlyList<ProviderCallRecord> ProviderCalls);
