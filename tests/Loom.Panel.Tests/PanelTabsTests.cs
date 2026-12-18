using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The panel in tabs, in Chromium against the daemon on a real loopback port: every
/// section is a tab of its own, Now · Your list · Suggestions · Waiting · Deferred · Answered · People · Meetings
/// (WAI-ARIA tabs, the arrow keys, Home and End), the capture box above them; Settings is a button at the top, not a tab. The page opens on the first of Now, Your list,
/// Waiting and Deferred that holds something, Now when none does; the read every 30 seconds never changes the tab, a click on
/// a notification opens Now. Those four tabs show how many cards they hold ("Waiting 4"), Suggestions how many suggestions it
/// shows, the others none. An answer leaves
/// its tab at once; the answer and its "Undo" are in Answered only. The page's clock is the test's; the daemon's zone is
/// UTC and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class PanelTabsTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    // The panels, in the tabs' order (Meetings, the eighth,
    // Suggestions after Your list).
    private static readonly string[] Panels = ["now", "list", "suggestions", "waiting", "deferred", "answered", "people", "meetings"];

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static async Task<PanelPage> OpenAsync(Chromium chromium, DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        return panel;
    }

    // The tab selected, and its panel the only one shown.
    private static async Task SelectedAsync(PanelPage panel, string selected)
    {
        foreach (var id in Panels)
        {
            await Expect(panel.Tab(id)).ToHaveAttributeAsync("aria-selected", id == selected ? "true" : "false");
            if (id == selected)
            {
                await Expect(panel.Page.Locator($"#{id}")).ToBeVisibleAsync();
            }
            else
            {
                await Expect(panel.Page.Locator($"#{id}")).ToBeHiddenAsync();
            }
        }
    }

    [Fact]
    public async Task Every_section_is_a_tab_of_its_own_in_the_order_now_your_list_waiting_deferred_answered_people_meetings_under_the_box()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await OpenAsync(chromium, daemon);

        await Expect(panel.Page.GetByRole(AriaRole.Tab)).ToHaveTextAsync(["Now", "Your list", "Suggestions", "Waiting", "Deferred", "Answered", "People", "Meetings"]);
        Assert.True(
            await panel.Page.EvaluateAsync<bool>(
                "() => document.querySelector('#capture').compareDocumentPosition(document.querySelector('[role=\"tablist\"]')) & Node.DOCUMENT_POSITION_FOLLOWING"),
            "the box is above the tabs");
        foreach (var id in Panels)
        {
            await Expect(panel.Tab(id)).ToHaveAttributeAsync("role", "tab");
            await Expect(panel.Tab(id)).ToHaveAttributeAsync("aria-controls", id);
            await Expect(panel.Page.Locator($"#{id}")).ToHaveAttributeAsync("role", "tabpanel");
            await Expect(panel.Page.Locator($"#{id}")).ToHaveAttributeAsync("aria-labelledby", $"tab-{id}");
        }

        foreach (var id in Panels)
        {
            await panel.Tab(id).ClickAsync();

            await SelectedAsync(panel, id);
            await Expect(panel.Page.GetByLabel("Write something down")).ToBeVisibleAsync();
        }
    }

    [Fact]
    public async Task The_arrow_keys_move_between_the_tabs_wrapping_round_and_home_and_end_go_to_the_first_and_the_last()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await OpenAsync(chromium, daemon);
        await panel.Tab("now").FocusAsync();

        foreach (var id in Panels.Skip(1))
        {
            await panel.Page.Keyboard.PressAsync("ArrowRight");

            await Expect(panel.Tab(id)).ToBeFocusedAsync();
            await SelectedAsync(panel, id);
        }

        await panel.Page.Keyboard.PressAsync("ArrowRight");
        await Expect(panel.Tab("now")).ToBeFocusedAsync();
        await SelectedAsync(panel, "now");

        await panel.Page.Keyboard.PressAsync("ArrowLeft");
        await Expect(panel.Tab("meetings")).ToBeFocusedAsync();
        await SelectedAsync(panel, "meetings");

        await panel.Page.Keyboard.PressAsync("Home");
        await Expect(panel.Tab("now")).ToBeFocusedAsync();
        await SelectedAsync(panel, "now");

        await panel.Page.Keyboard.PressAsync("End");
        await Expect(panel.Tab("meetings")).ToBeFocusedAsync();
        await SelectedAsync(panel, "meetings");
    }

    [Theory]
    [InlineData("nothing", "now")]
    [InlineData("a decision due, a step of the list and a candidate", "now")]
    [InlineData("a step of the list, a candidate and a deferred decision", "list")]
    [InlineData("a candidate and a deferred decision", "waiting")]
    [InlineData("a deferred decision", "deferred")]
    public async Task The_page_opens_on_the_first_of_now_your_list_waiting_and_deferred_that_holds_something_and_on_now_when_none_does(string holding, string opened)
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        switch (holding)
        {
            case "a decision due, a step of the list and a candidate":
                await Holding.CandidateAsync(daemon, mcp);
                await Holding.DueAsync(daemon, mcp);
                await Holding.WrittenDownAsync(daemon, mcp, new { text = "Comprare il latte", noReminder = true });
                break;
            case "a step of the list, a candidate and a deferred decision":
                await Holding.DeferredAsync(daemon, mcp);
                await Holding.CandidateAsync(daemon, mcp);
                await Holding.WrittenDownAsync(daemon, mcp, new { text = "Comprare il latte", noReminder = true });
                break;
            case "a candidate and a deferred decision":
                await Holding.DeferredAsync(daemon, mcp);
                await Holding.CandidateAsync(daemon, mcp);
                break;
            case "a deferred decision":
                await Holding.DeferredAsync(daemon, mcp);
                break;
        }

        await using var panel = await OpenAsync(chromium, daemon);

        await SelectedAsync(panel, opened);
    }

    [Fact]
    public async Task The_read_every_30_seconds_never_changes_the_tab_and_updates_the_counts()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await OpenAsync(chromium, daemon);
        await SelectedAsync(panel, "now");

        await Holding.CandidateAsync(daemon, mcp);
        await panel.ReadAgainAsync();

        await Expect(panel.Tab("waiting")).ToHaveTextAsync("Waiting 1");
        await SelectedAsync(panel, "now");

        await panel.SettingsButton.ClickAsync();
        await Holding.WrittenDownAsync(daemon, mcp, new { text = "Comprare il latte", noReminder = true });
        await panel.ReadAgainAsync();

        await Expect(panel.Tab("list")).ToHaveTextAsync("Your list 1");
        await Expect(panel.Page.Locator("#settings")).ToBeVisibleAsync();
        await Expect(panel.SettingsButton).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(panel.Now).ToBeHiddenAsync();
    }

    // The notification is raised for what Now holds.
    [Fact]
    public async Task A_click_on_a_notification_opens_now_which_holds_what_raised_it()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await Holding.CandidateAsync(daemon, mcp);
        await using var panel = await OpenAsync(chromium, daemon);
        await SelectedAsync(panel, "waiting");

        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await panel.ReadAgainAsync();
        Assert.Single(await panel.NotificationsAsync());
        await SelectedAsync(panel, "waiting");

        await panel.Page.EvaluateAsync("() => window.__raised[0].self.onclick()");

        await SelectedAsync(panel, "now");
        await Expect(panel.Card(decisionId)).ToBeVisibleAsync();
    }

    // A tab with nothing shows no number, as a card with no push shows
    // no count.
    [Fact]
    public async Task Now_your_list_waiting_and_deferred_show_how_many_cards_they_hold_and_answered_people_and_meetings_none()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await Holding.CandidateAsync(daemon, mcp);
        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await Holding.WrittenDownAsync(daemon, mcp, new { text = "Comprare il latte", noReminder = true });
        await Holding.WrittenDownAsync(daemon, mcp, new { text = "Pagare la bolletta", noReminder = true });
        await using var panel = await OpenAsync(chromium, daemon);

        await Expect(panel.Page.GetByRole(AriaRole.Tab)).ToHaveTextAsync(["Now 1", "Your list 2", "Suggestions", "Waiting 1", "Deferred", "Answered", "People", "Meetings"]);

        await PanelPage.Button(panel.Card(decisionId), "Done").ClickAsync();

        await Expect(panel.Page.GetByRole(AriaRole.Tab)).ToHaveTextAsync(["Now", "Your list 2", "Suggestions", "Waiting 1", "Deferred", "Answered", "People", "Meetings"]);
        await Expect(panel.Answered.Locator("article")).ToHaveCountAsync(1);

        await Holding.CandidateAsync(daemon, mcp);
        await panel.ReadAgainAsync();

        await Expect(panel.Tab("waiting")).ToHaveTextAsync("Waiting 2");
    }

    // In the panel an answered card leaves its tab at once, instead of moving to
    // the end of its page, among the answered.
    [Fact]
    public async Task An_answer_leaves_its_tab_at_once_and_the_answer_and_its_undo_are_in_answered_only()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await OpenAsync(chromium, daemon);
        await SelectedAsync(panel, "now");

        await PanelPage.Button(panel.Card(decisionId), "Done").ClickAsync();

        await Expect(panel.Page.Locator($"[data-decision=\"{decisionId}\"]")).ToHaveCountAsync(0);
        await Expect(panel.Page.Locator($"main [data-card=\"{decisionId}\"]")).ToHaveCountAsync(1);
        var answered = panel.Answered.Locator($"article[data-card=\"{decisionId}\"]");
        await Expect(answered).ToHaveCountAsync(1);
        await SelectedAsync(panel, "now");

        await panel.Tab("answered").ClickAsync();

        await Expect(answered).ToBeVisibleAsync();
        await Expect(answered).ToContainTextAsync("Send the retention ADR");
        await Expect(PanelPage.Button(answered, "Undo")).ToBeVisibleAsync();
    }
}
