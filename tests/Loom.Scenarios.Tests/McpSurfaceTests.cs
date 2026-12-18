using System.Reflection;
using System.Text;
using System.Text.Json;
using Loom.Core.Application;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// MCP is an adapter over the application layer. Its tools are derived from the
/// application's public methods by name (<c>ConfirmCandidateAsync</c> → <c>confirm_candidate</c>), so a command
/// added to the application and forgotten in MCP, or a tool with no command behind it, fails here.
/// </summary>
public sealed class McpSurfaceTests : IDisposable
{
    /// <summary>Application methods the host calls itself and MCP does not expose, each with its reason.</summary>
    private static readonly Dictionary<string, string> HostOnly = new(StringComparer.Ordinal)
    {
        ["run_poll"] = "the daemon's own tick runs polls; a poll on demand is not a panel command",
        ["read_calendar"] = "the daemon's own calendar schedule reads the calendar, as it runs polls",
        ["read_chats"] = "the daemon's own chats schedule reads the Teams chats, as it reads the calendar",

        // The tray's own protocol: MCP has list_decisions, answer_decision and defer_decision.
        ["get_flyout"] = "the tray API's read of what must be on screen; MCP lists the decisions instead",
        ["flyout_shown"] = "the tray reports what it shows, which MCP never shows",
        ["flyout_later"] = "the flyout's own \"later\"; MCP defers a decision with defer_decision",
        ["flyout_dismissed"] = "the tray reports its window closed, which MCP has no window to do",
        ["answer_candidate"] = "the digest card's one click; MCP keeps confirm_candidate and reject_candidate",
        ["get_panel"] = "the web panel's read; MCP lists the candidates and the decisions instead",
        ["preview_capture"] = "the capture box's reading while the user types; capture answers what it read",
        ["answer_step"] = "the panel list's one click; MCP keeps mark_step_done and drop_step",
        ["get_image"] = "an image's bytes go to the panel and the tray only; get_plan says a step has one",
        ["preview_transcript_file"] = "the panel's reading of a file it uploads, to propose its title and date before the user confirms them; add_transcript_file takes them from the session, never from the file",
        ["suggestions_shown"] = "the Suggestions tab reports the suggestions it showed, which MCP never shows",
        ["undo_capture"] = "the capture box's \"Undo\" of the line it just saved, which reopens a suggestion the line acted on; MCP keeps drop_step",
        ["skip_missing_transcripts"] = "the Meetings tab's \"Dismiss all\", kept to the panel; MCP keeps skip_transcript, one meeting at a time",
    };

    /// <summary>
    /// Application commands that run an action on a shared system. None exists: loom writes
    /// to no work tracker.
    /// </summary>
    private static readonly HashSet<string> SharedSystemCommands = new(StringComparer.Ordinal);

    private readonly DaemonFactory _daemon = new();

    public void Dispose() => _daemon.Dispose();

    [Fact]
    public async Task MCP_offers_a_tool_for_every_local_command_and_query_and_nothing_else()
    {
        var application = typeof(LoomApp)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name.EndsWith("Async", StringComparison.Ordinal))
            .Select(m => JsonNamingPolicy.SnakeCaseLower.ConvertName(m.Name[..^"Async".Length]))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Superset(HostOnly.Keys.ToHashSet(StringComparer.Ordinal), application);
        var expected = application.Except(HostOnly.Keys).Except(SharedSystemCommands).Order(StringComparer.Ordinal);
        await using var mcp = await _daemon.ConnectAsync();

        var tools = (await mcp.ToolNamesAsync()).Order(StringComparer.Ordinal);

        Assert.Equal(expected, tools);
    }

    [Fact]
    public async Task The_step_and_decision_commands_are_tools()
    {
        // Named here as well as derived above, so that the extension of the command set is visible.
        string[] added = ["add_private_item", "answer_decision", "bind_condition", "defer_decision", "drop_step", "edit_step", "list_decisions", "mark_step_done", "resurface_decision"];
        await using var mcp = await _daemon.ConnectAsync();

        Assert.Subset((await mcp.ToolNamesAsync()).ToHashSet(StringComparer.Ordinal), added.ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Merging_candidates_is_a_tool_a_local_command()
    {
        // Named here as well as derived above: merging is a local command, so a tool too.
        await using var mcp = await _daemon.ConnectAsync();

        Assert.Contains("merge_candidates", await mcp.ToolNamesAsync());
        Assert.DoesNotContain("merge_candidates", SharedSystemCommands);
        Assert.DoesNotContain("merge_candidates", HostOnly.Keys);
    }

    [Fact]
    public async Task Writing_a_line_down_is_a_tool_a_local_command_and_add_private_item_stays()
    {
        // Named here as well as derived above: MCP keeps add_private_item and gains capture.
        await using var mcp = await _daemon.ConnectAsync();

        Assert.Subset((await mcp.ToolNamesAsync()).ToHashSet(StringComparer.Ordinal), new HashSet<string>(["capture", "add_private_item"], StringComparer.Ordinal));
        Assert.DoesNotContain("capture", SharedSystemCommands);
        Assert.DoesNotContain("capture", HostOnly.Keys);
    }

    [Fact]
    public async Task Undoing_an_answer_is_a_tool_a_local_command_and_list_answers_reads_the_ids_it_takes()
    {
        // Named here as well as derived above: the daemon's undo is a local command, so a tool too, and
        // list_answers gives MCP the ids it takes.
        await using var mcp = await _daemon.ConnectAsync();

        Assert.Subset((await mcp.ToolNamesAsync()).ToHashSet(StringComparer.Ordinal), new HashSet<string>(["undo_answer", "list_answers"], StringComparer.Ordinal));
        Assert.DoesNotContain("undo_answer", SharedSystemCommands);
        Assert.DoesNotContain("undo_answer", HostOnly.Keys);
        Assert.DoesNotContain("list_answers", HostOnly.Keys);
    }

    [Fact]
    public async Task Reading_an_image_is_not_a_tool()
    {
        // Named here as well as derived above: MCP says a step has an image through
        // get_plan, and never gives its bytes.
        await using var mcp = await _daemon.ConnectAsync();

        Assert.DoesNotContain("get_image", await mcp.ToolNamesAsync());
        Assert.Contains("get_image", HostOnly.Keys);
    }

    [Fact]
    public async Task The_people_are_tools_local_commands_and_list_people_a_read()
    {
        // Named here as well as derived above: the user's people are kept through MCP as in the panel.
        string[] added = ["add_person", "edit_person", "list_people", "remove_person"];
        await using var mcp = await _daemon.ConnectAsync();

        Assert.Subset((await mcp.ToolNamesAsync()).ToHashSet(StringComparer.Ordinal), added.ToHashSet(StringComparer.Ordinal));
        Assert.DoesNotContain(added, SharedSystemCommands.Contains);
        Assert.DoesNotContain(added, HostOnly.ContainsKey);
    }

    [Fact]
    public async Task Meeting_memory_is_tools_local_commands_and_reads_and_add_transcript_requires_its_subject_and_start()
    {
        // Named here as well as derived above: a transcript given by hand and
        // the meetings kept are local commands and reads; search came (named in its own test below).
        string[] commands = ["add_transcript", "delete_meeting"];
        string[] reads = ["get_meeting", "list_meetings"];
        await using var mcp = await _daemon.ConnectAsync();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Subset(names, commands.Concat(reads).ToHashSet(StringComparer.Ordinal));
        Assert.DoesNotContain(commands.Concat(reads), SharedSystemCommands.Contains);
        Assert.DoesNotContain(commands.Concat(reads), HostOnly.ContainsKey);
        var add = tools.Single(t => t.Name == "add_transcript").ProtocolTool.InputSchema;
        Assert.Equal(
            ["start", "subject", "text"],
            add.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["attendees", "end", "event", "start", "subject", "text"],
            add.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_transcript_watches_skip_transcript_is_a_local_command_taking_the_event_and_add_transcript_an_optional_event()
    {
        // Named here as well as derived above: a missing transcript is answered
        // through MCP as in the panel; list_meetings carries the watches, so no other read is added.
        await using var mcp = await _daemon.ConnectAsync();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("skip_transcript", names);
        Assert.DoesNotContain("skip_transcript", SharedSystemCommands);
        Assert.DoesNotContain("skip_transcript", HostOnly.Keys);
        Assert.DoesNotContain(names, n => n.Contains("watch", StringComparison.Ordinal));
        var skip = tools.Single(t => t.Name == "skip_transcript").ProtocolTool.InputSchema;
        Assert.Equal(["event"], skip.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        var add = tools.Single(t => t.Name == "add_transcript").ProtocolTool.InputSchema;
        Assert.DoesNotContain("event", add.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public async Task Fetch_transcript_is_a_local_command_taking_the_event()
    {
        // Named here as well as derived above: "Take it from Fireflies" (or "from Teams") is
        // answered through MCP as in the panel, by the event alone; list_meetings carries each watch's source and the other
        // source's answer, so no other read is added.
        await using var mcp = await _daemon.ConnectAsync();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("fetch_transcript", names);
        Assert.DoesNotContain("fetch_transcript", SharedSystemCommands);
        Assert.DoesNotContain("fetch_transcript", HostOnly.Keys);
        Assert.DoesNotContain(names, n => n.Contains("fireflies", StringComparison.OrdinalIgnoreCase));
        var fetch = tools.Single(t => t.Name == "fetch_transcript").ProtocolTool.InputSchema;
        Assert.Equal(["event"], fetch.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(["event"], fetch.GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Add_transcript_file_is_a_local_command_requiring_the_path_the_subject_and_the_start()
    {
        // Named here as well as derived above: a write, with the parameters
        // of add_transcript but the path for the text; the subject and the start are never read from the file, so they are
        // required. The panel's preview is not a tool.
        await using var mcp = await _daemon.ConnectAsync();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var tool = tools.Single(t => t.Name == "add_transcript_file");
        Assert.False(tool.ProtocolTool.Annotations?.ReadOnlyHint == true, "add_transcript_file is a write");
        Assert.DoesNotContain("add_transcript_file", SharedSystemCommands);
        Assert.DoesNotContain("add_transcript_file", HostOnly.Keys);
        Assert.DoesNotContain(tools, t => t.Name == "preview_transcript_file");
        var input = tool.ProtocolTool.InputSchema;
        Assert.Equal(
            ["path", "start", "subject"],
            input.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["attendees", "end", "event", "path", "start", "subject"],
            input.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Search_meetings_and_recall_are_reads_taking_the_query_and_the_question()
    {
        // Named here as well as derived above: both are reads, the search
        // with no LLM call, recall with one; get_meeting is unchanged.
        await using var mcp = await _daemon.ConnectAsync();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        foreach (var (name, parameter) in new[] { ("search_meetings", "query"), ("recall", "question") })
        {
            var tool = tools.Single(t => t.Name == name);
            Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint == true, $"{name} is a read");
            Assert.DoesNotContain(name, SharedSystemCommands);
            Assert.DoesNotContain(name, HostOnly.Keys);
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), $"{name} says what it answers");
            var input = tool.ProtocolTool.InputSchema;
            Assert.Equal([parameter], input.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
            Assert.Equal([parameter], input.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        }

        Assert.Contains("covered", tools.Single(t => t.Name == "recall").Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_meetings_and_recall_tell_the_session_of_the_words_one_letter_apart_they_also_search_under_variants()
    {
        // The answer gains variants, so a session reading the descriptions
        // learns why a passage holding none of the query's words was found. Both stay reads with their one parameter.
        await using var mcp = await _daemon.ConnectAsync();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        foreach (var name in new[] { "search_meetings", "recall" })
        {
            Assert.Contains("variants", tools.Single(t => t.Name == name).Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_suggestions_are_read_by_state_ignored_shown_again_by_type_and_acted_on_through_capture()
    {
        // Named here as well as derived above: list_suggestions stays a read and
        // takes an optional state; ignoring and showing a type again are local commands; capture takes the suggestion it acts
        // on. The panel's report of what it showed is not a tool.
        await using var mcp = await _daemon.ConnectAsync();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        var list = tools.Single(t => t.Name == "list_suggestions").ProtocolTool;
        Assert.True(list.Annotations?.ReadOnlyHint == true, "list_suggestions is a read");
        Assert.Equal(["state"], list.InputSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.False(list.InputSchema.TryGetProperty("required", out var listRequired) && listRequired.GetArrayLength() > 0, "the state is optional");
        foreach (var (name, parameter) in new[] { ("ignore_suggestion", "suggestionId"), ("show_suggestion_type", "type") })
        {
            var tool = tools.Single(t => t.Name == name).ProtocolTool;
            Assert.False(tool.Annotations?.ReadOnlyHint == true, $"{name} is a write");
            Assert.DoesNotContain(name, SharedSystemCommands);
            Assert.DoesNotContain(name, HostOnly.Keys);
            Assert.Equal([parameter], tool.InputSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        }

        var capture = tools.Single(t => t.Name == "capture").ProtocolTool.InputSchema;
        Assert.Contains("suggestion", capture.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("suggestion", capture.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.DoesNotContain(tools, t => t.Name == "suggestions_shown");
    }

    [Fact]
    public async Task The_mention_read_and_retry_are_tools()
    {
        // Named here as well as derived above: the mentions kept are read through MCP, and those not analysed are retried.
        string[] added = ["list_mentions", "retry_mentions"];
        await using var mcp = await _daemon.ConnectAsync();

        Assert.Subset((await mcp.ToolNamesAsync()).ToHashSet(StringComparer.Ordinal), added.ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Read_tools_are_marked_read_only_and_command_tools_are_not()
    {
        string[] reads = ["get_meeting", "get_plan", "get_status", "list_analyses", "list_answers", "list_candidates", "list_decisions", "list_excerpts", "list_meetings", "list_mentions", "list_people", "list_plans", "list_suggestions", "recall", "search_meetings"];
        await using var mcp = await _daemon.ConnectAsync();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        foreach (var tool in tools)
        {
            // A read that marks a candidate as presented writes only to loom's own noise log, never to a source.
            Assert.Equal(reads.Contains(tool.Name), tool.ProtocolTool.Annotations?.ReadOnlyHint == true);
        }
    }
    // ---- A null entry in a list of a tool's input ----
    // One rule for every list of an MCP tool's input, one test per tool. A null entry is a
    // tool error that names the list holding it, and nothing is changed. The lists of ids already answer a null entry as a
    // bad id: their tests are guards.

    private const string Vtt = "WEBVTT\n\n00:00:03.000 --> 00:00:05.000\n<v Elena Rossi>We keep the retention at ninety days.</v>\n";

    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private async Task<string> CandidateAsync(LoomMcp mcp, string description = "Send the retention ADR")
    {
        await Polls.StartedAsync(mcp);
        _daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate(description, Thursday)));
        return (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
    }

    private static async Task<string> PlanAsync(LoomMcp mcp, string planId) =>
        (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetRawText();

    private static string StepOf(string plan) => JsonDocument.Parse(plan).RootElement.GetProperty("steps")[0].GetProperty("id").GetString()!;

    [Fact]
    public async Task Answer_decision_with_a_null_answer_is_an_error_naming_the_answers_and_the_decision_stays_open()
    {
        await using var mcp = await _daemon.ConnectAsync();
        var planId = await CandidateAsync(mcp);
        await mcp.CallAsync("confirm_candidate", new { planId });
        await Polls.AtAsync(_daemon, mcp, new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero));
        var decisionId = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("id").GetString()!;

        var error = await mcp.CallFailingAsync("answer_decision", new { decisionId, answers = new object?[] { null } });

        Assert.Contains("answers", error, StringComparison.Ordinal);
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal((decisionId, "open"), (decision.GetProperty("id").GetString(), decision.GetProperty("disposition").GetString()));
    }

    [Theory]
    [InlineData("changes")]
    [InlineData("references")]
    public async Task Edit_candidate_with_a_null_entry_is_an_error_naming_its_list_and_the_candidate_is_unchanged(string list)
    {
        await using var mcp = await _daemon.ConnectAsync();
        var planId = await CandidateAsync(mcp);
        var before = await PlanAsync(mcp, planId);
        object arguments = list == "changes"
            ? new { planId, changes = new object?[] { null } }
            : new { planId, changes = new[] { new { stepId = StepOf(before), references = new string?[] { "PR 1301", null } } } };

        var error = await mcp.CallFailingAsync("edit_candidate", arguments);

        Assert.Contains(list, error, StringComparison.Ordinal);
        Assert.Equal(before, await PlanAsync(mcp, planId));
    }

    [Theory]
    [InlineData("changes")]
    [InlineData("bindings")]
    [InlineData("owners")]
    public async Task Confirm_candidate_with_a_null_entry_is_an_error_naming_its_list_and_the_candidate_stays_one(string list)
    {
        await using var mcp = await _daemon.ConnectAsync();
        var planId = await CandidateAsync(mcp);
        var before = await PlanAsync(mcp, planId);
        object arguments = list switch
        {
            "changes" => new { planId, changes = new object?[] { null } },
            "bindings" => new { planId, bindings = new object?[] { null } },
            _ => new { planId, owners = new object?[] { null } },
        };

        var error = await mcp.CallFailingAsync("confirm_candidate", arguments);

        Assert.Contains(list, error, StringComparison.Ordinal);
        Assert.Equal(before, await PlanAsync(mcp, planId));
    }

    // Guard: a null step id to remove is a bad step id today, on both tools, and nothing is changed.
    [Theory]
    [InlineData("edit_candidate")]
    [InlineData("confirm_candidate")]
    public async Task A_null_step_id_to_remove_is_an_error_and_the_candidate_is_unchanged(string tool)
    {
        await using var mcp = await _daemon.ConnectAsync();
        var planId = await CandidateAsync(mcp);
        var before = await PlanAsync(mcp, planId);

        await mcp.CallFailingAsync(tool, new { planId, removedSteps = new string?[] { null } });

        Assert.Equal(before, await PlanAsync(mcp, planId));
    }

    // Guard: a null plan id is a bad plan id today, and nothing is merged.
    [Fact]
    public async Task Merge_candidates_with_a_null_plan_id_is_an_error_and_nothing_is_merged()
    {
        await using var mcp = await _daemon.ConnectAsync();
        var first = await CandidateAsync(mcp, "Write the ADR");
        var second = await CandidateAsync(mcp, "Send it to Anna");
        var before = (await PlanAsync(mcp, first), await PlanAsync(mcp, second));

        await mcp.CallFailingAsync("merge_candidates", new { planIds = new string?[] { first, second, null } });

        Assert.Equal(before, (await PlanAsync(mcp, first), await PlanAsync(mcp, second)));
    }

    [Fact]
    public async Task Add_transcript_with_a_null_attendee_is_an_error_naming_the_attendees_and_no_meeting_is_kept()
    {
        await using var mcp = await _daemon.ConnectAsync();
        _daemon.Extraction.AlwaysYields(Extracted.Nothing());

        var error = await mcp.CallFailingAsync(
            "add_transcript",
            new { text = Vtt, subject = "Export sync", start = "2026-11-03T14:00:00+00:00", attendees = new string?[] { "Elena Rossi", null } });

        Assert.Contains("attendees", error, StringComparison.Ordinal);
        Assert.Empty((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
    }

    [Fact]
    public async Task Add_transcript_file_with_a_null_attendee_is_an_error_naming_the_attendees_and_no_meeting_is_kept()
    {
        await using var mcp = await _daemon.ConnectAsync();
        _daemon.Extraction.AlwaysYields(Extracted.Nothing());
        using var files = new TempFolder();
        var path = files.File("export-sync.vtt");
        await File.WriteAllTextAsync(path, Vtt, new UTF8Encoding(false), TestContext.Current.CancellationToken);

        var error = await mcp.CallFailingAsync(
            "add_transcript_file",
            new { path, subject = "Export sync", start = "2026-11-03T14:00:00+00:00", attendees = new string?[] { "Elena Rossi", null } });

        Assert.Contains("attendees", error, StringComparison.Ordinal);
        Assert.Empty((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
    }

}
