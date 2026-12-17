using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The folder view of the tabs of cards, in Chromium against the daemon on a real loopback port:
/// each of Now, Your list, Waiting, Deferred and Answered has a check box "Folder view", off unless the setting
/// <c>Panel:FolderView</c> is true; checked, its cards are grouped under one heading per folder with how many cards it holds,
/// a heading closes and opens its folder, and a folder closed stays so when the page reads the daemon again.
/// </summary>
public sealed class PanelFolderViewTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private const string SessionId = "3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f";

    // The tabs of cards, each with its box.
    private static readonly string[] CardTabs = ["now", "list", "waiting", "deferred", "answered"];

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static async Task<PanelPage> OpenAsync(Chromium chromium, DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        return panel;
    }

    private static ILocator Box(PanelPage panel, string tab) => panel.Page.Locator($"#folder-view-{tab}");

    private static ILocator Folder(ILocator tab, string name) => tab.Locator($"details.folder[data-folder=\"{name}\"]");

    // Three candidates waiting: one from a Claude Code session in foo, two from pasted text.
    private static async Task ThreeCandidatesAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await Polls.StartedAsync(mcp);
        var t0 = daemon.Time.GetUtcNow();
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId, cwd: "/home/dario/dev/foo")
            .User(t0.AddMinutes(-20), "I will drop LEDGER_OLD on Thursday.")
            .Write(t0);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Drop LEDGER_OLD", Holding.Thursday)));
        await Polls.AtAsync(daemon, mcp, t0.AddMinutes(15));
        await Holding.CandidateAsync(daemon, mcp);
        await Holding.CandidateAsync(daemon, mcp);
    }

    [Fact]
    public async Task Checked_a_tabs_box_groups_its_cards_by_folder_with_their_count_for_that_tab_only_and_unchecked_lists_them_again()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await ThreeCandidatesAsync(daemon, mcp);
        await using var panel = await OpenAsync(chromium, daemon);
        await panel.Tab("waiting").ClickAsync();

        foreach (var tab in CardTabs)
        {
            await Expect(Box(panel, tab)).Not.ToBeCheckedAsync();
        }

        await Expect(panel.Waiting.Locator(".cards > article")).ToHaveCountAsync(3);
        await Expect(panel.Waiting.Locator("details.folder")).ToHaveCountAsync(0);

        await Box(panel, "waiting").CheckAsync();

        await Expect(panel.Waiting.Locator("details.folder")).ToHaveCountAsync(2);
        // The candidates come newest first, so "Other" holds the first card; it is drawn last all the same.
        await Expect(panel.Waiting.Locator("details.folder > summary .folder-name")).ToHaveTextAsync(["foo", "Other"]);
        await Expect(Folder(panel.Waiting, "foo").Locator("summary")).ToHaveTextAsync("foo 1");
        await Expect(Folder(panel.Waiting, "foo").Locator("article")).ToHaveCountAsync(1);
        await Expect(Folder(panel.Waiting, "Other").Locator("summary")).ToHaveTextAsync("Other 2");
        await Expect(Folder(panel.Waiting, "Other").Locator("article")).ToHaveCountAsync(2);
        await Expect(panel.Tab("waiting")).ToHaveTextAsync("Waiting 3");
        foreach (var tab in CardTabs.Where(t => t != "waiting"))
        {
            await Expect(Box(panel, tab)).Not.ToBeCheckedAsync();
        }

        await Box(panel, "waiting").UncheckAsync();

        await Expect(panel.Waiting.Locator("details.folder")).ToHaveCountAsync(0);
        await Expect(panel.Waiting.Locator(".cards > article")).ToHaveCountAsync(3);
    }

    [Fact]
    public async Task A_folder_closed_with_its_heading_stays_closed_when_the_page_reads_again_and_opens_with_another_click()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await ThreeCandidatesAsync(daemon, mcp);
        await using var panel = await OpenAsync(chromium, daemon);
        await panel.Tab("waiting").ClickAsync();
        await Box(panel, "waiting").CheckAsync();
        var other = Folder(panel.Waiting, "Other");
        await Expect(other.Locator("article").First).ToBeVisibleAsync();

        await other.Locator("summary").ClickAsync();
        await Expect(other.Locator("article").First).ToBeHiddenAsync();
        await Holding.CandidateAsync(daemon, mcp);
        await panel.ReadAgainAsync();

        await Expect(other.Locator("summary")).ToHaveTextAsync("Other 3");
        await Expect(other.Locator("article").First).ToBeHiddenAsync();
        await Expect(Folder(panel.Waiting, "foo").Locator("article")).ToBeVisibleAsync();

        await other.Locator("summary").ClickAsync();
        await Expect(other.Locator("article")).ToHaveCountAsync(3);
        await Expect(other.Locator("article").First).ToBeVisibleAsync();
    }

    [Fact]
    public async Task With_the_setting_on_every_tab_of_cards_opens_in_the_folder_view_and_its_box_still_turns_it_off()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path, new Dictionary<string, string?> { ["Panel:FolderView"] = "true" });
        await using var mcp = await daemon.ConnectAsync();
        await ThreeCandidatesAsync(daemon, mcp);
        await using var panel = await OpenAsync(chromium, daemon);
        await panel.Tab("waiting").ClickAsync();

        foreach (var tab in CardTabs)
        {
            await Expect(Box(panel, tab)).ToBeCheckedAsync();
        }

        await Expect(panel.Waiting.Locator("details.folder")).ToHaveCountAsync(2);

        await Box(panel, "waiting").UncheckAsync();

        await Expect(panel.Waiting.Locator("details.folder")).ToHaveCountAsync(0);
        await Expect(Box(panel, "list")).ToBeCheckedAsync();
    }

    [Fact]
    public async Task Saving_the_setting_in_the_settings_tab_turns_the_folder_view_on_at_once_in_every_tab_of_cards()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await ThreeCandidatesAsync(daemon, mcp);
        await using var panel = await OpenAsync(chromium, daemon);
        await panel.Tab("list").ClickAsync();
        await Box(panel, "list").CheckAsync();
        await Box(panel, "list").UncheckAsync();

        await panel.Tab("settings").ClickAsync();
        var settings = panel.Page.Locator("#settings");
        await settings.GetByLabel("Folder view", new LocatorGetByLabelOptions { Exact = true }).SelectOptionAsync("true");
        await PanelPage.Button(settings, "Save").ClickAsync();
        await Expect(settings.GetByRole(AriaRole.Status)).ToContainTextAsync("Saved");

        foreach (var tab in CardTabs)
        {
            await Expect(Box(panel, tab)).ToBeCheckedAsync();
        }

        await panel.Tab("waiting").ClickAsync();
        await Expect(panel.Waiting.Locator("details.folder")).ToHaveCountAsync(2);
    }

    [Fact]
    public async Task An_answer_hides_its_card_and_its_folder_counts_one_less_and_a_folder_left_empty_is_hidden()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await ThreeCandidatesAsync(daemon, mcp);
        await using var panel = await OpenAsync(chromium, daemon);
        await panel.Tab("waiting").ClickAsync();
        await Box(panel, "waiting").CheckAsync();
        var other = Folder(panel.Waiting, "Other");
        var foo = Folder(panel.Waiting, "foo");

        await PanelPage.Button(other.Locator("article").First, "Confirm").ClickAsync();

        await Expect(other.Locator("summary")).ToHaveTextAsync("Other 1");

        await PanelPage.Button(foo.Locator("article").First, "Confirm").ClickAsync();

        await Expect(foo).ToBeHiddenAsync();
    }
}
