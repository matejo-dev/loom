using System.Text.Json;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Contracts.Tests.ClaudeCode;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Sources.M365;
using Loom.Testing;

namespace Loom.Contracts.Tests.M365;

/// <summary>
/// The Microsoft 365 calendar adapter on recorded <c>stream-json</c> outputs, sanitized and invented,
/// through the real runner over a fake process: the probe and the deny list built from it, read-only and fail-closed,
/// the connector gone, paging with <c>nextOffset</c>, a result saved to a file, the time pairs, and
/// what is kept of an event (never its summary or location). No call reaches Claude Code.
/// </summary>
public sealed class M365CalendarTests : IDisposable
{
    private const string Model = "claude-haiku-5-5";
    private const string LoomCallFolder = "C--Users-dario-AppData-Local-Temp-loom-cli-0f3c9a1e5b7d4c2a8e6f1b3d5a7c9e0f";
    private const string Session = "5b0c2e7a-0000-4000-8000-000000000001";

    private static readonly DateTimeOffset From = new(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Until = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Projects => _folder.Path;

    // Every call also passes --setting-sources "": the user's CLAUDE.md, settings and hooks stay out of loom's calls.
    [Fact]
    public async Task The_probe_stops_at_the_init_and_the_read_may_call_only_the_calendar_tool_with_every_other_server_and_tool_denied()
    {
        var process = FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read.jsonl"));

        await Calendar(process).ReadAsync(From, Until, Ct);

        Assert.Equal(2, process.Invocations.Count);
        var probe = process.Invocations[0];
        var read = process.Invocations[1];
        foreach (var call in new[] { probe, read })
        {
            Assert.Equal(["-p", "--output-format", "stream-json", "--verbose"], call.Arguments.Take(4));
            AssertFlag(call, "--model", Model);
            AssertFlag(call, "--tools", "");
            AssertFlag(call, "--permission-mode", "dontAsk");
            AssertFlag(call, "--setting-sources", "");
            AssertFlag(call, "--system-prompt", "You call one read-only tool exactly as asked and then reply DONE. You never restate its data.");
            Assert.Contains("--no-session-persistence", call.Arguments);
            Assert.Contains("ANTHROPIC_*", call.RemovedVariables);
            Assert.Contains("CLAUDE*", call.RemovedVariables);
            Assert.Contains("MCP_CONNECTION_NONBLOCKING", call.RemovedVariables);
            Assert.NotNull(call.StopAtLine);

            // Only the connector is loaded, by its URL, and Claude Code waits for it before its init event (Claude Code
            // 2.1.332 otherwise prints the init before any claude.ai connector has connected).
            AssertFlag(call, "--settings", """{"allowedMcpServers":[{"serverUrl":"https://microsoft365.mcp.claude.com/*"}]}""");
            Assert.Equal("0", call.AddedVariables["MCP_CONNECTION_NONBLOCKING"]);
        }

        Assert.DoesNotContain("--allowedTools", probe.Arguments);
        AssertFlag(read, "--allowedTools", M365Fixture.CalendarTool);
        // Every other server as a whole, one waiting for its sign-in included, then every tool the probe saw but the calendar
        // tool, one by one, a server's tools named on their own as well.
        AssertFlag(
            read,
            "--disallowedTools",
            "mcp__claude_ai_Example_Notes,mcp__claude_ai_Example_Wiki,"
            + "mcp__claude_ai_Microsoft_365__get_me,mcp__claude_ai_Microsoft_365__outlook_email_search,"
            + "mcp__claude_ai_Microsoft_365__teams_send_chat_message,mcp__claude_ai_Microsoft_365__teams_create_chat,"
            + "mcp__claude_ai_Example_Notes__create_page,mcp__claude_ai_Example_Notes__search");
        Assert.Contains("outlook_calendar_search", read.StandardInput, StringComparison.Ordinal);
        Assert.Contains("query '*'", read.StandardInput, StringComparison.Ordinal);
        Assert.Contains("afterDateTime '2026-11-24T00:00:00+00:00'", read.StandardInput, StringComparison.Ordinal);
        Assert.Contains("beforeDateTime '2026-12-03T00:00:00+00:00'", read.StandardInput, StringComparison.Ordinal);
        Assert.Contains("limit 25", read.StandardInput, StringComparison.Ordinal);
        Assert.Contains("order 'oldest'", read.StandardInput, StringComparison.Ordinal);
        Assert.Contains("offset 0", read.StandardInput, StringComparison.Ordinal);
        Assert.Contains("nextOffset", read.StandardInput, StringComparison.Ordinal);
    }

    // The background read for a person is one call of the same read-only
    // tool, with the connector's attendee filter, oldest first, one page of 25, and the pages after it are not followed.
    // The filter is put into the prompt verbatim: the core gives only a plain address or a word of letters.
    [Theory]
    [InlineData("sara.galli@example.com")]
    [InlineData("m.bianchi+loom@example.com")]
    [InlineData("niccolò")]
    public async Task The_read_for_a_person_asks_the_calendar_tool_once_with_the_attendee_filter_one_page_oldest_first_and_keeps_its_events(string filter)
    {
        var process = FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), ReadFor(filter));

        var read = await Calendar(process).ReadWithAsync(filter, From, Until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(6, read.Events.Count);
        Assert.Equal(2, process.Invocations.Count);
        var call = process.Invocations[1];
        AssertFlag(call, "--allowedTools", M365Fixture.CalendarTool);
        AssertFlag(call, "--model", Model);
        Assert.Contains("outlook_calendar_search", call.StandardInput, StringComparison.Ordinal);
        Assert.Contains($"attendee '{filter}'", call.StandardInput, StringComparison.Ordinal);
        Assert.Contains("afterDateTime '2026-11-24T00:00:00+00:00'", call.StandardInput, StringComparison.Ordinal);
        Assert.Contains("beforeDateTime '2026-12-03T00:00:00+00:00'", call.StandardInput, StringComparison.Ordinal);
        Assert.Contains("limit 25", call.StandardInput, StringComparison.Ordinal);
        Assert.Contains("order 'oldest'", call.StandardInput, StringComparison.Ordinal);
        Assert.DoesNotContain("nextOffset", call.StandardInput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_deny_list_is_built_once_and_later_reads_do_not_probe_again()
    {
        var process = FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read.jsonl"));
        var calendar = Calendar(process);

        await calendar.ReadAsync(From, Until, Ct);
        await calendar.ReadAsync(From, Until, Ct);

        Assert.Equal(3, process.Invocations.Count);
        Assert.Contains("--allowedTools", process.Invocations[2].Arguments);
    }

    [Fact]
    public async Task Every_event_is_kept_with_its_times_as_instants_its_people_and_how_it_shows_never_its_summary_or_location()
    {
        var read = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read.jsonl")))
            .ReadAsync(From, Until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(
            [
                ("Billing sync", "busy", false, false),
                ("Ledger review", "tentative", false, false),
                ("Dentist", "oof", false, false),
                ("Focus time", "free", false, false),
                ("Company holiday", "busy", true, false),
                ("Billing retro", "busy", false, true),
            ],
            read.Events.Select(e => (e.Subject, e.ShowAs, e.IsAllDay, e.IsCancelled)));
        var sync = read.Events[0];
        Assert.Equal("AAMkAGEx-evt-1", sync.Id);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero), sync.Start);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 9, 30, 0, TimeSpan.Zero), sync.End);
        Assert.Equal(new CalendarPerson("Rossi, Elena", "elena.rossi@example.com"), sync.Organizer);
        Assert.Equal(
            [new CalendarPerson("Conti, Dario", "dario.conti@example.com"), new CalendarPerson("Ferri, Anna", "anna.ferri@example.com")],
            sync.Attendees);
        Assert.Equal("https://outlook.example.com/calendar/item/AAMkAGEx-evt-1", sync.WebLink);

        var kept = JsonSerializer.Serialize(read.Events);
        Assert.DoesNotContain("Passcode", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("meetup-join", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft Teams Meeting", kept, StringComparison.Ordinal);
    }

    // A meeting chat is named after the event whose join link carries its thread, so the read keeps the
    // thread decoded from the join link in the summary, and nothing else of the link.
    [Fact]
    public async Task Every_event_keeps_the_chat_thread_its_join_link_carries_decoded_and_nothing_else_of_the_link()
    {
        var read = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read.jsonl")))
            .ReadAsync(From, Until, Ct);

        Assert.Equal(
            ["19:meeting-evt-1", "19:meeting-evt-2", "19:meeting-evt-3", "19:meeting-evt-4", "19:meeting-evt-5", "19:meeting-evt-6"],
            read.Events.Select(e => e.ChatThread));
        Assert.DoesNotContain("meetup-join", JsonSerializer.Serialize(read.Events), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_reports_its_call_on_the_subscription_with_the_model_tokens_and_cost_and_the_probe_none()
    {
        var read = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read.jsonl")))
            .ReadAsync(From, Until, Ct);

        Assert.Equal(
            new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, Model, 12, 21400, 9800, 96, 0.031),
            Assert.Single(read.Calls));
    }

    [Fact]
    public async Task Pages_read_in_one_call_are_followed_by_their_next_offset()
    {
        var process = FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read-paged.jsonl"));

        var read = await Calendar(process).ReadAsync(From, Until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(["Billing sync", "Ledger review", "Dentist"], read.Events.Select(e => e.Subject));
        Assert.Equal(2, process.Invocations.Count);
    }

    [Fact]
    public async Task A_call_that_stops_before_the_last_page_is_followed_by_one_from_the_offset_it_was_given()
    {
        var process = FakeCliProcess.Printing(
            M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read-first-page-only.jsonl"), M365Fixture.Read("calendar-read-from-offset-2.jsonl"));

        var read = await Calendar(process).ReadAsync(From, Until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(["Billing sync", "Ledger review", "Dentist"], read.Events.Select(e => e.Subject));
        Assert.Equal(3, process.Invocations.Count);
        Assert.Contains("offset 2", process.Invocations[2].StandardInput, StringComparison.Ordinal);
        Assert.Equal(2, read.Calls.Count);
    }

    [Fact]
    public async Task A_read_whose_init_offers_a_tool_that_is_not_a_read_is_stopped_there_and_the_calendar_is_not_available()
    {
        var process = FakeCliProcess.Printing(
            M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read-write-tool-offered.jsonl"), M365Fixture.Read("probe.jsonl"),
            M365Fixture.Read("calendar-read.jsonl"));
        var calendar = Calendar(process);

        var refused = await calendar.ReadAsync(From, Until, Ct);

        // The read-only guard's refusal has its own kind.
        Assert.Equal(SourceFailureKind.NotReadOnly, refused.Failure?.Kind);
        Assert.Contains("teams_send_chat_message", refused.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(refused.Events);
        Assert.Empty(refused.Calls);

        // The deny list is built again from a new probe before the next read.
        var again = await calendar.ReadAsync(From, Until, Ct);
        Assert.Null(again.Failure);
        Assert.Equal(4, process.Invocations.Count);
        Assert.DoesNotContain("--allowedTools", process.Invocations[2].Arguments);
    }

    [Fact]
    public async Task A_read_whose_init_offers_a_tool_of_another_server_that_appeared_after_the_probe_is_refused_at_the_init()
    {
        var process = FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read-late-tool.jsonl"));

        var refused = await Calendar(process).ReadAsync(From, Until, Ct);

        Assert.Equal(SourceFailureKind.NotReadOnly, refused.Failure?.Kind);
        Assert.Contains("mcp__claude_ai_Example_Notes__get_brand_context", refused.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(refused.Calls);
    }

    [Fact]
    public async Task Each_text_block_is_one_item_and_a_last_item_with_only_the_total_ends_the_pages()
    {
        var process = FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read.jsonl"));

        var read = await Calendar(process).ReadAsync(From, Until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(6, read.Events.Count);
        Assert.Equal(2, process.Invocations.Count);
    }

    [Theory]
    [InlineData("""{"moreResults":false,"nextOffset":null,"totalResultCount":3,"note":null}""", null)]
    [InlineData("""{"totalResultCount":3}""", null)]
    [InlineData("""{"moreResults":true,"nextOffset":25,"totalResultCount":29,"note":"More events match."}""", 25)]
    public void The_closing_item_says_whether_another_page_follows(string closing, int? next)
    {
        var page = CalendarPage.Parse([closing], M365Fixture.FindZone);

        Assert.Null(page.Failure);
        Assert.Equal(next, page.NextOffset);
    }

    [Theory]
    [InlineData("""[{"totalResultCount":3}]""")]
    [InlineData("""{"events":[]}""")]
    [InlineData("No events found.")]
    public void A_block_that_is_neither_one_event_nor_the_closing_item_is_not_understood(string block)
    {
        Assert.NotNull(CalendarPage.Parse([block], M365Fixture.FindZone).Failure);
    }

    [Fact]
    public async Task Without_the_connectors_calendar_tool_the_probe_and_the_read_say_not_available()
    {
        var probe = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe-no-connector.jsonl"))).ProbeAsync(Ct);
        var read = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read-no-connector.jsonl")))
            .ReadAsync(From, Until, Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, probe.Failure?.Kind);
        Assert.Equal(SourceFailureKind.NotAvailable, read.Failure?.Kind);
    }

    [Fact]
    public async Task A_connector_whose_sign_in_expired_is_not_available_and_says_to_connect_it_again_on_claude_ai()
    {
        // The connector listed with the status "needs-auth" and offering only its authenticate
        // tool. Only the user can sign in again, so the notice says where.
        var probe = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe-needs-auth.jsonl"))).ProbeAsync(Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, probe.Failure?.Kind);
        Assert.Contains("needs to be signed in again", probe.Failure!.Detail, StringComparison.Ordinal);
        Assert.Contains("claude.ai", probe.Failure.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_probe_that_finds_the_calendar_tool_answers_with_no_event_and_no_call()
    {
        var probe = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"))).ProbeAsync(Ct);

        Assert.Null(probe.Failure);
        Assert.Empty(probe.Events);
        Assert.Empty(probe.Calls);
    }

    [Fact]
    public async Task A_result_saved_to_a_file_of_looms_own_call_is_read_from_it_and_the_file_deleted_in_the_same_read()
    {
        // Probed first, as at start: the sweep runs then, and Claude Code saves the result during the read.
        var calendar = Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), Oversized(SavedPath(LoomCallFolder))));
        await calendar.ProbeAsync(Ct);
        var saved = SavedResult(LoomCallFolder);

        var read = await calendar.ReadAsync(From, Until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(["Planning slot 0", "Planning slot 1", "Planning slot 2", "Planning slot 3"], read.Events.Select(e => e.Subject));
        Assert.False(File.Exists(saved));
        Assert.False(Directory.Exists(Path.Combine(Projects, LoomCallFolder)));
    }

    [Fact]
    public async Task A_result_over_the_tool_token_limit_is_read_from_the_file_Claude_Code_names_and_the_file_deleted()
    {
        // A result over the tool token limit is replaced by an error text
        // naming the file, as a plain string, with a full stop right after the path.
        var calendar = Calendar(FakeCliProcess.Printing(
            M365Fixture.Read("probe.jsonl"), Saved("calendar-read-over-token-limit.jsonl", SavedPath(LoomCallFolder))));
        await calendar.ProbeAsync(Ct);
        var saved = SavedResult(LoomCallFolder);

        var read = await calendar.ReadAsync(From, Until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(["Planning slot 0", "Planning slot 1", "Planning slot 2", "Planning slot 3"], read.Events.Select(e => e.Subject));
        Assert.False(File.Exists(saved));
        Assert.False(Directory.Exists(Path.Combine(Projects, LoomCallFolder)));
    }

    [Fact]
    public async Task A_result_saved_outside_looms_own_call_folder_is_neither_read_nor_deleted()
    {
        var saved = SavedResult("C--Users-dario-source-repos-billing");
        var calendar = Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), Oversized(saved)));
        await calendar.ProbeAsync(Ct);

        var read = await calendar.ReadAsync(From, Until, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.True(File.Exists(saved));
    }

    // A run that paged saved each page to a file of its own project folder; reading the first page
    // must not delete the second before it is read.
    [Fact]
    public async Task Pages_of_one_run_all_saved_to_files_are_read_together_and_the_runs_folder_deleted_afterwards()
    {
        var saved = SavedToolResults.SaveAll(M365Fixture.Read("calendar-read-paged.jsonl"), Projects, LoomCallFolder, Session);
        var calendar = Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), saved.Stream));
        await calendar.ProbeAsync(Ct);
        saved.Write();

        var read = await calendar.ReadAsync(From, Until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(["Billing sync", "Ledger review", "Dentist"], read.Events.Select(e => e.Subject));
        Assert.Equal(2, saved.Files.Count);
        Assert.All(saved.Files, file => Assert.False(File.Exists(file)));
        Assert.False(Directory.Exists(Path.Combine(Projects, LoomCallFolder)));
    }


    [Fact]
    public async Task Results_left_by_an_earlier_call_are_swept_at_the_first_call_and_other_projects_are_left_alone()
    {
        var leftover = SavedResult(LoomCallFolder);
        var users = SavedResult("C--Users-dario-source-repos-billing");

        await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"))).ProbeAsync(Ct);

        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(users));
    }

    [Fact]
    public async Task Times_in_a_zone_with_summer_time_become_the_right_instants()
    {
        var read = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read-zoned.jsonl")))
            .ReadAsync(From, Until, Ct);

        Assert.Equal(
            [
                (new DateTimeOffset(2026, 7, 15, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.Zero)),
                (new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero)),
            ],
            read.Events.Select(e => (e.Start, e.End)));
    }

    [Fact]
    public async Task A_zone_the_system_does_not_know_makes_the_read_not_understood_rather_than_wrong()
    {
        var read = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read-unknown-zone.jsonl")))
            .ReadAsync(From, Until, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.Contains("Atlantis Standard Time", read.Failure!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tool_error_or_an_error_result_is_a_calendar_that_could_not_be_reached()
    {
        var toolError = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read-tool-error.jsonl")))
            .ReadAsync(From, Until, Ct);
        var limit = M365Fixture.Read("calendar-read.jsonl")
            .Replace("\"subtype\":\"success\",\"is_error\":false", "\"subtype\":\"error_during_execution\",\"is_error\":true", StringComparison.Ordinal);
        var errorResult = await Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), limit)).ReadAsync(From, Until, Ct);

        Assert.Equal(SourceFailureKind.Unreachable, toolError.Failure?.Kind);
        Assert.Contains("503", toolError.Failure!.Detail, StringComparison.Ordinal);
        Assert.Equal(SourceFailureKind.Unreachable, errorResult.Failure?.Kind);
    }

    // Loom reads the tool's raw results, so it must also know they answer the window it
    // asked for. A model that searched another range (yesterday's, another day) returns a page loom would take as the
    // window's: transcript watches whose meeting is "gone from the calendar" would end, bound meetings would be "no longer
    // in the calendar". The read fails instead, as the chat read fails on URIs it was not given.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_read_whose_tool_call_searched_another_window_than_the_one_asked_is_not_understood_and_keeps_none_of_its_events(bool forAPerson)
    {
        // The recording searched From to Until; loom asks for the day after.
        var (from, until) = (From.AddDays(1), Until.AddDays(1));
        var calendar = Calendar(FakeCliProcess.Printing(
            M365Fixture.Read("probe.jsonl"), forAPerson ? ReadFor("sara.galli@example.com") : M365Fixture.Read("calendar-read.jsonl")));

        var read = forAPerson
            ? await calendar.ReadWithAsync("sara.galli@example.com", from, until, Ct)
            : await calendar.ReadAsync(from, until, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.Empty(read.Events);
        Assert.Single(read.Calls);
    }

    // The model may write the same instants with another offset; the window is compared as
    // instants, not as text.
    [Fact]
    public async Task A_tool_call_that_writes_the_window_asked_with_another_offset_is_the_same_window()
    {
        var calendar = Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), M365Fixture.Read("calendar-read.jsonl")));

        var read = await calendar.ReadAsync(From.ToOffset(TimeSpan.FromHours(1)), Until.ToOffset(TimeSpan.FromHours(1)), Ct);

        Assert.Null(read.Failure);
        Assert.Equal(6, read.Events.Count);
    }

    // A read for a person whose model answered DONE without calling the tool has read
    // nothing, which is not "no meeting with that person".
    [Fact]
    public async Task A_read_for_a_person_whose_model_made_no_tool_call_is_not_understood_rather_than_no_meeting()
    {
        var lines = M365Fixture.Read("calendar-read.jsonl").ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var noCall = lines[0] + "\n" + lines[^1] + "\n";
        var calendar = Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), noCall));

        var read = await calendar.ReadWithAsync("sara.galli@example.com", From, Until, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.Empty(read.Events);
    }

    // The attendee filter: a call without the filter, or with
    // another person's, returns the first 25 events of the window whoever attends them, and a meeting with the person later
    // in the window would be missed in silence. The read fails instead, its call kept.
    [Theory]
    [InlineData(null)]
    [InlineData("anna.ferri@example.com")]
    public async Task A_read_for_a_person_whose_tool_call_lacks_the_attendee_filter_or_names_another_is_not_understood(string? asked)
    {
        var recording = asked is null ? M365Fixture.Read("calendar-read.jsonl") : ReadFor(asked);
        var calendar = Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), recording));

        var read = await calendar.ReadWithAsync("sara.galli@example.com", From, Until, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.Empty(read.Events);
        Assert.Single(read.Calls);
    }

    // The core asks with the clock's time, to the tick, while the
    // prompt writes the window to the second. The window is asked and checked to the second, so that the model's faithful
    // echo of the prompt is the window asked.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_window_asked_with_sub_second_ticks_is_asked_and_checked_to_the_second(bool forAPerson)
    {
        var (from, until) = (From.AddTicks(4_821_234), Until.AddTicks(4_821_234));
        var process = FakeCliProcess.Printing(
            M365Fixture.Read("probe.jsonl"), forAPerson ? ReadFor("sara.galli@example.com") : M365Fixture.Read("calendar-read.jsonl"));
        var calendar = Calendar(process);

        var read = forAPerson
            ? await calendar.ReadWithAsync("sara.galli@example.com", from, until, Ct)
            : await calendar.ReadAsync(from, until, Ct);

        Assert.Null(read.Failure);
        Assert.Equal(6, read.Events.Count);
        Assert.Contains("afterDateTime '2026-11-24T00:00:00+00:00'", process.Invocations[1].StandardInput, StringComparison.Ordinal);
        Assert.Contains("beforeDateTime '2026-12-03T00:00:00+00:00'", process.Invocations[1].StandardInput, StringComparison.Ordinal);
    }

    // A call is checked for exactly the arguments asked,
    // so a plain read whose call filtered by a person, or searched for something other than every event, returns a page
    // that is not the whole window, and fails; so does a read for a person whose call searched for something else.
    [Theory]
    [InlineData("attendee", false)]
    [InlineData("query", false)]
    [InlineData("query", true)]
    public async Task A_read_whose_tool_call_adds_an_attendee_filter_not_asked_or_another_query_is_not_understood(string changed, bool forAPerson)
    {
        var recording = (changed == "attendee" || forAPerson ? ReadFor("sara.galli@example.com") : M365Fixture.Read("calendar-read.jsonl"))
            .Replace("\"query\":\"*\"", changed == "query" ? "\"query\":\"standup\"" : "\"query\":\"*\"", StringComparison.Ordinal);
        var calendar = Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), recording));

        var read = forAPerson
            ? await calendar.ReadWithAsync("sara.galli@example.com", From, Until, Ct)
            : await calendar.ReadAsync(From, Until, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.Empty(read.Events);
        Assert.Single(read.Calls);
    }

    // A time written with no offset is a wall-clock time in no
    // known zone, which a parser would read in the machine's own; it is not the window asked, whichever machine reads it.
    // Written here in this machine's local time, the one reading that would otherwise pass.
    [Fact]
    public async Task A_tool_call_that_writes_the_window_with_no_offset_is_not_understood()
    {
        static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var recording = M365Fixture.Read("calendar-read.jsonl")
            .Replace("\"2026-11-24T00:00:00+00:00\"", "\"" + Local(From) + "\"", StringComparison.Ordinal)
            .Replace("\"2026-12-03T00:00:00+00:00\"", "\"" + Local(Until) + "\"", StringComparison.Ordinal);
        var calendar = Calendar(FakeCliProcess.Printing(M365Fixture.Read("probe.jsonl"), recording));

        var read = await calendar.ReadAsync(From, Until, Ct);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure?.Kind);
        Assert.Empty(read.Events);
    }

    [Fact]
    public async Task A_call_that_times_out_is_a_calendar_that_could_not_be_reached()
    {
        var process = new FakeCliProcess(
            new CliResult(0, M365Fixture.Read("probe.jsonl"), "", TimedOut: false), new CliResult(null, "", "", TimedOut: true));

        var read = await Calendar(process).ReadAsync(From, Until, Ct);

        Assert.Equal(SourceFailureKind.Unreachable, read.Failure?.Kind);
    }

    private M365Calendar Calendar(ICliProcess process) =>
        new(new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)), new M365CalendarOptions(Model, Projects)
        {
            FindZone = M365Fixture.FindZone,
        });

    // The file Claude Code saves a large result to, in the given project folder, holding the fixture's whole result.
    private string SavedResult(string projectFolder)
    {
        var path = SavedPath(projectFolder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(M365Fixture.Path("calendar-oversized-result.txt"), path);
        return path;
    }

    private string SavedPath(string projectFolder) => Path.Combine(Projects, projectFolder, Session, "tool-results", "toolu_01.txt");

    private static string Oversized(string savedPath) => Saved("calendar-read-oversized.jsonl", savedPath);

    // The recording of a read for a person, its call's attendee filter set to the one given (the recording names Sara).
    private static string ReadFor(string attendee) =>
        M365Fixture.Read("calendar-read-for-a-person.jsonl")
            .Replace("\"attendee\":\"sara.galli@example.com\"", "\"attendee\":" + JsonSerializer.Serialize(attendee), StringComparison.Ordinal);

    private static string Saved(string fixture, string savedPath) =>
        M365Fixture.Read(fixture).Replace("{{SAVED_PATH}}", JsonSerializer.Serialize(savedPath)[1..^1], StringComparison.Ordinal);

    private static void AssertFlag(CliInvocation invocation, string flag, string value)
    {
        var at = invocation.Arguments.ToList().IndexOf(flag);
        Assert.True(at >= 0, $"{flag} is missing");
        Assert.Equal(value, invocation.Arguments[at + 1]);
    }
}
