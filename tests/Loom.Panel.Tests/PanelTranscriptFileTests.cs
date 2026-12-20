using System.Collections.Concurrent;
using System.Text.Json;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// Transcript files in the panel's Meetings tab, in Chromium
/// against the daemon on a real loopback port with its real file reader, on files the tests build in memory: "Add a file"
/// beside "Paste a transcript" opens a form whose file is read by the daemon at once (the preview route) and fills the subject,
/// the start and the attendees with what the file proposes, with how many passages it reads, for the user to confirm or
/// correct, and nothing is added until "Add"; "Give a file" on a missing transcript opens the same form filled with the
/// meeting, which the file does not change, and sends the meeting's event with the file. Every word of a refusal is the
/// daemon's. The daemon's zone is UTC and it is Wednesday
/// 4 November 2026, 09:30.
/// </summary>
public sealed class PanelTranscriptFileTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly CalendarEvent Export =
        FakeCalendar.Meeting("evt-export", "Export sync", Today.AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static FilePayload TeamsDocx { get; } = new()
    {
        Name = "export-sync.docx",
        MimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        Buffer = TestTranscriptFiles.Docx(TestTranscriptFiles.TeamsLines),
    };

    private static FilePayload TeamsDownload { get; } = new()
    {
        Name = "Export sync.docx",
        MimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        Buffer = TestTranscriptFiles.Docx(TestTranscriptFiles.TeamsDownloadParagraphs),
    };

    private static ILocator Form(PanelPage panel) => panel.Page.Locator("#transcript-file-form");

    private static ILocator Field(PanelPage panel, string label) =>
        Form(panel).GetByLabel(label, new LocatorGetByLabelOptions { Exact = true });

    private static ILocator MissingRow(PanelPage panel, string eventId) =>
        panel.Page.Locator($"#meetings-missing li[data-event=\"{eventId}\"]");

    private static ILocator InMemory(PanelPage panel) => panel.Page.Locator("#meetings-list");

    private DaemonFactory StartDaemon(FakeCalendar? calendar = null)
    {
        var daemon = LoopbackDaemon.Start(_root.Path, calendar: calendar, transcripts: calendar is null ? null : new FakeTranscripts());
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        return daemon;
    }

    // The Meetings tab, on Missing, where the forms and the missing transcripts are.
    private async Task<PanelPage> OpenOnMeetingsAsync(DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        await panel.Tab("meetings").ClickAsync();
        await panel.Tab("meetings-missing").ClickAsync();
        return panel;
    }

    // The paths of the requests the page sends to the two file routes, in order.
    private static ConcurrentQueue<string> FileRequests(PanelPage panel)
    {
        var sent = new ConcurrentQueue<string>();
        panel.Page.Request += (_, request) =>
        {
            var path = new Uri(request.Url).AbsolutePath;
            if (path.StartsWith("/tray/transcripts/file", StringComparison.Ordinal))
            {
                sent.Enqueue(path);
            }
        };
        return sent;
    }

    [Fact]
    public async Task Add_a_file_beside_paste_a_transcript_fills_the_form_with_what_the_file_proposes_and_nothing_is_added_before_add()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon);
        var sent = FileRequests(panel);

        Assert.Equal(1, await panel.Page.Locator("#meetings #transcript #transcript-file-open").CountAsync());
        await Expect(Form(panel)).ToBeHiddenAsync();
        await panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Add a file", Exact = true }).ClickAsync();
        await Expect(Form(panel)).ToBeVisibleAsync();
        await Field(panel, "File").SetInputFilesAsync(TeamsDocx);

        await Expect(panel.Page.Locator("#transcript-file-read")).ToContainTextAsync("3 passages");
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("Export sync");
        await Expect(Field(panel, "Start")).ToHaveValueAsync("2026-11-03T14:00");
        await Expect(Field(panel, "End")).ToHaveValueAsync("");
        await Expect(Field(panel, "Attendees")).ToHaveValueAsync("Elena Rossi\nDario Conti\nSara Galli");
        Assert.Equal(["/tray/transcripts/file/preview"], sent);
        Assert.Empty((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
        Assert.Empty(daemon.Extraction.Requests);

        await Field(panel, "Subject").FillAsync("Export sync, retention");
        await PanelPage.Button(Form(panel), "Add").ClickAsync();

        await Expect(panel.Page.Locator("#transcript-file-added")).ToContainTextAsync("Export sync, retention");
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("");
        await Expect(InMemory(panel)).ToContainTextAsync("Export sync, retention");
        Assert.Equal(["/tray/transcripts/file/preview", "/tray/transcripts/file"], sent);
        var meeting = Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
        Assert.Equal(("Export sync, retention", "file", 3), (meeting.GetProperty("subject").GetString(), meeting.GetProperty("origin").GetString(), meeting.GetProperty("passages").GetInt32()));
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.Zero), meeting.GetProperty("start").GetDateTimeOffset());
    }

    // A real Teams download proposes its title without the recording's suffix and an end
    // from its duration, written to the minute as the start is; a file chosen after it that proposes no end empties the field.
    [Fact]
    public async Task A_teams_download_fills_the_end_from_its_duration_and_a_file_with_no_duration_empties_it()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Add a file", Exact = true }).ClickAsync();
        await Field(panel, "File").SetInputFilesAsync(TeamsDownload);

        await Expect(panel.Page.Locator("#transcript-file-read")).ToContainTextAsync("3 passages");
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("Export sync");
        await Expect(Field(panel, "Start")).ToHaveValueAsync("2026-11-03T14:00");
        await Expect(Field(panel, "End")).ToHaveValueAsync("2026-11-03T15:02");

        await Field(panel, "File").SetInputFilesAsync(TeamsDocx);

        await Expect(panel.Page.Locator("#transcript-file-read")).ToContainTextAsync("export-sync.docx");
        await Expect(Field(panel, "End")).ToHaveValueAsync("");
    }

    [Fact]
    public async Task Give_a_file_on_a_missing_transcript_opens_the_file_form_filled_with_the_meeting_and_adding_it_links_the_meeting()
    {
        using var daemon = StartDaemon(new FakeCalendar().Holding(Export));
        await using var mcp = await daemon.ConnectAsync();
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("calendarReadAt").ValueKind == JsonValueKind.String,
            "the calendar's read at start committed");
        await Polls.StartedAsync(mcp);
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await Polls.AtAsync(daemon, mcp, Today.AddHours(10).AddMinutes(minutes));
        }

        await using var panel = await OpenOnMeetingsAsync(daemon);
        var row = MissingRow(panel, "evt-export");
        await Expect(PanelPage.Button(row, "Paste it")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(row, "Skip")).ToBeVisibleAsync();

        await PanelPage.Button(row, "Give a file").ClickAsync();

        await Expect(Form(panel)).ToBeVisibleAsync();
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("Export sync");
        await Expect(Field(panel, "Start")).ToHaveValueAsync("2026-11-04T10:00");
        await Expect(Field(panel, "End")).ToHaveValueAsync("2026-11-04T11:00");
        await Expect(Field(panel, "Attendees")).ToHaveValueAsync("Paolo Neri\nDario Conti\nSara Galli");

        // The file's header says 3 November at 14:00; the meeting is the calendar's, and stays so.
        await Field(panel, "File").SetInputFilesAsync(TeamsDocx);
        await Expect(panel.Page.Locator("#transcript-file-read")).ToContainTextAsync("3 passages");
        await Expect(Field(panel, "Start")).ToHaveValueAsync("2026-11-04T10:00");
        await Expect(Field(panel, "Attendees")).ToHaveValueAsync("Paolo Neri\nDario Conti\nSara Galli");
        await PanelPage.Button(Form(panel), "Add").ClickAsync();

        await Expect(panel.Page.Locator("#transcript-file-added")).ToContainTextAsync("Export sync");
        await Expect(MissingRow(panel, "evt-export")).ToHaveCountAsync(0);
        var listed = await mcp.CallAsync("list_meetings");
        Assert.Empty(listed.GetProperty("watches").EnumerateArray());
        var meetingId = Assert.Single(listed.GetProperty("meetings").EnumerateArray()).GetProperty("id").GetString();
        var meeting = (await mcp.CallAsync("get_meeting", new { meetingId })).GetProperty("meeting");
        Assert.Equal(("evt-export", "file"), (meeting.GetProperty("eventId").GetString(), meeting.GetProperty("origin").GetString()));
        Assert.Equal(Export.Start, meeting.GetProperty("start").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_file_loom_cannot_read_shows_the_daemons_reason_when_it_is_chosen_and_nothing_is_added()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Add a file", Exact = true }).ClickAsync();
        await Field(panel, "File").SetInputFilesAsync(new FilePayload { Name = "scan.pdf", MimeType = "application/pdf", Buffer = TestTranscriptFiles.PdfWithoutText() });

        var refused = panel.Page.Locator("#transcript-file-refused");
        await Expect(refused).ToBeVisibleAsync();
        await Expect(refused).ToContainTextAsync("no text layer");
        Assert.Empty((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
    }

    [Fact]
    public async Task A_file_of_a_meeting_loom_holds_shows_the_daemons_reason_on_add_and_keeps_the_form()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        var held = (await mcp.CallAsync("add_transcript", new
        {
            text = "Elena Rossi: We keep the retention at ninety days.",
            subject = "Export sync",
            start = "2026-11-03T14:00:00+00:00",
        })).GetProperty("meeting").GetString()!;
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Add a file", Exact = true }).ClickAsync();
        await Field(panel, "File").SetInputFilesAsync(TeamsDocx);
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("Export sync");
        await PanelPage.Button(Form(panel), "Add").ClickAsync();

        var refused = panel.Page.Locator("#transcript-file-refused");
        await Expect(refused).ToBeVisibleAsync();
        await Expect(refused).ToContainTextAsync(held);
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("Export sync");
        await Expect(Field(panel, "Start")).ToHaveValueAsync("2026-11-03T14:00");
        Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
    }
}
