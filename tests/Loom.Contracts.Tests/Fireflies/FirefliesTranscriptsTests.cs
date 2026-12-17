using System.Text;
using System.Text.Json;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Contracts.Tests.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Sources.Fireflies;
using Loom.Testing;

namespace Loom.Contracts.Tests.Fireflies;

/// <summary>
/// The Fireflies transcript read on recorded
/// <c>stream-json</c> outputs, through the real runner over a fake process. The streams are written by hand in the shape of
/// the connector's answer (<c>title</c>, <c>dateString</c>,
/// <c>duration</c>, <c>meetingLink</c> and a summary loom does not keep; the transcript as text, header lines, then
/// <c>Sentences:</c>, then more header lines and a warning that some fields are missing), every name, address, title, id,
/// link and sentence invented. Two calls per try, through the connector run the Microsoft 365 reads share, the two read
/// tools alone allowed: the first lists the meetings of the event's day, the second reads the one loom matched, by the id
/// loom passes. Each call is checked by code: exactly one call, of its tool, with its arguments. No call reaches Claude Code.
/// </summary>
public sealed class FirefliesTranscriptsTests : IDisposable
{
    private const string Model = "claude-haiku-5-5";
    private const string ListTool = "mcp__claude_ai_Fireflies__fireflies_get_transcripts";
    private const string ReadTool = "mcp__claude_ai_Fireflies__fireflies_get_transcript";
    private const string LoomCallFolder = "C--Users-dario-AppData-Local-Temp-loom-cli-1a2b3c4d5e6f708192a3b4c5d6e7f809";
    private const string Session = "7c1d2e3f-0000-4000-8000-000000000006";

    // The list's items (fireflies-list.jsonl): A and B the export sync's morning call (B a short recording 6 minutes in), C its
    // afternoon occurrence, the same meeting link; D the ledger review, its link percent-encoded; E a call with no Teams link.
    private const string ExportMorning = "01KAX4ZB2C3D5E6F7G8H9JKMNP";
    private const string ExportMorningShort = "01KAX4ZB2C3D5E6F7G8H9JKMNQ";
    private const string ExportAfternoon = "01KAX4ZB2C3D5E6F7G8H9JKMNR";
    private const string LedgerReview = "01KAX4ZB2C3D5E6F7G8H9JKMNS";
    private const string VendorCall = "01KAX4ZB2C3D5E6F7G8H9JKMNT";

    private const string ExportThread = "19:meeting_ZXhwb3J0LXN5bmM@thread.v2";
    private const string LedgerThread = "19:meeting_bGVkZ2VyLXJldmlldw@thread.v2";

    private static readonly DateTimeOffset Day = new(2026, 11, 25, 0, 0, 0, TimeSpan.Zero);

    private static readonly WatchedMeeting Export =
        new("AAMkAGEx-evt-7", "Export sync", Day.AddHours(10), Day.AddHours(11), ExportThread);

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Projects => _folder.Path;

    private static string Fixture(string name) => File.ReadAllText(FixturePath(name), Encoding.UTF8);

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fireflies", "Fixtures", name);

    private FirefliesTranscripts Transcripts(ICliProcess process) =>
        new(new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)), new FirefliesTranscriptsOptions(Model, Projects));

    private Task<TranscriptRead> ReadAsync(WatchedMeeting meeting, params string[] streams) =>
        Transcripts(FakeCliProcess.Printing([Fixture("fireflies-probe.jsonl"), .. streams])).ReadAsync(meeting, Ct);

    private Task<TranscriptRead> FoundAsync() => ReadAsync(Export, Fixture("fireflies-list.jsonl"), Fixture("fireflies-read.jsonl"));

    [Fact]
    public async Task A_try_probes_once_then_lists_the_day_and_reads_the_transcript_in_two_calls_with_the_two_read_tools_alone_and_every_other_server_and_tool_denied()
    {
        var process = FakeCliProcess.Printing(
            Fixture("fireflies-probe.jsonl"), Fixture("fireflies-list.jsonl"), Fixture("fireflies-read.jsonl"),
            Fixture("fireflies-list.jsonl"), Fixture("fireflies-read.jsonl"));
        var transcripts = Transcripts(process);

        await transcripts.ReadAsync(Export, Ct);
        await transcripts.ReadAsync(Export, Ct);

        Assert.Equal(5, process.Invocations.Count);
        Assert.DoesNotContain("--allowedTools", process.Invocations[0].Arguments);
        foreach (var call in process.Invocations)
        {
            Assert.Equal(["-p", "--output-format", "stream-json", "--verbose"], call.Arguments.Take(4));
            AssertFlag(call, "--model", Model);
            AssertFlag(call, "--tools", "");
            AssertFlag(call, "--setting-sources", "");
            AssertFlag(call, "--permission-mode", "dontAsk");
            Assert.Contains("--no-session-persistence", call.Arguments);
            Assert.Contains("ANTHROPIC_*", call.RemovedVariables);
            Assert.Contains("CLAUDE*", call.RemovedVariables);
            Assert.Contains("MCP_CONNECTION_NONBLOCKING", call.RemovedVariables);
            Assert.NotNull(call.StopAtLine);
        }

        // Every other server as a whole, then every other tool by name: the connector's summary and its six write tools
        // (sharing, privacy, moving, renaming, soundbites, revoking access), and the other servers' tools.
        foreach (var read in process.Invocations.Skip(1))
        {
            AssertFlag(read, "--allowedTools", $"{ListTool},{ReadTool}");
            AssertFlag(
                read,
                "--disallowedTools",
                "mcp__claude_ai_Example_Notes,mcp__claude_ai_Example_Wiki,mcp__claude_ai_Microsoft_365,"
                + "mcp__claude_ai_Fireflies__fireflies_get_summary,mcp__claude_ai_Fireflies__fireflies_share_meeting,"
                + "mcp__claude_ai_Fireflies__fireflies_update_meeting_privacy,mcp__claude_ai_Fireflies__fireflies_move_meeting,"
                + "mcp__claude_ai_Fireflies__fireflies_update_meeting_title,mcp__claude_ai_Fireflies__fireflies_create_soundbite,"
                + "mcp__claude_ai_Fireflies__fireflies_revoke_meeting_access,"
                + "mcp__claude_ai_Microsoft_365__read_resource,mcp__claude_ai_Example_Notes__search");
        }

        // The first call is told the day and nothing of the meeting; the second the id loom matched, never the model's.
        foreach (var (list, read) in new[] { (1, 2), (3, 4) })
        {
            Assert.Contains("fireflies_get_transcripts", process.Invocations[list].StandardInput, StringComparison.Ordinal);
            Assert.Contains("2026-11-25", process.Invocations[list].StandardInput, StringComparison.Ordinal);
            Assert.DoesNotContain(ExportThread, process.Invocations[list].StandardInput, StringComparison.Ordinal);
            Assert.Contains("fireflies_get_transcript", process.Invocations[read].StandardInput, StringComparison.Ordinal);
            Assert.Contains(ExportMorning, process.Invocations[read].StandardInput, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_transcript_is_the_sentence_lines_of_the_second_calls_result_read_as_passages_given_name_first_with_their_offsets()
    {
        var read = await FoundAsync();

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.Null(read.Failure);
        var transcript = Assert.Single(read.Transcripts);
        Assert.Equal((ExportMorning, Export.Start), (transcript.Id, transcript.CreatedAt));
        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(4), "We keep the retention at ninety days. That is decided."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(16), "Fine. I will write the ADR tomorrow."),
                new Passage(3, "Sara Galli", new TimeSpan(1, 0, 3), "I will review it by Friday."),
            ],
            TranscriptPassages.Read(transcript.Content));
    }

    // Nothing of the header lines, the list's summaries or its participants is kept, and
    // the warning that some fields are missing does not fail a read whose sentences are there.
    [Theory]
    [InlineData("fireflies-read.jsonl")]
    [InlineData("fireflies-read-no-warning.jsonl")]
    public async Task Nothing_but_the_sentences_is_kept_and_the_warning_of_missing_fields_does_not_fail_the_read(string readStream)
    {
        var read = await ReadAsync(Export, Fixture("fireflies-list.jsonl"), Fixture(readStream));

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        var kept = JsonSerializer.Serialize(read);
        foreach (var leftOut in new[] { "Title:", "Speakers:", "Sentences:", "Host Email", "Participants", "fireflies.example.com", "Calendar Id", "Partial results", "short_summary", "retention of the ledger", "meetup-join" })
        {
            Assert.DoesNotContain(leftOut, kept, StringComparison.Ordinal);
        }
    }

    // The item whose link holds the event's chat thread and whose start is within 15 minutes of
    // the event's; the longest of several; a link written percent-encoded decodes to the same thread; for a meeting with no
    // thread, the title equal to the subject ignoring case, and the start within 15 minutes.
    [Theory]
    [InlineData(ExportThread, "Export sync", 10, 0, ExportMorning)]
    [InlineData(ExportThread, "Export sync", 16, 0, ExportAfternoon)]
    [InlineData(LedgerThread, "Ledger review", 12, 0, LedgerReview)]
    [InlineData(null, "vendor CALL", 14, 5, VendorCall)]
    [InlineData(ExportThread, "Another subject", 9, 50, ExportMorning)]
    public async Task The_second_call_reads_the_item_matched_by_thread_and_start_or_with_no_thread_by_title_and_start_the_longest_first(
        string? thread, string subject, int hour, int minute, string expected)
    {
        var start = Day.AddHours(hour).AddMinutes(minute);
        var process = FakeCliProcess.Printing(
            Fixture("fireflies-probe.jsonl"), Fixture("fireflies-list.jsonl"), Fixture("fireflies-read.jsonl").Replace(ExportMorning, expected, StringComparison.Ordinal));

        var read = await Transcripts(process).ReadAsync(new WatchedMeeting("AAMkAGEx-evt-9", subject, start, start.AddHours(1), thread), Ct);

        Assert.Equal(3, process.Invocations.Count);
        Assert.Contains(expected, process.Invocations[2].StandardInput, StringComparison.Ordinal);
        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.NotEqual(ExportMorningShort, Assert.Single(read.Transcripts).Id);
    }

    // No item matches: a thread no item has, a start more than 15 minutes away from every occurrence, a meeting with no thread
    // whose subject is no item's title; and a day with no recording. None is a failure: "not yet", one call only.
    [Theory]
    [InlineData("19:meeting_cGxhbm5pbmc@thread.v2", "Planning", 10, 0, "fireflies-list.jsonl")]
    [InlineData(ExportThread, "Export sync", 10, 20, "fireflies-list.jsonl")]
    [InlineData(null, "Vendor sync", 14, 0, "fireflies-list.jsonl")]
    [InlineData(ExportThread, "Export sync", 10, 0, "fireflies-list-empty.jsonl")]
    // For a day with no recording yet, Fireflies answers an object holding the empty list and a warning.
    [InlineData(ExportThread, "Export sync", 10, 0, "fireflies-list-no-match.jsonl")]
    public async Task With_no_item_matching_the_meeting_the_try_answers_not_yet_after_the_first_call(
        string? thread, string subject, int hour, int minute, string listStream)
    {
        var start = Day.AddHours(hour).AddMinutes(minute);
        var process = FakeCliProcess.Printing(Fixture("fireflies-probe.jsonl"), Fixture(listStream));

        var read = await Transcripts(process).ReadAsync(new WatchedMeeting("AAMkAGEx-evt-9", subject, start, start.AddHours(1), thread), Ct);

        Assert.Equal((TranscriptReadOutcome.NotYet, (SourceFailure?)null), (read.Outcome, read.Failure));
        Assert.Single(read.Calls);
        Assert.Equal(2, process.Invocations.Count);
    }

    // A meeting still being recorded, or a transcript with no sentences yet, is "not yet".
    [Theory]
    [InlineData("fireflies-read-live.jsonl")]
    [InlineData("fireflies-read-no-sentences.jsonl")]
    public async Task A_transcript_still_live_or_with_no_sentences_is_not_yet(string readStream)
    {
        var read = await ReadAsync(Export, Fixture("fireflies-list.jsonl"), Fixture(readStream));

        Assert.Equal((TranscriptReadOutcome.NotYet, (SourceFailure?)null), (read.Outcome, read.Failure));
        Assert.Empty(read.Transcripts);
        Assert.Equal(2, read.Calls.Count);
    }

    // Each call is checked by code: exactly one call, of its tool, with exactly its arguments.
    // The list: the meeting's start date in UTC as both dates, at most 50 items, JSON, and from the second page on skip set
    // to the items already read, nothing else. The read: the id loom matched. Anything else fails the
    // try with no transcript taken, and a call that failed makes no other.
    [Theory]
    [InlineData("list-twice", 1)]
    [InlineData("list-stopped", 1)]
    [InlineData("list-other-day", 1)]
    [InlineData("list-keyword", 1)]
    [InlineData("list-other-tool", 1)]
    [InlineData("list-not-json", 1)]
    [InlineData("list-page-two-without-skip", 2)]
    [InlineData("list-page-two-other-skip", 2)]
    [InlineData("read-other-id", 2)]
    [InlineData("read-other-tool", 2)]
    public async Task A_call_that_is_not_exactly_the_one_loom_asked_for_fails_the_try_and_takes_no_transcript(string variant, int calls)
    {
        var list = Fixture("fireflies-list.jsonl");
        var read = Fixture("fireflies-read.jsonl");
        string[] streams = variant switch
        {
            "list-twice" => [Fixture("fireflies-list-twice.jsonl")],
            "list-stopped" => [Fixture("fireflies-list-stopped.jsonl")],
            "list-other-day" => [list.Replace("\"fromDate\":\"2026-11-25\"", "\"fromDate\":\"2026-11-24\"", StringComparison.Ordinal)],
            "list-keyword" => [list.Replace("\"format\":\"json\"", "\"format\":\"json\",\"keyword\":\"Export\"", StringComparison.Ordinal)],
            "list-other-tool" => [list.Replace($"\"name\":\"{ListTool}\"", "\"name\":\"mcp__claude_ai_Fireflies__fireflies_search\"", StringComparison.Ordinal)],
            "list-not-json" => [Fixture("fireflies-list-not-json.jsonl")],
            "list-page-two-without-skip" => [Fixture("fireflies-list-page-full.jsonl"), Fixture("fireflies-list-page-two.jsonl").Replace(",\"skip\":50", "", StringComparison.Ordinal)],
            "list-page-two-other-skip" => [Fixture("fireflies-list-page-full.jsonl"), Fixture("fireflies-list-page-two.jsonl").Replace("\"skip\":50", "\"skip\":49", StringComparison.Ordinal)],
            "read-other-id" => [list, Fixture("fireflies-read-other-id.jsonl")],
            "read-other-tool" => [list, read.Replace($"\"name\":\"{ReadTool}\"", "\"name\":\"mcp__claude_ai_Fireflies__fireflies_get_summary\"", StringComparison.Ordinal)],
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };
        var process = FakeCliProcess.Printing([Fixture("fireflies-probe.jsonl"), .. streams]);

        var answer = await Transcripts(process).ReadAsync(Export, Ct);

        Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.FormatNotUnderstood), (answer.Outcome, answer.Failure?.Kind));
        Assert.Empty(answer.Transcripts);
        Assert.Equal(calls, answer.Calls.Count);
        Assert.Equal(1 + calls, process.Invocations.Count);
        Assert.DoesNotContain("ninety days", answer.Failure!.Detail, StringComparison.Ordinal);
    }

    // A page of 50 items
    // is followed by the next, asked with skip 50, one more checked call each, until a page comes back short; the match is
    // looked for across the pages.
    [Fact]
    public async Task A_full_page_of_the_list_is_followed_by_the_next_asked_with_skip_and_the_meeting_found_there_is_read()
    {
        var process = FakeCliProcess.Printing(
            Fixture("fireflies-probe.jsonl"), Fixture("fireflies-list-page-full.jsonl"), Fixture("fireflies-list-page-two.jsonl"),
            Fixture("fireflies-read.jsonl"));

        var read = await Transcripts(process).ReadAsync(Export, Ct);

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.Equal(ExportMorning, Assert.Single(read.Transcripts).Id);
        Assert.Equal(3, read.Calls.Count);
        Assert.Equal(4, process.Invocations.Count);
        Assert.Contains("fireflies_get_transcripts", process.Invocations[2].StandardInput, StringComparison.Ordinal);
        Assert.Contains("skip", process.Invocations[2].StandardInput, StringComparison.Ordinal);
        Assert.Contains(ExportMorning, process.Invocations[3].StandardInput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_pages_the_list_as_a_try_does_and_finds_the_meeting_on_the_second_page()
    {
        var process = FakeCliProcess.Printing(
            Fixture("fireflies-probe.jsonl"), Fixture("fireflies-list-page-full.jsonl"), Fixture("fireflies-list-page-two.jsonl"));

        var check = await Transcripts(process).CheckAsync(Export, Ct);

        Assert.Equal((OtherSourceAnswer.HasIt, (SourceFailure?)null), (check.Answer, check.Failure));
        Assert.Equal(2, check.Calls.Count);
        Assert.Equal(3, process.Invocations.Count);
    }

    [Fact]
    public async Task A_try_reports_both_its_calls_on_the_subscription_with_the_model_tokens_and_cost_and_the_probe_none()
    {
        var read = await FoundAsync();

        var call = new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, Model, 21, 14100, 5900, 64, 0.009);
        Assert.Equal([call, call], read.Calls);
    }

    // Before Fireflies is offered for a missing transcript, it is asked whether it holds the
    // meeting with the list call alone; the transcript is read only on the user's answer.
    [Theory]
    [InlineData(ExportThread, "fireflies-list.jsonl", OtherSourceAnswer.HasIt)]
    [InlineData("19:meeting_cGxhbm5pbmc@thread.v2", "fireflies-list.jsonl", OtherSourceAnswer.None)]
    [InlineData(ExportThread, "fireflies-list-empty.jsonl", OtherSourceAnswer.None)]
    [InlineData(ExportThread, "fireflies-list-no-match.jsonl", OtherSourceAnswer.None)]
    public async Task A_check_is_the_list_call_alone_and_answers_whether_an_item_matches_the_meeting(string thread, string listStream, OtherSourceAnswer expected)
    {
        var process = FakeCliProcess.Printing(Fixture("fireflies-probe.jsonl"), Fixture(listStream));

        var check = await Transcripts(process).CheckAsync(Export with { ChatThread = thread }, Ct);

        Assert.Equal((expected, (SourceFailure?)null), (check.Answer, check.Failure));
        Assert.Single(check.Calls);
        Assert.Equal(2, process.Invocations.Count);
    }

    [Fact]
    public async Task A_transcript_over_the_tool_token_limit_is_read_from_the_file_Claude_Code_names_in_looms_own_call_folder_and_the_file_deleted()
    {
        // A first try probes, and the leftovers of a call that died are swept then; Claude Code saves the result during the next.
        var saved = Path.Combine(Projects, LoomCallFolder, Session, "tool-results", "toolu_02.txt");
        var transcripts = Transcripts(FakeCliProcess.Printing(
            Fixture("fireflies-probe.jsonl"), Fixture("fireflies-list-empty.jsonl"),
            Fixture("fireflies-list.jsonl"), Saved("fireflies-read-over-token-limit.jsonl", saved)));
        await transcripts.ReadAsync(Export, Ct);
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.Copy(FixturePath("fireflies-transcript-oversized-result.txt"), saved, overwrite: true);

        var read = await transcripts.ReadAsync(Export, Ct);

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.Equal(3, TranscriptPassages.Read(Assert.Single(read.Transcripts).Content).Count);
        Assert.False(File.Exists(saved));
        Assert.False(Directory.Exists(Path.Combine(Projects, LoomCallFolder)));
    }

    // The connector gone is "not available" on Fireflies' own record, at the probe or at a call;
    // a sign-in to renew says so.
    [Fact]
    public async Task Without_the_connectors_read_tools_the_try_and_the_check_say_not_available_and_a_sign_in_to_renew_says_so()
    {
        var probed = await Transcripts(FakeCliProcess.Printing(Fixture("fireflies-probe-no-connector.jsonl"))).ReadAsync(Export, Ct);
        var checkedGone = await Transcripts(FakeCliProcess.Printing(Fixture("fireflies-probe-no-connector.jsonl"))).CheckAsync(Export, Ct);
        var signIn = await Transcripts(FakeCliProcess.Printing(Fixture("fireflies-probe-needs-auth.jsonl"))).ReadAsync(Export, Ct);

        Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.NotAvailable), (probed.Outcome, probed.Failure?.Kind));
        Assert.Equal((OtherSourceAnswer.Unknown, SourceFailureKind.NotAvailable), (checkedGone.Answer, checkedGone.Failure?.Kind));
        Assert.Equal(SourceFailureKind.NotAvailable, signIn.Failure?.Kind);
        Assert.Contains("Fireflies", probed.Failure!.Detail, StringComparison.Ordinal);
        Assert.Contains("sign", signIn.Failure!.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Microsoft 365", probed.Failure.Detail + signIn.Failure.Detail, StringComparison.Ordinal);
    }

    // Fail-closed on an init that offers a tool outside the two reads: the refusal has a kind of its own, not "not available", because the core notices it in either role while a
    // Fireflies that is merely absent as the other source is silent.
    [Fact]
    public async Task A_call_whose_init_offers_a_write_tool_is_stopped_there_as_not_read_only_and_the_next_try_probes_again()
    {
        var process = FakeCliProcess.Printing(
            Fixture("fireflies-probe.jsonl"), Fixture("fireflies-list-write-tool-offered.jsonl"), Fixture("fireflies-probe.jsonl"),
            Fixture("fireflies-list.jsonl"), Fixture("fireflies-read.jsonl"));
        var transcripts = Transcripts(process);

        var refused = await transcripts.ReadAsync(Export, Ct);

        Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.NotReadOnly), (refused.Outcome, refused.Failure?.Kind));
        Assert.Contains("fireflies_share_meeting", refused.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(refused.Transcripts);

        var checkRefused = await Transcripts(FakeCliProcess.Printing(Fixture("fireflies-probe.jsonl"), Fixture("fireflies-list-write-tool-offered.jsonl")))
            .CheckAsync(Export, Ct);
        Assert.Equal((OtherSourceAnswer.Unknown, SourceFailureKind.NotReadOnly), (checkRefused.Answer, checkRefused.Failure?.Kind));

        var again = await transcripts.ReadAsync(Export, Ct);
        Assert.Equal(TranscriptReadOutcome.Found, again.Outcome);
        Assert.Equal(5, process.Invocations.Count);
        Assert.DoesNotContain("--allowedTools", process.Invocations[2].Arguments);
    }

    [Fact]
    public async Task A_tool_error_an_error_result_or_a_timeout_of_either_call_is_a_try_that_could_not_be_reached()
    {
        const string Success = "\"subtype\":\"success\",\"is_error\":false";
        const string Error = "\"subtype\":\"error_during_execution\",\"is_error\":true";
        var listError = await ReadAsync(Export, Fixture("fireflies-list-tool-error.jsonl"));
        var readError = await ReadAsync(Export, Fixture("fireflies-list.jsonl"), Fixture("fireflies-read-tool-error.jsonl"));
        var listErrorResult = await ReadAsync(Export, Fixture("fireflies-list.jsonl").Replace(Success, Error, StringComparison.Ordinal));
        var readErrorResult = await ReadAsync(
            Export, Fixture("fireflies-list.jsonl"), Fixture("fireflies-read.jsonl").Replace(Success, Error, StringComparison.Ordinal));
        var timedOut = await Transcripts(new FakeCliProcess(
                new CliResult(0, Fixture("fireflies-probe.jsonl"), "", TimedOut: false), new CliResult(null, "", "", TimedOut: true)))
            .ReadAsync(Export, Ct);

        Assert.Contains("429", listError.Failure!.Detail, StringComparison.Ordinal);
        foreach (var read in new[] { listError, readError, listErrorResult, readErrorResult, timedOut })
        {
            Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.Unreachable), (read.Outcome, read.Failure?.Kind));
            Assert.Empty(read.Transcripts);
        }
    }

    [Fact]
    public void Its_own_record_and_words_are_fireflies_transcripts()
    {
        var transcripts = Transcripts(FakeCliProcess.Printing());

        Assert.Equal(("fireflies-transcripts", "Fireflies transcripts"), (transcripts.Name.Value, transcripts.DisplayName));
    }

    private static string Saved(string fixture, string savedPath) =>
        Fixture(fixture).Replace("{{SAVED_PATH}}", JsonSerializer.Serialize(savedPath)[1..^1], StringComparison.Ordinal);

    private static void AssertFlag(CliInvocation invocation, string flag, string value)
    {
        var at = invocation.Arguments.ToList().IndexOf(flag);
        Assert.True(at >= 0, $"{flag} is missing");
        Assert.Equal(value, invocation.Arguments[at + 1]);
    }
}
