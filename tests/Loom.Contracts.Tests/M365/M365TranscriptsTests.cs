using System.Text.Json;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Contracts.Tests.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Sources.M365;
using Loom.Testing;

namespace Loom.Contracts.Tests.M365;

/// <summary>
/// The Teams transcript read on recorded <c>stream-json</c> outputs,
/// through the real runner over a fake process. The streams are written by hand in the shapes the tools answer
/// (the event's <c>uri</c>, its details with <c>meetingTranscriptUrl</c> and <c>onlineMeeting.joinUrl</c>, the
/// <c>{note, meeting, transcripts: []}</c> answer, a transcript <c>{meeting, transcripts: [{id, createdDateTime, endDateTime,
/// content}]}</c> with WebVTT content), every name, address, id and link invented. Two calls per try, each of which may
/// call <c>read_resource</c> alone and must read exactly the URI loom gave it: the event's, then the
/// <c>meetingTranscriptUrl</c> loom took from the event's raw result (after a large event's
/// details never reached the model). Any other read fails the try. No call reaches Claude Code.
/// </summary>
public sealed class M365TranscriptsTests : IDisposable
{
    private const string Model = "claude-haiku-5-5";
    private const string ReadResource = "mcp__claude_ai_Microsoft_365__read_resource";
    private const string LoomCallFolder = "C--Users-dario-AppData-Local-Temp-loom-cli-0f3c9a1e5b7d4c2a8e6f1b3d5a7c9e0f";
    private const string Session = "5b0c2e7a-0000-4000-8000-000000000002";

    // An Outlook id holds characters a URI must escape.
    private const string EventId = "AAMkAGEx-evt-7/Qx+v==";
    private const string EventUri = "calendar:///events/AAMkAGEx-evt-7%2FQx%2Bv%3D%3D";

    // The meetingTranscriptUrl the event's details give, an occurrence's start and end in its query.
    private const string TranscriptUrl =
        "meeting-transcript:///events/aHR0cHM6Ly90ZWFtcy5leGFtcGxlLmNvbS9sL21lZXR1cC1qb2luLzE5JTNhbWVldGluZ19aWGh3YjNKMExYTjVibU0lNDB0aHJlYWQudjIvMD9jb250ZXh0PSU3YiUyMlRpZCUyMiUzYSUyMmV4YW1wbGUlMjIlN2Q"
        + "?start=2026-11-25T10:00:00Z&end=2026-11-25T11:00:00Z";

    // The meeting as the watch asks for it: Teams reads by the event's id alone.
    private static readonly WatchedMeeting Meeting = new(
        EventId, "Export sync", new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 25, 11, 0, 0, TimeSpan.Zero),
        "19:meeting_ZXhwb3J0LXN5bmM@thread.v2");

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Projects => _folder.Path;

    private static string Fixture(string name) => M365Fixture.Read(name);

    private M365Transcripts Transcripts(ICliProcess process) =>
        new(new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)), new M365TranscriptsOptions(Model, Projects));

    private Task<TranscriptRead> ReadAsync(params string[] streams) =>
        Transcripts(FakeCliProcess.Printing([Fixture("transcript-probe.jsonl"), .. streams])).ReadAsync(Meeting, Ct);

    private Task<TranscriptRead> FoundAsync() => ReadAsync(Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts.jsonl"));

    [Fact]
    public async Task A_try_probes_once_then_reads_the_event_in_one_call_and_its_transcript_url_in_another_each_with_read_resource_alone_and_every_other_server_and_tool_denied()
    {
        var process = FakeCliProcess.Printing(
            Fixture("transcript-probe.jsonl"), Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts.jsonl"),
            Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts.jsonl"));
        var transcripts = Transcripts(process);

        await transcripts.ReadAsync(Meeting, Ct);
        await transcripts.ReadAsync(Meeting, Ct);

        Assert.Equal(5, process.Invocations.Count);
        var probe = process.Invocations[0];
        Assert.DoesNotContain("--allowedTools", probe.Arguments);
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

        foreach (var read in process.Invocations.Skip(1))
        {
            AssertFlag(read, "--allowedTools", ReadResource);
            AssertFlag(
                read,
                "--disallowedTools",
                "mcp__claude_ai_Example_Notes,mcp__claude_ai_Example_Wiki,"
                + "mcp__claude_ai_Microsoft_365__get_me,mcp__claude_ai_Microsoft_365__outlook_calendar_search,"
                + "mcp__claude_ai_Microsoft_365__outlook_email_search,mcp__claude_ai_Microsoft_365__teams_send_chat_message,"
                + "mcp__claude_ai_Example_Notes__create_page,mcp__claude_ai_Example_Notes__search");
            Assert.Contains("read_resource", read.StandardInput, StringComparison.Ordinal);
        }

        // Each call is told the one URI it reads; the transcript's URI is loom's, taken from the event's raw result.
        foreach (var (eventCall, transcriptCall) in new[] { (1, 2), (3, 4) })
        {
            Assert.Contains($"'{EventUri}'", process.Invocations[eventCall].StandardInput, StringComparison.Ordinal);
            Assert.DoesNotContain("meeting-transcript:", process.Invocations[eventCall].StandardInput, StringComparison.Ordinal);
            Assert.Contains($"'{TranscriptUrl}'", process.Invocations[transcriptCall].StandardInput, StringComparison.Ordinal);
            Assert.DoesNotContain(EventUri, process.Invocations[transcriptCall].StandardInput, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_transcript_is_read_from_the_second_calls_tool_result_with_its_id_creation_end_and_webvtt_content()
    {
        var read = await FoundAsync();

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.Null(read.Failure);
        var transcript = Assert.Single(read.Transcripts);
        Assert.Equal("MSMjMCMjZXhwb3J0LXN5bmMtMQ==", transcript.Id);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 10, 2, 11, TimeSpan.Zero), transcript.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 11, 10, 44, TimeSpan.Zero), transcript.EndedAt);
        Assert.StartsWith("WEBVTT\n\n", transcript.Content, StringComparison.Ordinal);
        Assert.Contains("<v Conti, Dario>Fine. I will write the ADR tomorrow.</v>", transcript.Content, StringComparison.Ordinal);
        Assert.Equal(3, TranscriptPassages.Read(transcript.Content).Count);
    }

    // What a try answers never holds the invite's body (its join link and passcode), its attendees' answers, nor the
    // transcript's own meeting object, whose times are those of the online meeting's first use.
    [Fact]
    public async Task Nothing_of_the_events_body_nor_of_the_transcripts_meeting_object_is_kept()
    {
        var read = await FoundAsync();

        var kept = JsonSerializer.Serialize(read);
        Assert.DoesNotContain("Passcode", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("meetup-join", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("Agenda", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("responseStatus", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("2023-03-01", kept, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_list_of_transcripts_is_an_answer_not_yet_not_a_failure()
    {
        var read = await ReadAsync(Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts-none.jsonl"));

        Assert.Equal(TranscriptReadOutcome.NotYet, read.Outcome);
        Assert.Null(read.Failure);
        Assert.Empty(read.Transcripts);
    }

    [Fact]
    public async Task Event_details_with_no_meeting_transcript_url_say_the_meeting_was_not_online_and_nothing_more_is_called()
    {
        var process = FakeCliProcess.Printing(Fixture("transcript-probe.jsonl"), Fixture("transcript-event-not-online.jsonl"));

        var read = await Transcripts(process).ReadAsync(Meeting, Ct);

        Assert.Equal(TranscriptReadOutcome.NotOnline, read.Outcome);
        Assert.Null(read.Failure);
        Assert.Single(read.Calls);
        Assert.Equal(2, process.Invocations.Count);
    }

    [Fact]
    public async Task Several_transcripts_are_all_returned_with_their_creation_times()
    {
        var read = await ReadAsync(Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts-two.jsonl"));

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.Equal(
            [new DateTimeOffset(2026, 11, 25, 10, 2, 11, TimeSpan.Zero), new DateTimeOffset(2026, 11, 25, 10, 41, 5, TimeSpan.Zero)],
            read.Transcripts.Select(t => t.CreatedAt).Order());
    }

    // The first call must read the event's URI and nothing else; the second, the meetingTranscriptUrl the first result gave,
    // verbatim, the occurrence's start and end included, and nothing else. A call that reads another URI, reads on, or
    // stops before its read fails the try, and no transcript is taken from it; a first call
    // that failed makes no second.
    [Theory]
    [InlineData("transcript-event-other.jsonl", null, 1)]
    [InlineData("transcript-event-and-more.jsonl", null, 1)]
    [InlineData("transcript-event-stopped.jsonl", null, 1)]
    [InlineData("transcript-event.jsonl", "transcript-transcripts-other-uri.jsonl", 2)]
    [InlineData("transcript-event.jsonl", "transcript-transcripts-and-more.jsonl", 2)]
    [InlineData("transcript-event.jsonl", "transcript-transcripts-stopped.jsonl", 2)]
    public async Task A_call_that_reads_anything_but_the_one_uri_loom_gave_it_fails_the_try_and_takes_no_transcript(
        string eventStream, string? transcriptsStream, int calls)
    {
        var process = FakeCliProcess.Printing(
            [Fixture("transcript-probe.jsonl"), Fixture(eventStream), .. transcriptsStream is null ? Array.Empty<string>() : [Fixture(transcriptsStream)]]);

        var read = await Transcripts(process).ReadAsync(Meeting, Ct);

        Assert.Equal(TranscriptReadOutcome.Failed, read.Outcome);
        Assert.NotNull(read.Failure);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, read.Failure!.Kind);
        Assert.Empty(read.Transcripts);
        Assert.Equal(calls, read.Calls.Count);
        Assert.Equal(1 + calls, process.Invocations.Count);
    }

    [Fact]
    public async Task A_try_reports_both_its_calls_on_the_subscription_with_the_model_tokens_and_cost_and_the_probe_none()
    {
        var read = await FoundAsync();

        var call = new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, Model, 18, 15200, 6400, 88, 0.012);
        Assert.Equal([call, call], read.Calls);
    }

    [Fact]
    public async Task A_transcript_saved_to_a_file_of_looms_own_call_is_read_from_it_and_the_file_deleted_in_the_same_try()
    {
        // A first try probes, and the leftovers of a call that died are swept then; Claude Code saves the result during the next.
        var saved = SavedPath(LoomCallFolder, "toolu_02");
        var transcripts = Transcripts(FakeCliProcess.Printing(
            Fixture("transcript-probe.jsonl"), Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts-none.jsonl"),
            Fixture("transcript-event.jsonl"), Saved("transcript-transcripts-oversized.jsonl", saved)));
        await transcripts.ReadAsync(Meeting, Ct);
        SavedResult(saved, "transcript-oversized-result.txt");

        var read = await transcripts.ReadAsync(Meeting, Ct);

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.Contains("<v Galli, Sara>I will review it by Friday.</v>", Assert.Single(read.Transcripts).Content, StringComparison.Ordinal);
        Assert.False(File.Exists(saved));
        Assert.False(Directory.Exists(Path.Combine(Projects, LoomCallFolder)));
    }

    [Fact]
    public async Task A_transcript_over_the_tool_token_limit_is_read_from_the_file_Claude_Code_names_and_the_file_deleted()
    {
        // A result over the tool token limit is not wrapped in <persisted-output> but
        // replaced by an error text naming the file, as a plain string, with a full stop right after the path.
        var saved = SavedPath(LoomCallFolder, "toolu_02");
        var transcripts = Transcripts(FakeCliProcess.Printing(
            Fixture("transcript-probe.jsonl"), Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts-none.jsonl"),
            Fixture("transcript-event.jsonl"), Saved("transcript-transcripts-over-token-limit.jsonl", saved)));
        await transcripts.ReadAsync(Meeting, Ct);
        SavedResult(saved, "transcript-oversized-result.txt");

        var read = await transcripts.ReadAsync(Meeting, Ct);

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.Contains("<v Galli, Sara>I will review it by Friday.</v>", Assert.Single(read.Transcripts).Content, StringComparison.Ordinal);
        Assert.False(File.Exists(saved));
        Assert.False(Directory.Exists(Path.Combine(Projects, LoomCallFolder)));
    }

    // A meeting of 300 people gave event details of 66k characters, which Claude Code saved
    // to a file; the model never saw the meetingTranscriptUrl and stopped, at every poll for a day. loom reads the link from
    // the saved file and gives it to the second call itself.
    [Fact]
    public async Task Event_details_over_the_tool_token_limit_are_read_from_the_saved_file_and_the_second_call_reads_the_url_loom_found_there()
    {
        var saved = SavedPath(LoomCallFolder, "toolu_01");
        var process = FakeCliProcess.Printing(
            Fixture("transcript-probe.jsonl"), Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts-none.jsonl"),
            Saved("transcript-event-over-token-limit.jsonl", saved), Fixture("transcript-transcripts.jsonl"));
        var transcripts = Transcripts(process);
        await transcripts.ReadAsync(Meeting, Ct);
        SavedResult(saved, "transcript-event-oversized-result.txt");

        var read = await transcripts.ReadAsync(Meeting, Ct);

        Assert.Equal(TranscriptReadOutcome.Found, read.Outcome);
        Assert.Contains("<v Conti, Dario>Fine. I will write the ADR tomorrow.</v>", Assert.Single(read.Transcripts).Content, StringComparison.Ordinal);
        Assert.Contains($"'{TranscriptUrl}'", process.Invocations[4].StandardInput, StringComparison.Ordinal);
        Assert.False(File.Exists(saved));
        Assert.False(Directory.Exists(Path.Combine(Projects, LoomCallFolder)));
        Assert.DoesNotContain("person001@example.com", JsonSerializer.Serialize(read), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_transcript_saved_outside_looms_own_call_folder_is_neither_read_nor_deleted()
    {
        var saved = SavedPath("C--Users-dario-source-repos-billing", "toolu_02");
        SavedResult(saved, "transcript-oversized-result.txt");

        var read = await ReadAsync(Fixture("transcript-event.jsonl"), Saved("transcript-transcripts-oversized.jsonl", saved));

        Assert.Equal(TranscriptReadOutcome.Failed, read.Outcome);
        Assert.Empty(read.Transcripts);
        Assert.True(File.Exists(saved));
    }

    [Fact]
    public async Task Without_the_connectors_read_resource_tool_the_try_says_not_available()
    {
        var probed = await Transcripts(FakeCliProcess.Printing(Fixture("transcript-probe-no-connector.jsonl"))).ReadAsync(Meeting, Ct);
        var read = await ReadAsync(Fixture("transcript-read-no-connector.jsonl"));

        Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.NotAvailable), (probed.Outcome, probed.Failure?.Kind));
        Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.NotAvailable), (read.Outcome, read.Failure?.Kind));
    }

    [Fact]
    public async Task A_call_whose_init_offers_a_tool_that_is_not_read_resource_is_stopped_there_and_the_next_try_probes_again()
    {
        var process = FakeCliProcess.Printing(
            Fixture("transcript-probe.jsonl"), Fixture("transcript-read-write-tool-offered.jsonl"), Fixture("transcript-probe.jsonl"),
            Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts.jsonl"));
        var transcripts = Transcripts(process);

        var refused = await transcripts.ReadAsync(Meeting, Ct);

        // The read-only guard's refusal has its own kind.
        Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.NotReadOnly), (refused.Outcome, refused.Failure?.Kind));
        Assert.Contains("teams_send_chat_message", refused.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(refused.Transcripts);

        var again = await transcripts.ReadAsync(Meeting, Ct);
        Assert.Equal(TranscriptReadOutcome.Found, again.Outcome);
        Assert.Equal(5, process.Invocations.Count);
        Assert.DoesNotContain("--allowedTools", process.Invocations[2].Arguments);
    }

    [Fact]
    public async Task A_tool_error_an_error_result_or_a_timeout_of_either_call_is_a_try_that_could_not_be_reached()
    {
        const string Success = "\"subtype\":\"success\",\"is_error\":false";
        const string Error = "\"subtype\":\"error_during_execution\",\"is_error\":true";
        var toolError = await ReadAsync(Fixture("transcript-event-tool-error.jsonl"));
        var eventErrorResult = await ReadAsync(Fixture("transcript-event.jsonl").Replace(Success, Error, StringComparison.Ordinal));
        var transcriptsErrorResult = await ReadAsync(
            Fixture("transcript-event.jsonl"), Fixture("transcript-transcripts.jsonl").Replace(Success, Error, StringComparison.Ordinal));
        var timedOut = await Transcripts(new FakeCliProcess(
                new CliResult(0, Fixture("transcript-probe.jsonl"), "", TimedOut: false), new CliResult(null, "", "", TimedOut: true)))
            .ReadAsync(Meeting, Ct);
        var secondTimedOut = await Transcripts(new FakeCliProcess(
                new CliResult(0, Fixture("transcript-probe.jsonl"), "", TimedOut: false),
                new CliResult(0, Fixture("transcript-event.jsonl"), "", TimedOut: false),
                new CliResult(null, "", "", TimedOut: true)))
            .ReadAsync(Meeting, Ct);

        Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.Unreachable), (toolError.Outcome, toolError.Failure?.Kind));
        Assert.Contains("503", toolError.Failure!.Detail, StringComparison.Ordinal);
        foreach (var read in new[] { eventErrorResult, transcriptsErrorResult, timedOut, secondTimedOut })
        {
            Assert.Equal((TranscriptReadOutcome.Failed, SourceFailureKind.Unreachable), (read.Outcome, read.Failure?.Kind));
            Assert.Empty(read.Transcripts);
        }
    }

    // With Fireflies first, Teams is asked whether it holds a
    // missing meeting before it is offered. Teams has no cheaper read than its try: a check is one try, the event's details
    // then its transcripts, and nothing of the transcript is kept; the user's answer reads it again.
    [Theory]
    [InlineData("transcript-transcripts.jsonl", OtherSourceAnswer.HasIt)]
    [InlineData("transcript-transcripts-none.jsonl", OtherSourceAnswer.None)]
    public async Task A_check_of_teams_is_one_try_whose_transcript_is_not_kept_and_answers_whether_it_holds_the_meeting(
        string transcriptsStream, OtherSourceAnswer expected)
    {
        var process = FakeCliProcess.Printing(Fixture("transcript-probe.jsonl"), Fixture("transcript-event.jsonl"), Fixture(transcriptsStream));

        var check = await Transcripts(process).CheckAsync(Meeting, Ct);

        Assert.Equal((expected, (SourceFailure?)null), (check.Answer, check.Failure));
        Assert.Equal(2, check.Calls.Count);
        Assert.Equal(3, process.Invocations.Count);
        Assert.DoesNotContain("ninety days", JsonSerializer.Serialize(check), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_of_teams_answers_none_for_a_meeting_that_was_not_online_and_not_available_without_the_connector()
    {
        var notOnline = await Transcripts(FakeCliProcess.Printing(Fixture("transcript-probe.jsonl"), Fixture("transcript-event-not-online.jsonl")))
            .CheckAsync(Meeting, Ct);
        var gone = await Transcripts(FakeCliProcess.Printing(Fixture("transcript-probe-no-connector.jsonl"))).CheckAsync(Meeting, Ct);

        Assert.Equal((OtherSourceAnswer.None, (SourceFailure?)null), (notOnline.Answer, notOnline.Failure));
        Assert.Equal((OtherSourceAnswer.Unknown, SourceFailureKind.NotAvailable), (gone.Answer, gone.Failure?.Kind));
    }

    // Puts the fixture's whole result where Claude Code saves a large result.
    private static void SavedResult(string path, string fixture)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(M365Fixture.Path(fixture), path, overwrite: true);
    }

    private string SavedPath(string projectFolder, string toolUse) =>
        Path.Combine(Projects, projectFolder, Session, "tool-results", toolUse + ".txt");

    private static string Saved(string fixture, string savedPath) =>
        Fixture(fixture).Replace("{{SAVED_PATH}}", JsonSerializer.Serialize(savedPath)[1..^1], StringComparison.Ordinal);

    private static void AssertFlag(CliInvocation invocation, string flag, string value)
    {
        var at = invocation.Arguments.ToList().IndexOf(flag);
        Assert.True(at >= 0, $"{flag} is missing");
        Assert.Equal(value, invocation.Arguments[at + 1]);
    }
}
