using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The panel's People tab, in Chromium against the daemon on a real loopback
/// port: the user's own list of people, searched, added, changed and removed, a remove sent only after five seconds with
/// "Undo" meanwhile, every reason for a refusal the daemon's. The page's clock is the test's.
/// </summary>
public sealed class PanelPeopleTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Tab(PanelPage panel, string name) =>
        panel.Page.GetByRole(AriaRole.Tab, new PageGetByRoleOptions { Name = name, Exact = true });

    private static ILocator People(PanelPage panel) => panel.Page.Locator("#people");

    private static ILocator Rows(PanelPage panel) => panel.Page.Locator("#people li[data-person]");

    private static ILocator Row(PanelPage panel, string id) => panel.Page.Locator($"#people li[data-person=\"{id}\"]");

    private static ILocator Field(ILocator within, string label) =>
        within.GetByLabel(label, new LocatorGetByLabelOptions { Exact = true });

    private static async Task<PanelPage> OpenOnPeopleAsync(Chromium chromium, DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        await Tab(panel, "People").ClickAsync();
        return panel;
    }

    private static async Task<string> AddAsync(LoomMcp mcp, string alias, string name, string address) =>
        (await mcp.CallAsync("add_person", new { alias, name, address })).GetProperty("id").GetString()!;

    [Fact]
    public async Task The_people_tab_lists_the_users_people_by_alias_and_the_search_narrows_them()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await AddAsync(mcp, "Sara", "Sara Galli", "sara.galli@example.com");
        await AddAsync(mcp, "Ele", "Elena Rossi", "elena.rossi@example.com");
        await AddAsync(mcp, "capo", "Marco Bianchi", "m.bianchi@example.com");
        await using var panel = await OpenOnPeopleAsync(chromium, daemon);

        await Expect(Tab(panel, "People")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(People(panel)).ToBeVisibleAsync();
        await Expect(panel.Now).ToBeHiddenAsync();
        await Expect(panel.Page.Locator("#settings")).ToBeHiddenAsync();
        await Expect(Rows(panel)).ToHaveCountAsync(3);
        await Expect(Rows(panel).Nth(0)).ToContainTextAsync("capo");
        await Expect(Rows(panel).Nth(1)).ToContainTextAsync("Ele");
        await Expect(Rows(panel).Nth(1)).ToContainTextAsync("Elena Rossi");
        await Expect(Rows(panel).Nth(1)).ToContainTextAsync("elena.rossi@example.com");
        await Expect(Rows(panel).Nth(2)).ToContainTextAsync("Sara");

        await panel.Page.GetByLabel("Search people").FillAsync("ROSSI");
        await panel.Page.Clock.RunForAsync(200);

        await Expect(Rows(panel)).ToHaveCountAsync(1);
        await Expect(Rows(panel).First).ToContainTextAsync("Ele");

        await panel.Page.GetByLabel("Search people").FillAsync("");
        await panel.Page.Clock.RunForAsync(200);
        await Expect(Rows(panel)).ToHaveCountAsync(3);
    }

    [Fact]
    public async Task A_person_added_in_the_tab_is_kept_and_one_the_daemon_refuses_shows_its_reason_and_is_not_added()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await AddAsync(mcp, "Ele", "Elena Rossi", "elena.rossi@example.com");
        await using var panel = await OpenOnPeopleAsync(chromium, daemon);
        var form = panel.Page.Locator("#people-add");

        await Field(form, "Alias").FillAsync("Sara");
        await Field(form, "Name").FillAsync("Sara Galli");
        await Field(form, "Address").FillAsync("sara.galli@example.com");
        await PanelPage.Button(form, "Add").ClickAsync();

        await Expect(Rows(panel)).ToHaveCountAsync(2);
        await Expect(Rows(panel).Nth(1)).ToContainTextAsync("Sara Galli");
        await Expect(Field(form, "Alias")).ToHaveValueAsync("");
        Assert.Contains((await mcp.CallAsync("list_people")).EnumerateArray(), p => p.GetProperty("alias").GetString() == "Sara");

        await Field(form, "Alias").FillAsync("ele");
        await Field(form, "Name").FillAsync("Elena Neri");
        await Field(form, "Address").FillAsync("elena.neri@example.com");
        await PanelPage.Button(form, "Add").ClickAsync();

        await Expect(panel.Page.Locator("#people-refused")).ToHaveTextAsync("Ele is already the alias of Elena Rossi. Nothing was changed.");
        await Expect(Field(form, "Name")).ToHaveValueAsync("Elena Neri");
        await Expect(Rows(panel)).ToHaveCountAsync(2);
    }

    [Fact]
    public async Task A_person_is_changed_with_edit_and_save_and_removed_with_remove()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var ele = await AddAsync(mcp, "Ele", "Elena Rossi", "elena.rossi@example.com");
        var sara = await AddAsync(mcp, "Sara", "Sara Galli", "sara.galli@example.com");
        await using var panel = await OpenOnPeopleAsync(chromium, daemon);

        await PanelPage.Button(Row(panel, ele), "Edit").ClickAsync();
        await Field(Row(panel, ele), "Address").FillAsync("e.rossi@example.com");
        await PanelPage.Button(Row(panel, ele), "Save").ClickAsync();

        await Expect(Row(panel, ele)).ToContainTextAsync("e.rossi@example.com");
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("list_people", new { search = "Ele" }))[0].GetProperty("address").GetString() == "e.rossi@example.com",
            "the address changed in the daemon");

        // Remove leaves "Undo" on the row for five seconds, as the capture box does; only then
        // is the remove sent.
        await panel.StopClockAsync();
        await PanelPage.Button(Row(panel, sara), "Remove").ClickAsync();

        await Expect(PanelPage.Button(Row(panel, sara), "Undo")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(Row(panel, sara), "Edit")).ToHaveCountAsync(0);
        await panel.Page.Clock.RunForAsync(4_000);
        Assert.Equal(2, (await mcp.CallAsync("list_people")).GetArrayLength());

        await panel.Page.Clock.RunForAsync(1_100);

        await Expect(Row(panel, sara)).ToHaveCountAsync(0);
        await Expect(Rows(panel)).ToHaveCountAsync(1);
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("list_people")).GetArrayLength() == 1,
            "Sara removed in the daemon");
        Assert.Equal(["Ele"], (await mcp.CallAsync("list_people")).EnumerateArray().Select(p => p.GetProperty("alias").GetString()));
    }

    [Fact]
    public async Task Undo_within_five_seconds_of_remove_keeps_the_person_and_sends_nothing()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var sara = await AddAsync(mcp, "Sara", "Sara Galli", "sara.galli@example.com");
        await using var panel = await OpenOnPeopleAsync(chromium, daemon);

        await panel.StopClockAsync();
        await PanelPage.Button(Row(panel, sara), "Remove").ClickAsync();
        await panel.Page.Clock.RunForAsync(3_000);
        await PanelPage.Button(Row(panel, sara), "Undo").ClickAsync();
        await panel.Page.Clock.RunForAsync(5_100);

        await Expect(PanelPage.Button(Row(panel, sara), "Edit")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(Row(panel, sara), "Remove")).ToBeVisibleAsync();
        await Expect(Row(panel, sara)).ToContainTextAsync("Sara Galli");
        Assert.Equal(["Sara"], (await mcp.CallAsync("list_people")).EnumerateArray().Select(p => p.GetProperty("alias").GetString()));
    }
}
