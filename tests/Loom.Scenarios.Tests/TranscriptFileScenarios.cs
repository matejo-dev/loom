using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end through the daemon in memory and its real file
/// reader, on files the tests build themselves: the MCP command <c>add_transcript_file</c>, a write that reads a file on this PC
/// and then behaves as <c>add_transcript</c>; the panel's routes <c>POST /tray/transcripts/file/preview</c> (multipart: the
/// file; its proposal of subject, start and attendees and how many passages it reads, nothing kept) and
/// <c>POST /tray/transcripts/file</c> (multipart: the file with the confirmed subject, start, end, attendees and, with "Give a
/// file", the event of a missing transcript), under the tray routes' rules (the token or the panel's cookie, a foreign origin
/// refused) and the 10 MB limit; and no copy of a file left in loom's folders or the temporary folder. The daemon's zone is UTC
/// and its clock Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class TranscriptFileScenarios : IDisposable
{
    private const string Minutes = "Minutes of the export sync\nRetention stays at ninety days.\nNext meeting on Friday.";

    private static readonly string[] Attendees = ["Dario Conti", "Elena Rossi", "Sara Galli"];

    private readonly TempFolder _root = new();

    // The user's own folder, where the files given by path are: never inside loom's.
    private readonly TempFolder _files = new();

    public void Dispose()
    {
        _root.Dispose();
        _files.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] TeamsDocx => TestTranscriptFiles.Docx(TestTranscriptFiles.TeamsLines, title: "Weekly notes");

    private DaemonFactory Daemon(FakeCalendar? calendar = null, FakeTranscripts? transcripts = null)
    {
        var daemon = new DaemonFactory(_root.Path, calendar: calendar, transcripts: transcripts);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        return daemon;
    }

    private string UserFile(string name, byte[] bytes)
    {
        var path = _files.File(name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static async Task<JsonElement> MeetingsAsync(LoomMcp mcp) => (await mcp.CallAsync("list_meetings")).GetProperty("meetings");

    // ---- add_transcript_file ----

    [Fact]
    public async Task Add_transcript_file_reads_a_teams_docx_by_its_path_and_answers_as_add_transcript_with_the_meeting_from_a_file()
    {
        using var daemon = Daemon();
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Write the ADR", new DateOnly(2026, 11, 4), ExtractedAction.WriteDocument)));
        await using var mcp = await daemon.ConnectAsync();
        var path = UserFile("export-sync.docx", TeamsDocx);

        var intake = await mcp.CallAsync("add_transcript_file", new
        {
            path,
            subject = "Export sync",
            start = "2026-11-03T14:00:00+00:00",
            end = "2026-11-03T15:00:00+00:00",
            attendees = Attendees,
        });

        Assert.Equal(
            ["candidate", "decisions", "decisionsDropped", "excerpt", "meeting", "passages", "status"],
            intake.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(("analysed", 3), (intake.GetProperty("status").GetString(), intake.GetProperty("passages").GetInt32()));
        var meeting = Assert.Single((await MeetingsAsync(mcp)).EnumerateArray());
        Assert.Equal(("Export sync", "file", 3), (meeting.GetProperty("subject").GetString(), meeting.GetProperty("origin").GetString(), meeting.GetProperty("passages").GetInt32()));
        var detail = (await mcp.CallAsync("get_meeting", new { meetingId = intake.GetProperty("meeting").GetString() })).GetProperty("meeting");
        Assert.Equal(Attendees, detail.GetProperty("attendees").EnumerateArray().Select(a => a.GetString()));
        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.EndsWith("Sara Galli: I will review it by Friday.", request.Text, StringComparison.Ordinal);
        Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        Assert.True(File.Exists(path), "the user's file stays where it was");
    }

    [Fact]
    public async Task Add_transcript_file_refuses_with_the_reason_a_file_it_cannot_read_or_with_no_speaker_turns_and_keeps_nothing()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        var notes = UserFile("notes.txt", TestTranscriptFiles.Vtt("Dario Conti: Fine."));
        var scan = UserFile("scan.pdf", TestTranscriptFiles.PdfWithoutText());
        var minutes = UserFile("minutes.docx", TestTranscriptFiles.Docx(Minutes.Split('\n')));

        var refusals = new List<string>();
        foreach (var path in new[] { notes, scan, minutes, _files.File("absent.vtt") })
        {
            refusals.Add(await mcp.CallFailingAsync("add_transcript_file", new { path, subject = "Export sync", start = "2026-11-03T14:00:00+00:00" }));
        }

        Assert.Contains(".vtt", refusals[0], StringComparison.Ordinal);
        Assert.Contains("no text layer", refusals[1], StringComparison.Ordinal);
        Assert.Contains("no speaker turns found", refusals[2], StringComparison.Ordinal);
        Assert.Contains("cannot be opened", refusals[3], StringComparison.Ordinal);
        Assert.Empty((await MeetingsAsync(mcp)).EnumerateArray());
        Assert.Empty(daemon.Extraction.Requests);
    }

    // ---- The panel's routes ----

    [Fact]
    public async Task The_preview_route_proposes_a_teams_docxs_title_date_speakers_and_passages_and_keeps_nothing()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using var preview = await PostAsync(tray, "/tray/transcripts/file/preview", Upload("export-sync.docx", TeamsDocx));

        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var proposal = await JsonAsync(preview);
        Assert.Equal(("Export sync", 3), (proposal.GetProperty("subject").GetString(), proposal.GetProperty("passages").GetInt32()));
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.Zero), proposal.GetProperty("start").GetDateTimeOffset());
        Assert.Equal(["Elena Rossi", "Dario Conti", "Sara Galli"], proposal.GetProperty("attendees").EnumerateArray().Select(a => a.GetString()));
        Assert.Empty((await MeetingsAsync(mcp)).EnumerateArray());
        Assert.Empty((await mcp.CallAsync("list_excerpts")).EnumerateArray());
        Assert.Empty(daemon.Extraction.Requests);
    }

    [Fact]
    public async Task The_preview_route_answers_409_with_the_reason_for_a_file_it_refuses_and_400_with_no_file()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using var scan = await PostAsync(tray, "/tray/transcripts/file/preview", Upload("scan.pdf", TestTranscriptFiles.PdfWithoutText()));
        using var minutes = await PostAsync(tray, "/tray/transcripts/file/preview", Upload("minutes.docx", TestTranscriptFiles.Docx(Minutes.Split('\n'))));
        using var noFile = await PostAsync(tray, "/tray/transcripts/file/preview", Form(("subject", "Export sync")));
        using var json = await tray.PostAsync(new Uri("/tray/transcripts/file/preview", UriKind.Relative), JsonContent.Create(new { file = "export-sync.docx" }), Ct);

        Assert.Equal(
            (HttpStatusCode.Conflict, HttpStatusCode.Conflict, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest),
            (scan.StatusCode, minutes.StatusCode, noFile.StatusCode, json.StatusCode));
        Assert.Contains("no text layer", await DetailAsync(scan), StringComparison.Ordinal);
        Assert.Contains("no speaker turns found", await DetailAsync(minutes), StringComparison.Ordinal);
        Assert.Empty((await MeetingsAsync(mcp)).EnumerateArray());
    }

    [Fact]
    public async Task The_file_route_adds_the_uploaded_file_with_the_confirmed_fields_and_answers_as_add_transcript()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using var added = await PostAsync(
            tray,
            "/tray/transcripts/file",
            Upload(
                "export-sync.docx",
                TeamsDocx,
                ("subject", "Export sync, corrected"),
                ("start", "2026-11-03T14:05"),
                ("end", "2026-11-03T15:00"),
                ("attendees", "Dario Conti"),
                ("attendees", "Elena Rossi")));

        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var intake = await JsonAsync(added);
        Assert.Equal(3, intake.GetProperty("passages").GetInt32());
        var detail = (await mcp.CallAsync("get_meeting", new { meetingId = intake.GetProperty("meeting").GetString() })).GetProperty("meeting");
        Assert.Equal(("Export sync, corrected", "file"), (detail.GetProperty("subject").GetString(), detail.GetProperty("origin").GetString()));
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 14, 5, 0, TimeSpan.Zero), detail.GetProperty("start").GetDateTimeOffset());
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 15, 0, 0, TimeSpan.Zero), detail.GetProperty("end").GetDateTimeOffset());
        Assert.Equal(["Dario Conti", "Elena Rossi"], detail.GetProperty("attendees").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public async Task The_file_route_answers_400_without_a_file_a_subject_or_a_start_or_with_a_time_it_cannot_read_and_409_for_a_meeting_held()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        var held = (await mcp.CallAsync("add_transcript_file", new { path = UserFile("export-sync.docx", TeamsDocx), subject = "Export sync", start = "2026-11-03T14:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;

        using var noFile = await PostAsync(tray, "/tray/transcripts/file", Form(("subject", "Export sync"), ("start", "2026-11-03T14:00")));
        using var noSubject = await PostAsync(tray, "/tray/transcripts/file", Upload("export-sync.docx", TeamsDocx, ("start", "2026-11-03T14:00")));
        using var noStart = await PostAsync(tray, "/tray/transcripts/file", Upload("export-sync.docx", TeamsDocx, ("subject", "Export sync")));
        using var badTime = await PostAsync(tray, "/tray/transcripts/file", Upload("export-sync.docx", TeamsDocx, ("subject", "Export sync"), ("start", "Tuesday at two")));
        using var again = await PostAsync(tray, "/tray/transcripts/file", Upload("export-sync.docx", TeamsDocx, ("subject", "export sync"), ("start", "2026-11-03T14:00")));

        Assert.Equal(
            (HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.Conflict),
            (noFile.StatusCode, noSubject.StatusCode, noStart.StatusCode, badTime.StatusCode, again.StatusCode));
        Assert.Contains(held, await DetailAsync(again), StringComparison.Ordinal);
        Assert.Single((await MeetingsAsync(mcp)).EnumerateArray());
    }

    // "Give a file": the form filled with the missing transcript's meeting sends its
    // event with the file, so that the meeting is linked to it and the watch stops.
    [Fact]
    public async Task The_file_route_with_the_event_of_a_missing_transcript_links_the_meeting_and_the_watch_stops()
    {
        var today = new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
        var export = FakeCalendar.Meeting("evt-export", "Export sync", today.AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
        using var daemon = Daemon(new FakeCalendar().Holding(export), new FakeTranscripts());
        await using var mcp = await daemon.ConnectAsync();
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("calendarReadAt").ValueKind == JsonValueKind.String,
            "the calendar's read at start committed");
        await Polls.StartedAsync(mcp);
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await Polls.AtAsync(daemon, mcp, today.AddHours(10).AddMinutes(minutes));
        }

        using var tray = Bearer(daemon);
        using var added = await PostAsync(
            tray,
            "/tray/transcripts/file",
            Upload("export-sync.docx", TeamsDocx, ("subject", "Export sync"), ("start", "2026-11-04T10:00"), ("end", "2026-11-04T11:00"), ("event", "evt-export")));

        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var detail = (await mcp.CallAsync("get_meeting", new { meetingId = (await JsonAsync(added)).GetProperty("meeting").GetString() })).GetProperty("meeting");
        Assert.Equal(("evt-export", "file"), (detail.GetProperty("eventId").GetString(), detail.GetProperty("origin").GetString()));
        Assert.Empty((await mcp.CallAsync("list_meetings")).GetProperty("watches").EnumerateArray());
    }

    // The limit is the reader's 10 MB; the routes refuse a larger upload with 413 and the limit in the reason.
    [Fact]
    public async Task A_file_over_10_MB_is_refused_by_both_routes_with_413_and_nothing_is_kept()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        var large = new byte[(10 * 1024 * 1024) + 1];
        Encoding.UTF8.GetBytes("WEBVTT\n\nNOTE ").CopyTo(large, 0);

        using var preview = await PostAsync(tray, "/tray/transcripts/file/preview", Upload("large.vtt", large));
        using var added = await PostAsync(tray, "/tray/transcripts/file", Upload("large.vtt", large, ("subject", "Export sync"), ("start", "2026-11-03T14:00")));

        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.RequestEntityTooLarge), (preview.StatusCode, added.StatusCode));
        Assert.Contains("10 MB", await DetailAsync(preview), StringComparison.Ordinal);
        Assert.Contains("10 MB", await DetailAsync(added), StringComparison.Ordinal);
        Assert.Empty((await MeetingsAsync(mcp)).EnumerateArray());
    }

    // An upload is never written to disk, not even to ASP.NET Core's temporary file, which a
    // daemon stopped mid-request would leave behind. The form is buffered in memory up to the size it may have at most.
    [Fact]
    public void A_transcript_files_form_is_buffered_in_memory_up_to_the_largest_form_the_routes_read()
    {
        var form = Loom.Host.TrayApi.TranscriptFileForm();

        Assert.True(form.MultipartBodyLengthLimit > 10 * 1024 * 1024, "the form takes a file of 10 MB and its fields");
        Assert.True(form.MemoryBufferThreshold >= form.MultipartBodyLengthLimit, "a part as large as the routes read stays in memory");
    }

    [Fact]
    public async Task Both_file_routes_take_the_token_or_the_panels_cookie_and_refuse_anyone_else()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        using var anonymous = Browser(daemon);
        using var foreign = Bearer(daemon);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var panel = await SignedInAsync(daemon);

        using var previewWithoutToken = await PostAsync(anonymous, "/tray/transcripts/file/preview", Upload("export-sync.docx", TeamsDocx));
        using var addWithoutToken = await PostAsync(anonymous, "/tray/transcripts/file", Upload("export-sync.docx", TeamsDocx, ("subject", "Export sync"), ("start", "2026-11-03T14:00")));
        using var previewFromAfar = await PostAsync(foreign, "/tray/transcripts/file/preview", Upload("export-sync.docx", TeamsDocx));
        using var addFromAfar = await PostAsync(foreign, "/tray/transcripts/file", Upload("export-sync.docx", TeamsDocx, ("subject", "Export sync"), ("start", "2026-11-03T14:00")));
        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden),
            (previewWithoutToken.StatusCode, addWithoutToken.StatusCode, previewFromAfar.StatusCode, addFromAfar.StatusCode));
        Assert.Empty((await MeetingsAsync(mcp)).EnumerateArray());

        using var preview = await PostAsync(panel, "/tray/transcripts/file/preview", Upload("export-sync.docx", TeamsDocx));
        using var added = await PostAsync(panel, "/tray/transcripts/file", Upload("export-sync.docx", TeamsDocx, ("subject", "Export sync"), ("start", "2026-11-03T14:00")));

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (preview.StatusCode, added.StatusCode));
        Assert.Single((await MeetingsAsync(mcp)).EnumerateArray());
    }

    // The file itself is not kept, only its text as passages. A WebVTT larger than what a form
    // keeps in memory (64 KB), so that the upload is buffered to a temporary file, with a mark in a NOTE block, which the reader
    // skips: once the file is in meeting memory, no file in loom's folders, and no file new in the temporary folder, holds the
    // mark. The file given by path stays the user's, where it was and as it was.
    [Fact]
    public async Task A_file_uploaded_or_given_by_path_leaves_no_copy_in_looms_folders_or_the_temporary_folder()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        var mark = "loom-copy-mark-" + Guid.NewGuid().ToString("N");
        var vtt = TestTranscriptFiles.Vtt(
            "WEBVTT\n\nNOTE " + mark + " " + new string('x', 100 * 1024) + "\n\n"
            + "00:00:03.000 --> 00:00:08.000\n<v Rossi, Elena>We keep the retention at ninety days.</v>\n");
        var temp = Path.GetTempPath();
        var before = Directory.GetFiles(temp).ToHashSet(StringComparer.Ordinal);
        var path = UserFile("export-sync.vtt", vtt);

        using var uploaded = await PostAsync(tray, "/tray/transcripts/file", Upload("export-sync.vtt", vtt, ("subject", "Export sync"), ("start", "2026-11-03T14:00")));
        await mcp.CallAsync("add_transcript_file", new { path, subject = "Release review", start = "2026-11-04T09:00:00+00:00" });

        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        Assert.Equal(2, (await MeetingsAsync(mcp)).GetArrayLength());
        var bytes = Encoding.UTF8.GetBytes(mark);
        await Eventually.HoldsAsync(
            () => Task.FromResult(
                !Directory.EnumerateFiles(daemon.Root, "*", SearchOption.AllDirectories)
                    .Concat(Directory.GetFiles(temp).Where(f => !before.Contains(f)))
                    .Any(f => Holds(f, bytes))),
            "no copy of the file left in loom's folders or the temporary folder");
        Assert.Equal(vtt, await File.ReadAllBytesAsync(path, Ct));
    }

    // Whether the file holds the bytes; a file another process holds closed to reading, or gone meanwhile, holds nothing
    // this test can see.
    private static bool Holds(string file, byte[] bytes)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.GetBuffer().AsSpan(0, (int)copy.Length).IndexOf(bytes) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ---- Helpers ----

    private static MultipartFormDataContent Upload(string name, byte[] bytes, params (string Name, string Value)[] fields)
    {
        var form = Form(fields);
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", name);
        return form;
    }

    private static MultipartFormDataContent Form(params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        return form;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient http, string route, HttpContent body)
    {
        using (body)
        {
            return await http.PostAsync(new Uri(route, UriKind.Relative), body, Ct);
        }
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.Clone();
    }

    private static async Task<string> DetailAsync(HttpResponseMessage response) =>
        (await JsonAsync(response)).TryGetProperty("detail", out var detail) ? detail.GetString() ?? string.Empty : string.Empty;

    private static HttpClient Browser(DaemonFactory daemon) =>
        daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    private static HttpClient Bearer(DaemonFactory daemon)
    {
        var http = Browser(daemon);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }

    private static async Task<HttpClient> SignedInAsync(DaemonFactory daemon)
    {
        using var http = Browser(daemon);
        using var opened = await http.PostAsync(new Uri("/panel/session", UriKind.Relative), JsonContent.Create(new { token = daemon.Token }), Ct);
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        var panel = Browser(daemon);
        panel.DefaultRequestHeaders.Add("Cookie", Assert.Single(opened.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return panel;
    }
}
