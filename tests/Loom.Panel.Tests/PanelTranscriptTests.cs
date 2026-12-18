using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The panel's form for a meeting's transcript, in Chromium
/// against the daemon on a real loopback port: opened by "Paste a transcript" in the Meetings tab, its subject, start, end,
/// attendees (one per line) and text sent through the tray API to the command MCP calls, every word of a
/// refusal the daemon's.
/// </summary>
public sealed class PanelTranscriptTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private const string Text = """
        Elena Rossi: We keep the retention at ninety days.
        Dario Conti: Fine. I will write the ADR tomorrow.
        """;

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Form(PanelPage panel) => panel.Page.Locator("#transcript-form");

    private static ILocator Field(PanelPage panel, string label) =>
        Form(panel).GetByLabel(label, new LocatorGetByLabelOptions { Exact = true });

    private static async Task<PanelPage> OpenAsync(Chromium chromium, DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        return panel;
    }

    // The form sits in the Meetings tab, under Missing, no longer under the box.
    private static async Task FillAsync(PanelPage panel, string subject)
    {
        await panel.Tab("meetings").ClickAsync();
        await panel.Tab("meetings-missing").ClickAsync();
        await panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Paste a transcript", Exact = true }).ClickAsync();
        await Field(panel, "Subject").FillAsync(subject);
        await Field(panel, "Start").FillAsync("2026-11-03T14:00");
        await Field(panel, "End").FillAsync("2026-11-03T15:00");
        await Field(panel, "Attendees").FillAsync("Dario Conti\nElena Rossi");
        await Field(panel, "Transcript").FillAsync(Text);
    }

    [Fact]
    public async Task A_transcript_pasted_in_the_form_becomes_a_meeting_and_its_candidate_waits_with_the_meeting_as_its_source()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Write the ADR", new DateOnly(2026, 11, 4), ExtractedAction.WriteDocument)));
        await using var panel = await OpenAsync(chromium, daemon);

        await Expect(Form(panel)).ToBeHiddenAsync();
        await FillAsync(panel, "Export sync");
        await PanelPage.Button(Form(panel), "Add").ClickAsync();

        await Expect(panel.Page.Locator("#transcript-added")).ToContainTextAsync("Export sync");
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("");
        await Eventually.HoldsAsync(async () => (await mcp.CallAsync("list_meetings")).GetProperty("meetings").GetArrayLength() == 1, "the meeting kept by the daemon");
        var meetingId = (await mcp.CallAsync("list_meetings")).GetProperty("meetings")[0].GetProperty("id").GetString()!;
        var meeting = (await mcp.CallAsync("get_meeting", new { meetingId })).GetProperty("meeting");
        Assert.Equal(("Export sync", new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.Zero)), (meeting.GetProperty("subject").GetString(), meeting.GetProperty("start").GetDateTimeOffset()));
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 15, 0, 0, TimeSpan.Zero), meeting.GetProperty("end").GetDateTimeOffset());
        Assert.Equal(["Dario Conti", "Elena Rossi"], meeting.GetProperty("attendees").EnumerateArray().Select(a => a.GetString()));

        await panel.Tab("waiting").ClickAsync();
        var card = panel.Waiting.Locator("article[data-candidate]");
        await Expect(card).ToHaveCountAsync(1);
        await Expect(card).ToContainTextAsync("meeting \"Export sync\", Tue 3 Nov, 14:00");
        await Expect(card).ToContainTextAsync("Write the ADR");
    }

    [Fact]
    public async Task The_same_meeting_pasted_again_shows_the_daemons_reason_keeps_the_form_and_adds_nothing()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Nothing());
        var first = (await mcp.CallAsync("add_transcript", new { text = Text, subject = "Export sync", start = "2026-11-03T14:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        await using var panel = await OpenAsync(chromium, daemon);

        await FillAsync(panel, "Export sync");
        await PanelPage.Button(Form(panel), "Add").ClickAsync();

        var refused = panel.Page.Locator("#transcript-refused");
        await Expect(refused).ToBeVisibleAsync();
        await Expect(refused).ToContainTextAsync(first);
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("Export sync");
        await Expect(Field(panel, "Transcript")).ToHaveValueAsync(Text);
        Assert.Equal(1, (await mcp.CallAsync("list_meetings")).GetProperty("meetings").GetArrayLength());
    }
}
