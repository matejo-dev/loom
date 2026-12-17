using System.Text.Json;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Contracts.Tests.ClaudeCode;
using Loom.Core.Chats;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Sources.M365;
using Loom.Testing;

namespace Loom.Contracts.Tests.M365;

/// <summary>
/// The Teams chats adapter on recorded <c>stream-json</c> outputs,
/// through the real runner over a fake process. The streams are written by hand in the shapes the tools answer
/// (<c>get_me</c>'s <c>id</c>, <c>displayName</c>, <c>userPrincipalName</c>, <c>mail</c>; a search page of hits
/// each with its <c>offset</c> closed by <c>{moreResults, nextOffset, note}</c>, the next page answering nothing; a chat's
/// listing ordered by last update and closed by <c>{truncated, note}</c>, its previews cut with <c>...</c>), every name,
/// address, id and link invented. Three kinds of call, each allowing its one tool alone and checked by code on the raw
/// tool results: a call that asks anything but what loom gave it fails, and nothing is taken from it. Whether the adapter
/// probes once or once per kind of call is the implementer's choice, so the probe answers any invocation that
/// allows no tool. No call reaches Claude Code.
/// </summary>
public sealed class M365ChatsTests : IDisposable
{
    private const string Model = "claude-haiku-5-5";
    private const string Mail = "dario.conti@example.com";
    private const string UserId = "4f1d2c3b-0000-4000-8000-00000000d0c0";
    private const string OneOnOne = "19:7a1e0c5d-0000-4000-8000-0000000e1e4a_" + UserId + "@unq.gbl.spaces";
    private const string Group = "19:a1b2c3d4e5f60718293a4b5c6d7e8f90@thread.v2";
    private const string Listing = "teams:///chats/" + OneOnOne + "/messages";
    private const string First = Listing + "/1796720400123";
    private const string Second = Listing + "/1796720520456";
    private const string LoomCallFolder = "C--Users-dario-AppData-Local-Temp-loom-cli-0f3c9a1e5b7d4c2a8e6f1b3d5a7c9e0f";
    private const string Session = "5b0c2e7a-0000-4000-8000-000000000003";

    private static readonly string[] OtherServers = ["mcp__claude_ai_Example_Notes", "mcp__claude_ai_Example_Wiki"];

    private static readonly DateTimeOffset After = new(2026, 12, 8, 8, 59, 0, TimeSpan.Zero);

    private static readonly ProviderCall Call =
        new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, Model, 18, 15200, 6400, 88, 0.012);

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => M365Fixture.Read(name);

    private M365Chats Chats(ICliProcess process) =>
        new(new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)), new M365ChatsOptions(Model, _folder.Path));

    private M365Chats Chats(params string[] calls) => Chats(new ProbeThenCalls(Fixture("chats-probe.jsonl"), calls));

    [Fact]
    public async Task Each_kind_of_call_allows_its_one_tool_alone_with_every_other_server_and_tool_denied_and_the_probe_allows_none()
    {
        var process = new ProbeThenCalls(
            Fixture("chats-probe.jsonl"), Fixture("chats-get-me.jsonl"), Fixture("chats-search-page.jsonl"), Fixture("chats-chat.jsonl"));
        var chats = Chats(process);

        await chats.GetMeAsync(Ct);
        await chats.SearchAsync(Mail, After, 0, Ct);
        await chats.ReadChatAsync(Listing, [First, Second], Ct);

        Assert.NotEmpty(process.Probes);
        Assert.All(process.Probes, probe => Assert.DoesNotContain("--allowedTools", probe.Arguments));
        Assert.Equal(3, process.Calls.Count);
        foreach (var call in process.Probes.Concat(process.Calls))
        {
            Assert.Equal(["-p", "--output-format", "stream-json", "--verbose"], call.Arguments.Take(4));
            AssertFlag(call, "--model", Model);
            AssertFlag(call, "--tools", "");
            AssertFlag(call, "--setting-sources", "");
            AssertFlag(call, "--permission-mode", "dontAsk");
            Assert.Contains("--no-session-persistence", call.Arguments);
            Assert.Contains("ANTHROPIC_*", call.RemovedVariables);
            Assert.Contains("CLAUDE*", call.RemovedVariables);
            Assert.NotNull(call.StopAtLine);
        }

        string[] offered =
        [
            M365Chats.GetMeTool, M365Chats.SearchTool, M365Chats.ReadResourceTool, "mcp__claude_ai_Microsoft_365__teams_list_chats",
            "mcp__claude_ai_Microsoft_365__teams_send_chat_message", "mcp__claude_ai_Microsoft_365__outlook_calendar_search",
            "mcp__claude_ai_Example_Notes__create_page", "mcp__claude_ai_Example_Notes__search",
        ];
        foreach (var (call, tool) in process.Calls.Zip([M365Chats.GetMeTool, M365Chats.SearchTool, M365Chats.ReadResourceTool]))
        {
            AssertFlag(call, "--allowedTools", tool);
            var denied = Flag(call, "--disallowedTools").Split(',');
            Assert.Equal(
                OtherServers.Concat(offered.Where(t => t != tool)).Order(StringComparer.Ordinal),
                denied.Order(StringComparer.Ordinal));
        }

        // The chat call is told the listing and the messages it reads, and nothing else of the chat.
        var chatCall = process.Calls[2].StandardInput!;
        Assert.Contains(Listing, chatCall, StringComparison.Ordinal);
        Assert.Contains(First, chatCall, StringComparison.Ordinal);
        Assert.Contains(Second, chatCall, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_me_answers_the_users_id_name_and_mail_address()
    {
        var me = await Chats(Fixture("chats-get-me.jsonl")).GetMeAsync(Ct);

        Assert.Null(me.Failure);
        Assert.Equal(new ChatUser(UserId, "Dario Conti", Mail), me.User);
        Assert.Equal([Call], me.Calls);
    }

    [Fact]
    public async Task A_get_me_call_that_never_calls_get_me_is_not_understood_and_answers_no_user()
    {
        var me = await Chats(Fixture("chats-get-me-stopped.jsonl")).GetMeAsync(Ct);

        Assert.Null(me.User);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, me.Failure?.Kind);
    }

    // Each hit carries its chat, its URI and its id, the sending instant in milliseconds; a hit's summary can be
    // empty. A hit that is not in a chat (a channel post) is skipped and counted.
    [Fact]
    public async Task A_search_page_answers_its_chat_hits_with_chat_uri_message_uri_and_id_and_counts_the_channel_hits_it_skips()
    {
        var page = await Chats(Fixture("chats-search-page.jsonl")).SearchAsync(Mail, After, 0, Ct);

        Assert.Null(page.Failure);
        Assert.Equal(
            [
                new ChatHit(Group, "teams:///chats/" + Group + "/messages", "teams:///chats/" + Group + "/messages/1796721000000", 1796721000000,
                    new DateTimeOffset(2026, 12, 8, 9, 10, 0, TimeSpan.Zero)),
                new ChatHit(OneOnOne, Listing, Second, 1796720520456, new DateTimeOffset(2026, 12, 8, 9, 2, 1, TimeSpan.Zero)),
                new ChatHit(OneOnOne, Listing, First, 1796720400123, new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero)),
            ],
            page.Hits);
        Assert.Equal(1, page.ChannelHits);
        Assert.Equal([Call], page.Calls);
    }

    // A short last page can come with no closing item at all; its hits are
    // read as any page's, and the next offset is still asked.
    [Fact]
    public async Task A_page_with_no_closing_item_answers_its_hits_as_any_page()
    {
        var withItem = await Chats(Fixture("chats-search-page.jsonl")).SearchAsync(Mail, After, 0, Ct);
        var withoutItem = await Chats(Fixture("chats-search-last-page.jsonl")).SearchAsync(Mail, After, 0, Ct);

        Assert.Null(withoutItem.Failure);
        Assert.Equal(withItem.Hits, withoutItem.Hits);
        Assert.Equal(withItem.ChannelHits, withoutItem.ChannelHits);
    }

    // Neither moreResults nor a short page marks the end; a page that answers nothing at all does.
    [Fact]
    public async Task A_page_that_answers_nothing_is_an_empty_page_not_a_failure()
    {
        var page = await Chats(Fixture("chats-search-empty.jsonl")).SearchAsync(Mail, After, 25, Ct);

        Assert.Null(page.Failure);
        Assert.Empty(page.Hits);
        Assert.Equal(0, page.ChannelHits);
        Assert.Equal([Call], page.Calls);
    }

    // As Claude Code writes it: a tool
    // that answers nothing comes as one text, "(<tool> completed with no output)", not as no block at all.
    [Fact]
    public async Task A_page_Claude_Code_reports_as_completed_with_no_output_is_an_empty_page_not_a_failure()
    {
        var page = await Chats(Fixture("chats-search-no-output.jsonl")).SearchAsync(Mail, After, 25, Ct);

        Assert.Null(page.Failure);
        Assert.Empty(page.Hits);
        Assert.Equal(0, page.ChannelHits);
        Assert.Equal([Call], page.Calls);
    }

    // Exactly one chat_message_search with loom's own query "*", sender, afterDateTime, limit 25 and offset. The
    // fixture's call asks offset 0 from 08:59 for Dario's address; a search asked otherwise finds a call that did not ask
    // what loom gave it. A call that searches twice, or never, is refused too.
    [Theory]
    [InlineData("chats-search-page.jsonl", Mail, 0, 25)]
    [InlineData("chats-search-page.jsonl", "anna.ferri@example.com", 0, 0)]
    [InlineData("chats-search-page.jsonl", Mail, 60, 0)]
    [InlineData("chats-search-two-calls.jsonl", Mail, 0, 0)]
    [InlineData("chats-search-stopped.jsonl", Mail, 0, 0)]
    public async Task A_search_call_that_asks_anything_but_the_one_page_loom_gave_it_is_not_understood_and_answers_no_hit(
        string stream, string sender, int afterLaterBySeconds, int offset)
    {
        var page = await Chats(Fixture(stream)).SearchAsync(sender, After.AddSeconds(afterLaterBySeconds), offset, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, page.Failure?.Kind);
        Assert.Empty(page.Hits);
    }

    // Reaching the tool's offset limit fails the read and says so, rather than silently losing the oldest messages.
    [Fact]
    public async Task A_search_from_the_tools_offset_limit_of_1000_fails_saying_so_and_makes_no_call()
    {
        var process = new ProbeThenCalls(Fixture("chats-probe.jsonl"), Fixture("chats-search-page.jsonl"));

        var page = await Chats(process).SearchAsync(Mail, After, 1000, Ct);

        Assert.NotNull(page.Failure);
        Assert.Contains("1000", page.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(page.Hits);
        Assert.Empty(process.Calls);
    }

    [Fact]
    public async Task A_tool_error_is_a_search_that_could_not_be_reached()
    {
        var page = await Chats(Fixture("chats-search-tool-error.jsonl")).SearchAsync(Mail, After, 0, Ct);

        Assert.Equal(SourceFailureKind.Unreachable, page.Failure?.Kind);
        Assert.Contains("503", page.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(page.Hits);
    }

    // The listing's previews made text (a mention as the name, an emoji as its alt, an image as [image]), a preview
    // ending in "..." marked cut without it, a quoted reply pointing at the message it quotes, a system event marked as one.
    [Fact]
    public async Task A_chat_read_answers_the_listings_messages_with_writer_time_preview_made_text_cut_quote_and_kind()
    {
        var read = await Chats(Fixture("chats-chat.jsonl")).ReadChatAsync(Listing, [First, Second], Ct);

        Assert.Null(read.Failure);
        Assert.Equal(
            [
                new ChatMessage(1796719200000, "Elena Rossi", At(8, 40), "Dario Conti the ledger rows are back"),
                new ChatMessage(1796719500000, "Elena Rossi", At(8, 45), "[image]"),
                new ChatMessage(1796719800000, "Unknown", At(8, 50), "", ChatMessageKind.Event),
                new ChatMessage(1796720100000, "Elena Rossi", At(8, 55),
                    "Can you check why the nightly export failed? It stopped twice in the Parquet writer and the", Cut: true),
                new ChatMessage(1796720400123, "Dario Conti", At(9, 0, 0, 123), "Sure, I'll look at it tomorrow morning, after the", Cut: true,
                    Quotes: 1796720100000),
                new ChatMessage(1796720460000, "Elena Rossi", At(9, 1), "Thanks 🙏"),
                new ChatMessage(1796720520456, "Dario Conti", At(9, 2, 0, 456), "Also the retry spec 👍"),
            ],
            read.Listing.OrderBy(m => m.Id).Select(m => m.Kind == ChatMessageKind.Event ? m with { Text = "" } : m));
        Assert.Equal([Call], read.Calls);
    }

    // The user's new messages whole, HTML made text by the adapter: paragraphs on lines of their own, entities
    // decoded, a mention as the name, an emoji as its alt, a file as [file: <name>], the quoted message's id kept.
    [Fact]
    public async Task The_users_messages_asked_for_are_answered_whole_with_html_made_text_and_their_quote()
    {
        var read = await Chats(Fixture("chats-chat.jsonl")).ReadChatAsync(Listing, [First, Second], Ct);

        Assert.Equal(
            [
                new ChatMessage(1796720400123, "Dario Conti", At(9, 0, 0, 123),
                    "Sure, I'll look at it tomorrow morning, after the stand-up.\nElena Rossi, I'll send you what I find & the fix.",
                    Quotes: 1796720100000),
                new ChatMessage(1796720520456, "Dario Conti", At(9, 2, 0, 456), "Also the retry spec 👍 [file: retry-spec.docx]"),
            ],
            read.Messages.OrderBy(m => m.Id));
    }

    // Exactly the chat's listing and exactly the URIs of the user's new messages in it, each once, in any order;
    // nothing else. The missing stream reads the listing and the first message only.
    [Theory]
    [InlineData("chats-chat-missing.jsonl", new[] { First, Second })]
    [InlineData("chats-chat.jsonl", new[] { First })]
    [InlineData("chats-chat.jsonl", new[] { First, Second, Listing + "/1796720460000" })]
    public async Task A_chat_call_that_reads_anything_but_the_listing_and_the_messages_loom_gave_it_is_not_understood(string stream, string[] asked)
    {
        var read = await Chats(Fixture(stream)).ReadChatAsync(Listing, asked, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.Empty(read.Listing);
        Assert.Empty(read.Messages);
    }

    [Fact]
    public async Task Nothing_of_a_hits_summary_nor_of_a_messages_links_and_addresses_is_kept()
    {
        var chats = Chats(Fixture("chats-search-page.jsonl"), Fixture("chats-chat.jsonl"));

        var kept = JsonSerializer.Serialize(await chats.SearchAsync(Mail, After, 0, Ct))
            + JsonSerializer.Serialize(await chats.ReadChatAsync(Listing, [First, Second], Ct));

        Assert.DoesNotContain("release train", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("teams.example.com", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("files.example.com", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("graph.example.com", kept, StringComparison.Ordinal);
        Assert.DoesNotContain(Mail, kept, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_connector_the_probe_and_every_kind_of_call_say_not_available_and_no_call_is_made()
    {
        var process = new ProbeThenCalls(Fixture("chats-probe-no-connector.jsonl"));
        var chats = Chats(process);

        var probed = await chats.ProbeAsync(Ct);
        var me = await chats.GetMeAsync(Ct);
        var page = await chats.SearchAsync(Mail, After, 0, Ct);
        var read = await chats.ReadChatAsync(Listing, [First], Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, probed?.Kind);
        Assert.Equal(
            [SourceFailureKind.NotAvailable, SourceFailureKind.NotAvailable, SourceFailureKind.NotAvailable],
            new[] { me.Failure?.Kind, page.Failure?.Kind, read.Failure?.Kind });
        Assert.Empty(process.Calls);
    }

    // A call whose init offers a tool that is not its read
    // is stopped there, with the read-only guard's own kind, not "not available".
    [Fact]
    public async Task A_call_whose_init_offers_a_write_tool_is_stopped_there_as_not_read_only_and_nothing_is_taken()
    {
        var offered = Fixture("chats-get-me.jsonl").Replace(
            "\"tools\":[\"mcp__claude_ai_Microsoft_365__get_me\"]",
            "\"tools\":[\"mcp__claude_ai_Microsoft_365__get_me\",\"mcp__claude_ai_Microsoft_365__teams_send_chat_message\"]",
            StringComparison.Ordinal);
        Assert.Contains("teams_send_chat_message", offered, StringComparison.Ordinal);

        var me = await Chats(offered).GetMeAsync(Ct);

        Assert.Equal(SourceFailureKind.NotReadOnly, me.Failure?.Kind);
        Assert.Contains("teams_send_chat_message", me.Failure!.Detail, StringComparison.Ordinal);
        Assert.Null(me.User);
    }

    [Fact]
    public async Task The_probe_answers_nothing_when_the_connector_offers_the_three_tools()
    {
        var probed = await Chats().ProbeAsync(Ct);

        Assert.Null(probed);
    }

    // One chat call is one Claude Code run, and every file it saved lies in that run's project
    // folder. Reading the listing must not delete the messages' files before they are read; the folder goes once all are read.
    [Fact]
    public async Task A_chat_whose_listing_and_messages_were_all_saved_to_files_is_read_whole_and_the_runs_folder_deleted_afterwards()
    {
        var saved = SavedToolResults.SaveAll(Fixture("chats-chat.jsonl"), _folder.Path, LoomCallFolder, Session);
        var chats = Chats(saved.Stream);
        Assert.Null(await chats.ProbeAsync(Ct));
        saved.Write();

        var read = await chats.ReadChatAsync(Listing, [First, Second], Ct);

        Assert.Null(read.Failure);
        Assert.Equal(7, read.Listing.Count);
        Assert.Equal([1796720400123L, 1796720520456L], read.Messages.Select(m => m.Id).Order());
        Assert.All(saved.Files, file => Assert.False(File.Exists(file)));
        Assert.False(Directory.Exists(Path.Combine(_folder.Path, LoomCallFolder)));
    }

    // Guard: reading a run's results together still refuses a file outside loom's own call folders, and leaves it.
    [Fact]
    public async Task A_chat_whose_message_was_saved_outside_looms_own_call_folder_is_not_understood_and_that_file_is_left()
    {
        const string UsersProject = "C--Users-dario-source-repos-billing";
        var saved = SavedToolResults.SaveAll(
            Fixture("chats-chat.jsonl"), _folder.Path, LoomCallFolder, Session, id => id == "toolu_03" ? UsersProject : null);
        var chats = Chats(saved.Stream);
        Assert.Null(await chats.ProbeAsync(Ct));
        saved.Write();

        var read = await chats.ReadChatAsync(Listing, [First, Second], Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.True(File.Exists(Path.Combine(_folder.Path, UsersProject, Session, "tool-results", "toolu_03.txt")));
    }


    private static DateTimeOffset At(int hour, int minute, int second = 0, int millisecond = 0) =>
        new(2026, 12, 8, hour, minute, second, millisecond, TimeSpan.Zero);

    private static string Flag(CliInvocation invocation, string flag)
    {
        var at = invocation.Arguments.ToList().IndexOf(flag);
        Assert.True(at >= 0, $"{flag} is missing");
        return invocation.Arguments[at + 1];
    }

    private static void AssertFlag(CliInvocation invocation, string flag, string value) => Assert.Equal(value, Flag(invocation, flag));

    /// <summary>
    /// Answers every invocation that allows no tool with the probe's stream, and the others with the calls' streams in order,
    /// the last one repeating; each stopped where the invocation stops, as the real wrapper does.
    /// </summary>
    private sealed class ProbeThenCalls(string probe, params string[] calls) : ICliProcess
    {
        private readonly FakeCliProcess _probes = FakeCliProcess.Printing(probe);
        private readonly FakeCliProcess _calls = FakeCliProcess.Printing(calls.Length == 0 ? [probe] : calls);

        public IReadOnlyList<CliInvocation> Probes => _probes.Invocations;

        public IReadOnlyList<CliInvocation> Calls => _calls.Invocations;

        public Task<CliResult> RunAsync(CliInvocation invocation, CancellationToken cancellationToken) =>
            invocation.Arguments.Contains("--allowedTools")
                ? _calls.RunAsync(invocation, cancellationToken)
                : _probes.RunAsync(invocation, cancellationToken);
    }
}
