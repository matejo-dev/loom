using System.Diagnostics.CodeAnalysis;
using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Sources.M365;

/// <summary>
/// The shared read-only connector (<see cref="ReadOnlyConnector"/>) as the Microsoft 365 reads
/// see it: on the Microsoft 365 server, one tool allowed per connector, and its answers in the core's words. The connector
/// lives in <c>Loom.Cli</c>, which references nothing of ours, so each adapter maps its failures and costs here.
/// </summary>
internal static class ConnectorAnswers
{
    /// <summary>The connector's name as claude.ai gives it.</summary>
    public const string Server = "Microsoft 365";

    /// <summary>The connector's URL pattern, by which Claude Code loads it alone.</summary>
    public const string ServerUrl = "https://microsoft365.mcp.claude.com/*";

    // Claude Code reports a plan's calls with what they would cost on the API.
    private const string Provider = "ClaudeSubscription";

    /// <summary>A read-only connector allowing <paramref name="tool"/> alone.</summary>
    public static ReadOnlyConnector Of(ClaudeCodeRunner runner, string model, string tool, string projectsFolder) =>
        new(runner, model, Server, [tool], projectsFolder, ServerUrl);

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
