using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Contracts.Tests.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Sources.Slack;
using Loom.Testing;

namespace Loom.Contracts.Tests.Slack;

/// <summary>
/// The Slack connector on <c>stream-json</c> outputs written in the shapes the connector answers (its texts' headers, quoted
/// lines, thread lines and cursors as recorded from a test workspace), every id, name, address and message invented. Through
/// the real runner over a fake process: the probe, the flags, the exact arguments, the reading of each answer and the
/// failures. No call reaches Claude Code.
/// </summary>
public sealed class SlackConnectorTests : IDisposable
{
    private const string Model = "claude-haiku-5-5";
    private const string Channel = "C0FOO";
    private const string Prefix = SlackConnector.ServerPrefix;

    private static readonly string[] Writes = [Prefix + "slack_send_message", Prefix + "slack_add_reaction", Prefix + "slack_create_canvas"];

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SlackConnector Connector(ICliProcess process) =>
        new(new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)), new SlackConnectorOptions(Model, _folder.Path));

    private const string ChannelPage =
        "Channel: #foo-team (C0FOO)\n\n"
        + "=== Message from bar.\u200Bexample <bar@example.com> (U0BAR) at 2026-12-18 15:59:56 CET === \n"
        + "Message TS: 1797605996.244509\n"
        + "> Can someone review the checklist by Friday?\n"
        + "> Thread: 1 replies (latest: 2026-12-18 16:01:11 CET)\n\n"
        + "=== Message from Baz Example <baz@example.com> (U0BAZ) at 2026-12-18 14:54:33 CET === \n"
        + "Message TS: 1797602073.742639\n"
        + "> First line\n"
        + "> second line, see <https://example.com|the notes>";

    private const string ThreadPage =
        "Channel: #foo-team (C0FOO)\n\n"
        + "=== THREAD PARENT MESSAGE ===\n"
        + "From: Bar Example <bar@example.com> (U0BAR)\n"
        + "Time: 2026-12-18 15:59:56 CET\n"
        + "Message TS: 1797605996.244509\n"
        + "> Can someone review the checklist by Friday?\n"
        + "> Thread: 1 replies (latest: 2026-12-18 16:01:11 CET)\n\n"
        + "=== THREAD REPLIES (1 of 1 replies) ===\n\n"
        + "--- Reply 1 of 1 ---\n"
        + "From: Foo Example <foo@example.com> (U0ME)\n"
        + "Time: 2026-12-18 16:01:11 CET\n"
        + "Message TS: 1797606071.920519\n"
        + "> I will do it\n";

    [Fact]
    public async Task A_read_probes_then_runs_with_the_four_reads_alone_and_every_write_tool_and_other_server_denied()
    {
        var process = Printing(Run(Call(Prefix + "slack_read_channel", ChannelInput(null), Messages(ChannelPage, "There are no more messages available."))));

        await Connector(process).ReadAsync([new SlackRead(Channel, null, null, null)], Ct);

        Assert.Equal(2, process.Invocations.Count);
        Assert.DoesNotContain("--allowedTools", process.Invocations[0].Arguments);
        var read = process.Invocations[1];
        AssertFlag(read, "--model", Model);
        AssertFlag(read, "--tools", "");
        AssertFlag(read, "--permission-mode", "dontAsk");
        AssertFlag(read, "--allowedTools",
            $"{Prefix}slack_read_channel,{Prefix}slack_read_thread,{Prefix}slack_read_user_profile,{Prefix}slack_list_user_channels");
        var denied = Flag(read, "--disallowedTools").Split(',');
        Assert.Contains("mcp__claude_ai_Example_Notes", denied);
        Assert.All(Writes, write => Assert.Contains(write, denied));

        // Probe and read load the Slack connector alone, by its URL, and Claude Code waits for it before its init event.
        Assert.All(process.Invocations, call =>
        {
            AssertFlag(call, "--settings", """{"allowedMcpServers":[{"serverUrl":"https://mcp.slack.com/*"}]}""");
            Assert.Equal("0", call.AddedVariables["MCP_CONNECTION_NONBLOCKING"]);
            Assert.Contains("MCP_CONNECTION_NONBLOCKING", call.RemovedVariables);
        });
    }

    [Fact]
    public async Task A_channel_page_is_read_by_code_its_authors_times_lines_threads_and_cursor()
    {
        var process = Printing(Run(Call(Prefix + "slack_read_channel", ChannelInput("1797600000.000000"),
            Messages(ChannelPage, "There are more messages available. To view the next page, use cursor: `bmV4dA==`\n"))));

        var answer = await Connector(process).ReadAsync([new SlackRead(Channel, null, new SlackTs(1797600000, 0), null)], Ct);

        var page = Assert.Single(answer.Value!);
        Assert.Null(page.Failure);
        Assert.Equal("foo-team", page.ChannelName);
        Assert.Equal("bmV4dA==", page.Next);
        Assert.Equal(2, page.Posts.Count);
        var thread = page.Posts[0];
        Assert.Equal(new SlackTs(1797605996, 244509), thread.Ts);
        Assert.Equal(("U0BAR", "bar.example", "bar@example.com"), (thread.AuthorId, thread.AuthorName, thread.AuthorEmail));
        Assert.Equal(["Can someone review the checklist by Friday?"], thread.Lines);
        Assert.Equal(1, thread.Replies);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 16, 1, 11, TimeSpan.FromHours(1)), thread.LatestReply);
        Assert.Equal(["First line", "second line, see <https://example.com|the notes>"], page.Posts[1].Lines);
        Assert.Single(answer.Calls);
    }

    [Fact]
    public async Task A_thread_page_gives_its_first_message_then_its_replies()
    {
        var process = Printing(Run(Call(Prefix + "slack_read_thread", ThreadInput(), Messages(ThreadPage, "There are no more messages in this thread.\n"))));

        var answer = await Connector(process).ReadAsync([new SlackRead(Channel, new SlackTs(1797605996, 244509), null, null)], Ct);

        var page = Assert.Single(answer.Value!);
        Assert.Null(page.Next);
        Assert.Equal(["U0BAR", "U0ME"], page.Posts.Select(p => p.AuthorId));
        Assert.Equal(["I will do it"], page.Posts[1].Lines);
        Assert.Equal(new SlackTs(1797606071, 920519), page.Posts[1].Ts);
    }

    [Fact]
    public async Task The_user_is_read_from_the_detailed_profile()
    {
        var profile = JsonSerializer.Serialize(new
        {
            result = "User ID: U0ME\nUsername: foo.example\nDisplay Name: \nReal Name: foo.\u200Bexample\nEmail: foo@example.com\n",
        });
        var process = Printing(Run(Call(Prefix + "slack_read_user_profile", new JsonObject { ["response_format"] = "detailed" }, profile)));

        var me = await Connector(process).MeAsync(Ct);

        Assert.Equal(new SlackMe("U0ME", "foo.example"), me.Value);
    }

    [Fact]
    public async Task A_channel_name_is_resolved_from_the_user_s_channel_list()
    {
        var list = JsonSerializer.Serialize(new
        {
            result = "## My Channels (showing 2 of 2 total)\n\n### #foo-team\n- **ID:** C0FOO\n- **Type:** Public Channel\n\n"
                + "### #foo-team-archive\n- **ID:** C0FOO2\n- **Type:** Public Channel\n\n",
        });
        var input = new JsonObject { ["name_prefix"] = "foo-team", ["exclude_archived"] = true, ["types"] = "public_channel,private_channel", ["limit"] = 200 };
        var process = Printing(Run(Call(Prefix + "slack_list_user_channels", input, list)));

        var answer = await Connector(process).ChannelsAsync(["foo-team"], Ct);

        Assert.Equal([new SlackChannel("C0FOO", "foo-team"), new SlackChannel("C0FOO2", "foo-team-archive")], Assert.Single(answer.Value!));
    }

    [Fact]
    public async Task A_channel_the_user_is_not_in_fails_its_page_alone_naming_what_to_do()
    {
        var process = Printing(Run(Call(Prefix + "slack_read_channel", ChannelInput(null), "Error: not_in_channel", isError: true)));

        var page = Assert.Single((await Connector(process).ReadAsync([new SlackRead(Channel, null, null, null)], Ct)).Value!);

        Assert.Equal(SourceFailureKind.Credentials, page.Failure?.Kind);
        Assert.Contains("not a member", page.Failure!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_call_with_other_arguments_than_loom_s_is_refused_before_its_result_is_read()
    {
        var other = new JsonObject { ["channel_id"] = "D0SECRET", ["limit"] = SlackConnector.ChannelPageSize };
        var process = Printing(Run(Call(Prefix + "slack_read_channel", other, Messages(ChannelPage, ""))));

        var answer = await Connector(process).ReadAsync([new SlackRead(Channel, null, null, null)], Ct);

        Assert.Null(answer.Value);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Failure?.Kind);
    }

    [Fact]
    public async Task A_page_of_another_channel_than_the_one_asked_is_not_understood()
    {
        var process = Printing(Run(Call(Prefix + "slack_read_channel", ChannelInput(null), Messages(ChannelPage.Replace("C0FOO", "C0BAR", StringComparison.Ordinal), ""))));

        var answer = await Connector(process).ReadAsync([new SlackRead(Channel, null, null, null)], Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Failure?.Kind);
    }

    [Fact]
    public async Task A_thread_page_not_understood_fails_that_thread_alone()
    {
        var process = Printing(Run(
            Call(Prefix + "slack_read_channel", ChannelInput(null), Messages(ChannelPage, "")),
            Call(Prefix + "slack_read_thread", ThreadInput(), "This message was deleted.")));

        var answer = await Connector(process).ReadAsync(
            [new SlackRead(Channel, null, null, null), new SlackRead(Channel, new SlackTs(1797605996, 244509), null, null)], Ct);

        Assert.Null(answer.Failure);
        Assert.Null(answer.Value![0].Failure);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, answer.Value[1].Failure?.Kind);
    }

    [Fact]
    public async Task Without_the_connector_nothing_is_read_and_the_failure_says_how_to_connect_it()
    {
        var probe = Init(["mcp__claude_ai_Example_Notes__search"], [("claude.ai Example Notes", "connected")]) + Result();
        var process = FakeCliProcess.Printing(probe);

        var answer = await Connector(process).ReadAsync([new SlackRead(Channel, null, null, null)], Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, answer.Failure?.Kind);
        Assert.Contains("connect Slack", answer.Failure!.Detail, StringComparison.Ordinal);
        Assert.All(process.Invocations, i => Assert.DoesNotContain("--allowedTools", i.Arguments));
    }

    // --- streams ---

    private static readonly string[] Reads =
        [Prefix + "slack_read_channel", Prefix + "slack_read_thread", Prefix + "slack_read_user_profile", Prefix + "slack_list_user_channels"];

    private static FakeCliProcess Printing(params string[] runs) =>
        FakeCliProcess.Printing([Init([.. Reads, .. Writes, "mcp__claude_ai_Example_Notes__search"],
            [("claude.ai Slack", "connected"), ("claude.ai Example Notes", "connected")]) + Result(), .. runs]);

    private static string Run(params (string Tool, JsonObject Input, string Text, bool IsError)[] calls)
    {
        var lines = Init(Reads, [("claude.ai Slack", "connected")]);
        for (var i = 0; i < calls.Length; i++)
        {
            var id = $"toolu_{i:D2}";
            lines += Line(new JsonObject
            {
                ["type"] = "assistant",
                ["message"] = new JsonObject
                {
                    ["model"] = Model, ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = calls[i].Tool, ["input"] = calls[i].Input.DeepClone() }),
                },
            });
            lines += Line(new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "tool_result", ["tool_use_id"] = id, ["is_error"] = calls[i].IsError,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = calls[i].Text }),
                    }),
                },
            });
        }

        return lines + Result();
    }

    private static (string, JsonObject, string, bool) Call(string tool, JsonObject input, string text, bool isError = false) => (tool, input, text, isError);

    private static string Messages(string messages, string pagination) =>
        JsonSerializer.Serialize(new { messages, pagination_info = pagination });

    private static JsonObject ChannelInput(string? oldest)
    {
        var input = new JsonObject { ["channel_id"] = Channel, ["limit"] = SlackConnector.ChannelPageSize };
        if (oldest is not null)
        {
            input["oldest"] = oldest;
        }

        return input;
    }

    private static JsonObject ThreadInput() =>
        new() { ["channel_id"] = Channel, ["message_ts"] = "1797605996.244509", ["limit"] = SlackConnector.ThreadPageSize };

    private static string Init(IEnumerable<string> tools, IEnumerable<(string Name, string Status)> servers) => Line(new JsonObject
    {
        ["type"] = "system", ["subtype"] = "init", ["session_id"] = "7c1d2e3f-0000-4000-8000-000000000009",
        ["tools"] = new JsonArray([.. tools.Select(t => (JsonNode)t)]),
        ["mcp_servers"] = new JsonArray([.. servers.Select(s => (JsonNode)new JsonObject { ["name"] = s.Name, ["status"] = s.Status })]),
        ["model"] = Model, ["permissionMode"] = "dontAsk", ["apiKeySource"] = "none",
    });

    private static string Result() =>
        Line(new JsonObject { ["type"] = "assistant", ["message"] = new JsonObject { ["model"] = Model, ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "DONE" }) } })
        + Line(new JsonObject
        {
            ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["num_turns"] = 2, ["result"] = "DONE",
            ["session_id"] = "7c1d2e3f-0000-4000-8000-000000000009", ["total_cost_usd"] = 0.004,
            ["usage"] = new JsonObject { ["input_tokens"] = 20, ["cache_creation_input_tokens"] = 0, ["cache_read_input_tokens"] = 0, ["output_tokens"] = 40 },
            ["modelUsage"] = new JsonObject { [Model] = new JsonObject { ["inputTokens"] = 20, ["outputTokens"] = 40, ["costUSD"] = 0.004 } },
        });

    private static string Line(JsonObject value) => value.ToJsonString() + "\n";

    private static string Flag(CliInvocation call, string flag) => call.Arguments[call.Arguments.ToList().IndexOf(flag) + 1];

    private static void AssertFlag(CliInvocation call, string flag, string value) => Assert.Equal(value, Flag(call, flag));
}
