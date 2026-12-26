using Loom.Cli;
using Loom.Cli.ClaudeCode;

namespace Loom.Contracts.Tests.ClaudeCode;

/// <summary>The one wrapper for every <c>claude -p</c> call, on a fake process.</summary>
public class ClaudeCodeRunnerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task Every_call_asks_for_json_output_before_the_callers_flags_and_writes_the_prompt_to_standard_input()
    {
        var process = FakeCliProcess.Printing(Envelope.Success());

        await new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), Timeout)
            .RunAsync(["--model", "claude-haiku-5-5"], "the prompt", [], TestContext.Current.CancellationToken);

        var invocation = Assert.Single(process.Invocations);
        Assert.Equal("claude", invocation.FileName);
        Assert.Equal(["-p", "--output-format", "json", "--model", "claude-haiku-5-5"], invocation.Arguments);
        Assert.Equal("the prompt", invocation.StandardInput);
        Assert.Equal(Timeout, invocation.Timeout);
    }

    [Fact]
    public async Task Every_call_removes_the_claude_variables_and_the_nonblocking_mcp_switch_plus_the_callers()
    {
        var process = FakeCliProcess.Printing(Envelope.Success());

        await new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), Timeout)
            .RunAsync([], "p", ["ANTHROPIC_*"], TestContext.Current.CancellationToken);

        var removed = Assert.Single(process.Invocations).RemovedVariables;
        Assert.Contains("CLAUDE*", removed);
        Assert.Contains("MCP_CONNECTION_NONBLOCKING", removed);
        Assert.Contains("ANTHROPIC_*", removed);
    }

    [Fact]
    public async Task The_folder_that_holds_the_users_login_is_the_one_claude_variable_a_call_keeps()
    {
        var process = FakeCliProcess.Printing(Envelope.Success());
        var ct = TestContext.Current.CancellationToken;
        var runner = new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), Timeout, "claude-config");
        // Each call runs in a folder of its own, so a relative folder is given in full.
        var folder = Path.GetFullPath("claude-config");

        await runner.RunAsync([], "p", [], ct);
        await runner.RunStreamAsync([], "p", [], _ => true, ct, new Dictionary<string, string> { ["MCP_TIMEOUT"] = "1000" });
        await new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), Timeout, " ").RunAsync([], "p", [], ct);

        Assert.Equal(new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = folder }, process.Invocations[0].AddedVariables);
        Assert.Equal(
            new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = folder, ["MCP_TIMEOUT"] = "1000" },
            process.Invocations[1].AddedVariables);
        Assert.Empty(process.Invocations[2].AddedVariables);
    }

    [Fact]
    public async Task Calls_run_one_at_a_time_because_they_share_the_plan_limits()
    {
        var process = FakeCliProcess.Printing(Envelope.Success());
        process.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), Timeout);
        var ct = TestContext.Current.CancellationToken;

        var first = runner.RunAsync([], "a", [], ct);
        var second = runner.RunAsync([], "b", [], ct);
        var third = runner.RunAsync([], "c", [], ct);
        Assert.True(SpinWait.SpinUntil(() => process.Invocations.Count >= 1, TimeSpan.FromSeconds(10)));
        process.Hold.SetResult();
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(3, process.Invocations.Count);
        Assert.Equal(1, process.MostAtOnce);
    }

    [Fact]
    public async Task The_envelope_is_read_with_structured_output_models_and_usage()
    {
        var call = await Run(FakeCliProcess.Printing(Envelope.Success()));

        var envelope = Assert.IsType<ClaudeCodeEnvelope>(call.Envelope);
        Assert.Null(call.Failure);
        Assert.False(envelope.IsError);
        Assert.Equal("success", envelope.Subtype);
        Assert.Equal("end_turn", envelope.StopReason);
        Assert.Equal("""{"steps":[],"suggestions":[],"commitments_by_others":[]}""", envelope.StructuredOutput);
        Assert.Equal(["claude-haiku-5-5"], envelope.Models);
        // usage: input_tokens, cache_read_input_tokens, cache_creation_input_tokens, output_tokens; then total_cost_usd.
        Assert.Equal(new ClaudeCodeUsage(InputTokens: 6, CacheReadTokens: 687, CacheWriteTokens: 1452, OutputTokens: 876, CostUsd: 0.031348499999999994), envelope.Usage);
    }

    [Fact]
    public async Task Token_counts_missing_from_the_envelope_are_not_reported_rather_than_zero()
    {
        var usage = new System.Text.Json.Nodes.JsonObject { ["input_tokens"] = 6, ["output_tokens"] = 876 };

        var call = await Run(FakeCliProcess.Printing(Envelope.With(("usage", usage))));

        var envelope = Assert.IsType<ClaudeCodeEnvelope>(call.Envelope);
        Assert.Equal(new ClaudeCodeUsage(InputTokens: 6, CacheReadTokens: null, CacheWriteTokens: null, OutputTokens: 876, CostUsd: 0.031348499999999994), envelope.Usage);
    }

    [Fact]
    public async Task An_envelope_without_a_cost_reports_its_tokens_and_no_cost()
    {
        var call = await Run(FakeCliProcess.Printing(Envelope.With(("total_cost_usd", null))));

        var envelope = Assert.IsType<ClaudeCodeEnvelope>(call.Envelope);
        Assert.Equal(new ClaudeCodeUsage(InputTokens: 6, CacheReadTokens: 687, CacheWriteTokens: 1452, OutputTokens: 876, CostUsd: null), envelope.Usage);
    }

    [Fact]
    public async Task An_error_envelope_on_a_failing_exit_code_is_still_read()
    {
        // Claude Code reports some errors, e.g. a plan limit, as an envelope with is_error and a non-zero exit code.
        var printed = Envelope.With(("is_error", true), ("result", "Claude AI usage limit reached"), ("structured_output", null));
        var call = await Run(new FakeCliProcess(new CliResult(1, printed, "", TimedOut: false)));

        var envelope = Assert.IsType<ClaudeCodeEnvelope>(call.Envelope);
        Assert.True(envelope.IsError);
        Assert.Equal("Claude AI usage limit reached", envelope.Result);
        Assert.Null(envelope.StructuredOutput);
    }

    [Fact]
    public async Task A_call_that_timed_out_is_a_failure_that_says_so()
    {
        var call = await Run(new FakeCliProcess(new CliResult(null, "", "", TimedOut: true)));

        Assert.Null(call.Envelope);
        Assert.Contains("did not answer", call.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_call_that_printed_no_envelope_is_a_failure_with_the_exit_code_and_standard_error()
    {
        var call = await Run(new FakeCliProcess(new CliResult(2, "", "error: unknown option '--setting-sources'", TimedOut: false)));

        Assert.Null(call.Envelope);
        Assert.Contains("2", call.Failure, StringComparison.Ordinal);
        Assert.Contains("unknown option '--setting-sources'", call.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cli_that_cannot_be_started_is_a_failure_that_names_it_and_the_setting()
    {
        // The real process wrapper, on a program that does not exist: e.g. "claude" on Windows, where npm installs claude.cmd.
        var missing = "loom-no-such-program-" + Guid.NewGuid().ToString("N");

        var call = await new ClaudeCodeRunner(new CliProcess(), new ClaudeCodeCli(missing, []), Timeout)
            .RunAsync([], "p", [], TestContext.Current.CancellationToken);

        Assert.Null(call.Envelope);
        Assert.Contains(missing, call.Failure, StringComparison.Ordinal);
        Assert.Contains("ClaudeCode:Cli", call.Failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/usr/local/bin/claude", "/usr/local/bin/claude")]
    [InlineData(" claude ", "claude")]
    public void A_cli_setting_that_is_not_a_script_is_the_executable_itself(string? setting, string fileName)
    {
        var cli = ClaudeCodeCli.FromSetting(setting);

        Assert.Equal(fileName, cli.FileName);
        Assert.Empty(cli.LeadingArguments);
    }

    [Fact]
    public void A_cli_setting_naming_cli_js_starts_it_with_node()
    {
        var script = Path.Combine(Path.GetTempPath(), "npm", "node_modules", "@anthropic-ai", "claude-code", "cli.js");

        var cli = ClaudeCodeCli.FromSetting(script);

        Assert.Equal("node", cli.FileName);
        Assert.Equal([script], cli.LeadingArguments);
    }

    private static Task<ClaudeCodeCall> Run(FakeCliProcess process) =>
        new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), Timeout).RunAsync([], "p", [], TestContext.Current.CancellationToken);
}
