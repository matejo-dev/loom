using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;

namespace Loom.Llm.ClaudeCode;

/// <summary>
/// Structured completion through the user's Claude subscription: one headless <c>claude -p</c> call per request.
/// No tool, no MCP server, no session saved, no setting source, so the user's global
/// <c>CLAUDE.md</c>, hooks and plugins stay out of the extraction; every <c>ANTHROPIC_*</c> variable is removed, so the
/// call runs on the subscription login and never bills an API key.
/// </summary>
/// <param name="runner">The shared Claude Code runner.</param>
/// <param name="model">The model id passed with <c>--model</c>.</param>
/// <param name="pinnedModel">
/// The only model the answer may come from, checked against the envelope's <c>modelUsage</c>; null checks
/// nothing, which only the evaluation tool does.
/// </param>
public sealed class ClaudeSubscriptionProvider(ClaudeCodeRunner runner, string model, string? pinnedModel = null) : IStructuredCompletionProvider
{
    private readonly ClaudeCodeRunner _runner = runner;
    private readonly string _model = model;
    private readonly string? _pinnedModel = pinnedModel;

    /// <summary>The variables this mode removes besides the runner's.</summary>
    public static IReadOnlyList<string> RemovedVariables { get; } = ["ANTHROPIC_*"];

    public string Name => "ClaudeSubscription";

    // The plan pays; the envelope's total_cost_usd is what the same call would cost on the API.
    public ProviderBilling Billing => ProviderBilling.Plan;

    public async Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string[] flags =
        [
            "--json-schema", request.JsonSchema,
            "--system-prompt", request.SystemPrompt,
            "--tools", "",
            "--setting-sources", "",
            "--strict-mcp-config",
            "--permission-mode", "dontAsk",
            "--no-session-persistence",
            "--model", _model,
        ];

        var call = await _runner.RunAsync(flags, request.UserContent, RemovedVariables, cancellationToken).ConfigureAwait(false);
        if (call.Envelope is not { } envelope)
        {
            return Failed(CompletionOutcome.Unavailable, call.Failure);
        }

        var model = envelope.Models.Count == 1 ? envelope.Models[0] : string.Join(", ", envelope.Models);

        // Claude Code gave up fitting the answer to the schema: bad output, which the operation retries.
        if (envelope.Subtype == "error_max_structured_output_retries")
        {
            return new StructuredCompletionResponse(CompletionOutcome.Ok, null, Usage(envelope), model,
                "Claude Code could not fit the answer to the schema: " + envelope.Subtype);
        }

        // Any other error envelope (plan limit, API error) is the provider failing, not bad output.
        if (envelope.IsError)
        {
            return new StructuredCompletionResponse(CompletionOutcome.Unavailable, null, Usage(envelope), model,
                $"Claude Code reported an error ({envelope.Subtype}): {envelope.Result}");
        }

        // Checked before anything is used: an answer that involved an unmeasured model is not ok.
        if (_pinnedModel is not null && !(envelope.Models.Count == 1 && envelope.Models[0] == _pinnedModel))
        {
            return new StructuredCompletionResponse(CompletionOutcome.Unavailable, null, Usage(envelope), model,
                $"Claude Code answered using {(model.Length > 0 ? model : "no reported model")}, but loom is pinned to {_pinnedModel} alone");
        }

        return envelope.StopReason switch
        {
            "max_tokens" => new StructuredCompletionResponse(CompletionOutcome.Truncated, null, Usage(envelope), model, "stop reason: max_tokens"),
            "refusal" => new StructuredCompletionResponse(CompletionOutcome.Refused, null, Usage(envelope), model, envelope.Result),
            _ => new StructuredCompletionResponse(CompletionOutcome.Ok, envelope.StructuredOutput, Usage(envelope), model,
                envelope.StructuredOutput is null ? "Claude Code returned no structured output" : null),
        };
    }

    private static CompletionUsage? Usage(ClaudeCodeEnvelope envelope) =>
        envelope.Usage is { } u ? new CompletionUsage(u.InputTokens, u.CacheReadTokens, u.CacheWriteTokens, u.OutputTokens, u.CostUsd) : null;

    private static StructuredCompletionResponse Failed(CompletionOutcome outcome, string? detail) =>
        new(outcome, null, null, null, detail);
}
