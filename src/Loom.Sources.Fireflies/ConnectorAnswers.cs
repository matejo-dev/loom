using System.Diagnostics.CodeAnalysis;
using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Sources.Fireflies;

/// <summary>
/// The shared read-only connector (<see cref="ReadOnlyConnector"/>) as the Fireflies transcripts
/// see it: its answers in the core's words. The connector lives in <c>Loom.Cli</c>, which references nothing of ours, and an adapter references no other adapter, so this mapping is the Microsoft 365 adapter's own, written again here.
/// </summary>
internal static class ConnectorAnswers
{
    // Claude Code reports a plan's calls with what they would cost on the API.
    private const string Provider = "ClaudeSubscription";

    /// <summary>What a call printed, its cost added to <paramref name="calls"/>: its events, or the failure.</summary>
    public static (ClaudeCodeEvents? Events, SourceFailure? Failure) Checked(this ReadOnlyConnector connector, ClaudeCodeStreamCall call, List<ProviderCall> calls)
    {
        var answer = connector.Check(call);
        if (answer.Result is { } result)
        {
            calls.Add(Cost(result));
        }

        return (answer.Events, answer.Failure.ToSource());
    }

    /// <summary>A connector's failure in the core's kinds: its own kinds are among them.</summary>
    [return: NotNullIfNotNull(nameof(failure))]
    public static SourceFailure? ToSource(this ConnectorFailure? failure) => failure is null
        ? null
        : new SourceFailure(
            failure.Kind switch
            {
                ConnectorFailureKind.NotAvailable => SourceFailureKind.NotAvailable,
                ConnectorFailureKind.NotReadOnly => SourceFailureKind.NotReadOnly,
                _ => SourceFailureKind.Unreachable,
            },
            failure.Detail);

    // The cost of one call as Claude Code reports it: through the plan, as an API-equivalent.
    private static ProviderCall Cost(ClaudeCodeEnvelope result) => new(
        Provider,
        ProviderBilling.Plan,
        result.IsError ? ExtractionStatus.Unavailable : ExtractionStatus.Ok,
        result.Models.Count == 0 ? null : string.Join(", ", result.Models),
        result.Usage?.InputTokens,
        result.Usage?.CacheReadTokens,
        result.Usage?.CacheWriteTokens,
        result.Usage?.OutputTokens,
        result.Usage?.CostUsd);
}
