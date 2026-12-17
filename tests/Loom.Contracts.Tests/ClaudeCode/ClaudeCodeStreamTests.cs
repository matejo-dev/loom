using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Contracts.Tests.M365;

namespace Loom.Contracts.Tests.ClaudeCode;

/// <summary>
/// The runner's stream mode on recorded <c>stream-json</c> outputs, sanitized and invented: the
/// init event, the raw tool results, the final event, and a call stopped at an init event the caller refuses.
/// </summary>
public class ClaudeCodeStreamTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task A_stream_call_asks_for_stream_json_with_verbose_before_the_callers_flags()
    {
        var process = FakeCliProcess.Printing(M365Fixture.Read("calendar-read.jsonl"));

        await Runner(process).RunStreamAsync(["--model", "claude-haiku-5-5"], "the prompt", ["ANTHROPIC_*"], _ => true, TestContext.Current.CancellationToken);

        var invocation = Assert.Single(process.Invocations);
        Assert.Equal(["-p", "--output-format", "stream-json", "--verbose", "--model", "claude-haiku-5-5"], invocation.Arguments);
        Assert.Equal("the prompt", invocation.StandardInput);
        Assert.Contains("CLAUDE*", invocation.RemovedVariables);
        Assert.Contains("MCP_CONNECTION_NONBLOCKING", invocation.RemovedVariables);
        Assert.Contains("ANTHROPIC_*", invocation.RemovedVariables);
    }

    [Fact]
    public async Task The_stream_gives_the_init_every_tool_call_with_its_raw_result_and_the_final_event()
    {
        var call = await Runner(FakeCliProcess.Printing(M365Fixture.Read("calendar-read-paged.jsonl")))
            .RunStreamAsync([], "p", [], _ => true, TestContext.Current.CancellationToken);

        var events = Assert.IsType<ClaudeCodeEvents>(call.Events);
        Assert.Null(call.Failure);
        Assert.Null(call.RefusedInit);
        var init = Assert.IsType<ClaudeCodeInit>(events.Init);
        Assert.Equal("claude-haiku-5-5", init.Model);
        Assert.Equal([M365Fixture.CalendarTool], init.Tools);
        Assert.Equal([new ClaudeCodeMcpServer("claude.ai Microsoft 365", "connected")], init.McpServers);
        Assert.Equal(["toolu_01", "toolu_02"], events.ToolCalls.Select(c => c.Id));
        Assert.All(events.ToolCalls, c => Assert.Equal(M365Fixture.CalendarTool, c.Name));
        Assert.Equal([0, 2], events.ToolCalls.Select(c => c.InputNumber("offset")));
        var first = Assert.IsType<ClaudeCodeToolResult>(events.ToolCalls[0].Result);
        Assert.False(first.IsError);
        Assert.Equal(3, first.Texts.Count);
        Assert.StartsWith("""{"uri":"calendar:///events/AAMkAGEx-evt-1","id":"AAMkAGEx-evt-1","subject":"Billing sync",""", first.Texts[0], StringComparison.Ordinal);
        Assert.StartsWith("""{"moreResults":true,"nextOffset":2,"totalResultCount":3,""", first.Texts[2], StringComparison.Ordinal);
        var result = Assert.IsType<ClaudeCodeEnvelope>(events.Result);
        Assert.Equal("DONE", result.Result);
        Assert.Equal(["claude-haiku-5-5"], result.Models);
        Assert.Equal(new ClaudeCodeUsage(12, 21400, 9800, 96, 0.036), result.Usage);
    }

    [Fact]
    public async Task A_tool_error_is_read_with_its_text()
    {
        var call = await Runner(FakeCliProcess.Printing(M365Fixture.Read("calendar-read-tool-error.jsonl")))
            .RunStreamAsync([], "p", [], _ => true, TestContext.Current.CancellationToken);

        var result = Assert.IsType<ClaudeCodeToolResult>(Assert.Single(call.Events!.ToolCalls).Result);
        Assert.True(result.IsError);
        Assert.Equal(["Error: the calendar service did not answer (503)"], result.Texts);
    }

    [Fact]
    public async Task An_init_the_caller_refuses_stops_the_call_there_and_nothing_after_it_is_read()
    {
        var process = FakeCliProcess.Printing(M365Fixture.Read("calendar-read-write-tool-offered.jsonl"));
        ClaudeCodeInit? seen = null;

        var call = await Runner(process).RunStreamAsync(
            [], "p", [], init =>
            {
                seen = init;
                return init.Tools.All(t => t == M365Fixture.CalendarTool);
            },
            TestContext.Current.CancellationToken);

        Assert.NotNull(seen);
        Assert.Equal(seen, call.RefusedInit);
        Assert.Null(call.Events);
        Assert.Contains("mcp__claude_ai_Microsoft_365__teams_send_chat_message", call.RefusedInit!.Tools);
        Assert.NotNull(Assert.Single(process.Invocations).StopAtLine);
    }

    [Fact]
    public async Task An_output_with_no_event_is_a_failure_with_the_exit_code_and_standard_error()
    {
        var call = await Runner(new FakeCliProcess(new CliResult(1, "", "Error: not logged in", TimedOut: false)))
            .RunStreamAsync([], "p", [], _ => true, TestContext.Current.CancellationToken);

        Assert.Null(call.Events);
        Assert.Contains("not logged in", call.Failure, StringComparison.Ordinal);
    }

    [Fact]
    public void Lines_that_are_not_json_or_not_read_are_skipped()
    {
        var events = ClaudeCodeEvents.Parse("not json\n{\"type\":\"stream_event\"}\n" + M365Fixture.Read("calendar-read.jsonl"));

        Assert.NotNull(events.Init);
        Assert.Single(events.ToolCalls);
        Assert.NotNull(events.Result);
    }

    [Fact]
    public void A_server_name_gives_the_rule_that_names_the_whole_server_and_starts_its_tools_names()
    {
        Assert.Equal("mcp__claude_ai_Microsoft_365", new ClaudeCodeMcpServer("claude.ai Microsoft 365", "connected").ToolPrefix);
        Assert.Equal("mcp__claude_ai_Example_Notes", new ClaudeCodeMcpServer("claude.ai Example Notes", "connected").ToolPrefix);
    }

    private static ClaudeCodeRunner Runner(ICliProcess process) => new(process, new ClaudeCodeCli("claude", []), Timeout);
}
