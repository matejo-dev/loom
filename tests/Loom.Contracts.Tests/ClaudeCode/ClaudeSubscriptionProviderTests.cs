using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Llm;
using Loom.Llm.ClaudeCode;

namespace Loom.Contracts.Tests.ClaudeCode;

/// <summary>
/// Recorded: how the Claude subscription mode builds its <c>claude -p</c> call and maps the envelope to outcomes.
/// The success envelope is a real one (CLI 2.1.96); the error variants change its fields by hand.
/// </summary>
public class ClaudeSubscriptionProviderTests
{
    private const string Model = "claude-haiku-5-5";
    private static readonly StructuredCompletionRequest Request = new("loom_extraction", "system prompt", "user content", """{"type":"object"}""");

    [Fact]
    public async Task The_call_has_no_tool_no_mcp_server_no_saved_session_and_no_setting_source_and_runs_the_model_given()
    {
        var process = FakeCliProcess.Printing(Envelope.Success());

        await Provider(process).CompleteAsync(Request, TestContext.Current.CancellationToken);

        var invocation = Assert.Single(process.Invocations);
        var flags = invocation.Arguments.Skip(3).ToList(); // after the runner's -p --output-format json
        AssertFlag(flags, "--json-schema", """{"type":"object"}""");
        AssertFlag(flags, "--system-prompt", "system prompt");
        AssertFlag(flags, "--tools", "");
        AssertFlag(flags, "--setting-sources", "");
        AssertFlag(flags, "--permission-mode", "dontAsk");
        AssertFlag(flags, "--model", Model);
        Assert.Contains("--strict-mcp-config", flags);
        Assert.Contains("--no-session-persistence", flags);
        Assert.DoesNotContain("--bare", flags); // it would stop reading the subscription login
        Assert.Equal("user content", invocation.StandardInput);
    }

    [Fact]
    public async Task The_call_never_inherits_an_anthropic_key_so_it_bills_the_subscription()
    {
        var process = FakeCliProcess.Printing(Envelope.Success());

        await Provider(process).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Contains("ANTHROPIC_*", Assert.Single(process.Invocations).RemovedVariables);
    }

    [Fact]
    public async Task A_successful_envelope_is_ok_with_the_structured_output_the_model_and_the_usage()
    {
        var response = await Provider(FakeCliProcess.Printing(Envelope.Success())).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
        Assert.Equal("""{"steps":[],"suggestions":[],"commitments_by_others":[]}""", response.Json);
        Assert.Equal(Model, response.Model);
        // The four counts as the envelope reports them, and its total_cost_usd: an API-equivalent, since the plan pays.
        Assert.Equal(new CompletionUsage(InputTokens: 6, CacheReadTokens: 687, CacheWriteTokens: 1452, OutputTokens: 876, CostUsd: 0.031348499999999994), response.Usage);
    }

    [Fact]
    public async Task An_answer_cut_by_the_token_limit_is_truncated()
    {
        var printed = Envelope.With(("stop_reason", "max_tokens"), ("structured_output", null));

        var response = await Provider(FakeCliProcess.Printing(printed)).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Truncated, response.Outcome);
        Assert.Null(response.Json);
    }

    [Fact]
    public async Task A_refusal_is_refused()
    {
        var printed = Envelope.With(("stop_reason", "refusal"), ("structured_output", null));

        var response = await Provider(FakeCliProcess.Printing(printed)).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Refused, response.Outcome);
    }

    [Fact]
    public async Task An_answer_claude_code_could_not_fit_to_the_schema_is_ok_without_json_so_the_operation_finds_it_malformed()
    {
        var printed = Envelope.With(("subtype", "error_max_structured_output_retries"), ("is_error", true), ("structured_output", null));

        var response = await Provider(FakeCliProcess.Printing(printed)).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
        Assert.Null(response.Json);
        Assert.Contains("error_max_structured_output_retries", response.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_limit_or_another_error_envelope_is_unavailable_not_bad_output()
    {
        var printed = Envelope.With(("is_error", true), ("result", "Claude AI usage limit reached|1762300800"), ("structured_output", null));

        var response = await Provider(new FakeCliProcess(new CliResult(1, printed, "", TimedOut: false)))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Contains("usage limit", response.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_call_that_timed_out_or_printed_no_envelope_is_unavailable()
    {
        var timedOut = await Provider(new FakeCliProcess(new CliResult(null, "", "", TimedOut: true)))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);
        var crashed = await Provider(new FakeCliProcess(new CliResult(1, "", "node: not found", TimedOut: false)))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, timedOut.Outcome);
        Assert.Equal(CompletionOutcome.Unavailable, crashed.Outcome);
        Assert.Contains("node: not found", crashed.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_from_the_pinned_model_alone_is_ok()
    {
        var response = await Provider(FakeCliProcess.Printing(Envelope.WithModels(Model)), pinnedModel: Model)
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
    }

    [Theory]
    [InlineData("claude-sonnet-5-5")]
    [InlineData("claude-haiku-5-5", "claude-sonnet-5-5")]
    public async Task An_answer_that_used_any_other_model_is_unavailable_and_names_the_models(params string[] used)
    {
        var response = await Provider(FakeCliProcess.Printing(Envelope.WithModels(used)), pinnedModel: Model)
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Null(response.Json);
        Assert.Contains("claude-sonnet-5-5", response.Detail, StringComparison.Ordinal);
        Assert.Contains(Model, response.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void The_provider_is_named_claude_subscription_and_billed_through_a_plan()
    {
        var provider = Provider(FakeCliProcess.Printing(Envelope.Success()));

        Assert.Equal(("ClaudeSubscription", ProviderBilling.Plan), (provider.Name, provider.Billing));
    }

    private static ClaudeSubscriptionProvider Provider(FakeCliProcess process, string? pinnedModel = null) =>
        new(new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)), Model, pinnedModel);

    private static void AssertFlag(List<string> flags, string flag, string value)
    {
        var at = flags.IndexOf(flag);
        Assert.True(at >= 0 && at + 1 < flags.Count, $"{flag} is missing");
        Assert.Equal(value, flags[at + 1]);
    }
}
