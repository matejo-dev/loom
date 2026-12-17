using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// A meeting to set up in the panel, in Chromium against the daemon on a real
/// loopback port: the capture box's preview shows "Open the draft", a link that opens Outlook on the web's meeting draft in a
/// new tab, and says when the person is not in People; the line's row in *Your list* and its card in *Now* carry the same
/// link, and the card's "Sent" answers it done. The test never follows the link: no call leaves the machine. The daemon's
/// zone is UTC and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class PanelMeetingDraftTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private const string Line = "Fissare una call con Sara sul budget giovedì alle 10";

    private const string Url =
        "https://outlook.office.com/calendar/0/deeplink/compose"
        + "?subject=sul%20budget&startdt=2026-11-05T10%3A00%3A00&enddt=2026-11-05T10%3A30%3A00&to=sara.galli%40example.com"
        + "&body=Fissare%20una%20call%20con%20Sara%20sul%20budget%20gioved%C3%AC%20alle%2010";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Box(PanelPage panel) => panel.Page.GetByLabel("Write something down");

    private static ILocator Draft(ILocator within) =>
        within.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Open the draft", Exact = true });

    private static async Task AddSaraAsync(LoomMcp mcp) =>
        await mcp.CallAsync("add_person", new { alias = "Sara", name = "Sara Galli", address = "sara.galli@example.com" });

    [Fact]
    public async Task The_preview_shows_the_draft_as_a_link_opening_in_a_new_tab_and_says_when_the_person_is_not_in_people()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await AddSaraAsync(mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        await Box(panel).FillAsync(Line);
        await panel.Page.Clock.RunForAsync(200);

        var capture = panel.Page.Locator("#capture");
        var draft = Draft(capture);
        await Expect(draft).ToHaveAttributeAsync("href", Url);
        await Expect(draft).ToHaveAttributeAsync("target", "_blank");
        await Expect(panel.Page.Locator("#capture-reading")).ToHaveTextAsync("no date: in the next digest");

        await Box(panel).FillAsync("Organizzare la riunione con Luca");
        await panel.Page.Clock.RunForAsync(200);

        await Expect(panel.Page.Locator("#capture-reading")).ToContainTextAsync("Luca is not in People: add them to fill the attendee");
        await Expect(Draft(capture)).ToHaveCountAsync(1);
        Assert.DoesNotContain("&to=", await Draft(capture).GetAttributeAsync("href"), StringComparison.Ordinal);

        await Box(panel).FillAsync("Comprare il latte");
        await panel.Page.Clock.RunForAsync(200);

        await Expect(Draft(capture)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task The_row_in_your_list_and_the_card_in_now_carry_the_draft_and_sent_answers_the_card_done()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await AddSaraAsync(mcp);
        var step = await Holding.WrittenDownAsync(daemon, mcp, new { text = Line, quick = "tomorrow" });
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        await panel.Tab("list").ClickAsync();
        var row = panel.YourList.Locator($"article[data-step=\"{step}\"]");
        await Expect(Draft(row)).ToHaveAttributeAsync("href", Url);
        await Expect(PanelPage.Button(row, "Sent")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(row, "Done")).ToHaveCountAsync(0);

        await Polls.AtAsync(daemon, mcp, Holding.ThursdayNine);
        await panel.ReadAgainAsync();
        await panel.Tab("now").ClickAsync();

        var card = panel.Now.Locator("article[data-decision]");
        await Expect(card).ToHaveCountAsync(1);
        await Expect(Draft(card)).ToHaveAttributeAsync("href", Url);
        await Expect(Draft(card)).ToHaveAttributeAsync("target", "_blank");
        await Expect(PanelPage.Button(card, "Done")).ToHaveCountAsync(0);

        await PanelPage.Button(card, "Sent").ClickAsync();

        await Expect(card).ToHaveCountAsync(0);
        var planId = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString()!;
        await Eventually.HoldsAsync(async () => await Holding.StepStateAsync(mcp, planId) == "done", "the step marked done by Sent");
    }
}
