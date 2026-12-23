using System.Text.Json;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The tab *Suggestions*, in Chromium against the daemon on a real loopback
/// port: after *Your list*, its count the open suggestions it shows; one <c>article[data-suggestion]</c> per suggestion with its
/// text, its source line and three answers. "Remind me" opens the box with the text and the cursor at its end; "Write it down"
/// opens it with the text and no reminder; the box saves with the suggestion, which leaves the tab. "Ignore" takes the card
/// away at once; the box's "Undo" brings it back. A suggestion counts as shown only once its card was on the selected tab of a
/// visible page, never for the count read with the page. Under the cards, each hidden type:
/// "Hidden: &lt;label&gt;, &lt;n&gt; ignored" with "Show again". The daemon's
/// zone is UTC and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class PanelSuggestionsTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Tab(PanelPage panel) => panel.Page.Locator("#suggestions");

    private static ILocator Card(PanelPage panel, string id) => Tab(panel).Locator($"article[data-suggestion=\"{id}\"]");

    private static ILocator Box(PanelPage panel) => panel.Page.GetByLabel("Write something down");

    // Pastes one text the extraction reads as the suggestions given; answers their ids in that order.
    private static async Task<List<string>> SuggestedAsync(DaemonFactory daemon, LoomMcp mcp, params string[] texts)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.With(suggestions: texts));
        await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") });
        var open = (await mcp.CallAsync("list_suggestions", new { state = "open" })).GetProperty("suggestions").EnumerateArray().ToList();
        return [.. texts.Select(text => open.First(s => s.GetProperty("text").GetString() == text).GetProperty("id").GetString()!)];
    }

    private static async Task<PanelPage> OpenOnSuggestionsAsync(Chromium chromium, DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        await panel.Tab("suggestions").ClickAsync();
        return panel;
    }

    private static async Task<int> ShownAsync(LoomMcp mcp) =>
        (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days").GetProperty("suggestionsShown").GetInt32();

    private static async Task<JsonElement> ActedAsync(LoomMcp mcp) =>
        Assert.Single((await mcp.CallAsync("list_suggestions", new { state = "acted" })).GetProperty("suggestions").EnumerateArray());

    [Fact]
    public async Task The_tab_after_your_list_counts_the_suggestions_it_shows_each_with_its_text_source_line_and_three_answers()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger");
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        await Expect(panel.Page.GetByRole(AriaRole.Tab)).ToHaveTextAsync(["Now", "Your list", "Suggestions 2", "Waiting", "Deferred", "Answered", "People", "Meetings"]);
        await panel.ReadAgainAsync();
        Assert.Equal(0, await ShownAsync(mcp));

        await panel.Tab("suggestions").ClickAsync();

        var cards = Tab(panel).Locator("article[data-suggestion]");
        await Expect(cards).ToHaveCountAsync(2);
        Assert.Equal([ids[1], ids[0]], await cards.EvaluateAllAsync<string[]>("cards => cards.map(c => c.getAttribute('data-suggestion'))"));
        var card = Card(panel, ids[0]);
        await Expect(card).ToContainTextAsync("A retention dashboard");
        await Expect(card).ToContainTextAsync("pasted text, Wed 4 Nov, 09:30");
        foreach (var answer in new[] { "Remind me", "Write it down", "Ignore" })
        {
            await Expect(PanelPage.Button(card, answer)).ToBeVisibleAsync();
        }

        await Eventually.HoldsAsync(async () => await ShownAsync(mcp) == 2, "each card shown was logged");
        await panel.ReadAgainAsync();
        await panel.Tab("now").ClickAsync();
        await panel.Tab("suggestions").ClickAsync();
        await Expect(Tab(panel).Locator("article[data-suggestion]")).ToHaveCountAsync(2);
        Assert.Equal(2, await ShownAsync(mcp));
    }

    // The box's "Undo" puts the suggestion back.
    [Fact]
    public async Task Undo_after_the_box_saved_a_suggestion_brings_its_card_back()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard");
        await using var panel = await OpenOnSuggestionsAsync(chromium, daemon);
        await PanelPage.Button(Card(panel, ids[0]), "Write it down").ClickAsync();
        await Expect(Box(panel)).ToHaveValueAsync("A retention dashboard");
        await panel.StopClockAsync();
        await Box(panel).PressAsync("Enter");
        await Expect(Card(panel, ids[0])).ToHaveCountAsync(0);

        await PanelPage.Button(panel.Page.Locator("#capture-saved"), "Undo").ClickAsync();

        await Expect(Card(panel, ids[0])).ToBeVisibleAsync();
        await Expect(panel.Tab("suggestions")).ToHaveTextAsync("Suggestions 1");
        Assert.Empty((await mcp.CallAsync("list_suggestions", new { state = "acted" })).GetProperty("suggestions").EnumerateArray());
    }

    [Fact]
    public async Task Ignore_takes_the_card_away_at_once_and_the_count_goes_down()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger");
        await using var panel = await OpenOnSuggestionsAsync(chromium, daemon);

        await PanelPage.Button(Card(panel, ids[0]), "Ignore").ClickAsync();

        await Expect(Card(panel, ids[0])).ToHaveCountAsync(0);
        await Expect(panel.Tab("suggestions")).ToHaveTextAsync("Suggestions 1");
        var ignored = Assert.Single((await mcp.CallAsync("list_suggestions", new { state = "ignored" })).GetProperty("suggestions").EnumerateArray());
        Assert.Equal(ids[0], ignored.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Remind_me_opens_the_box_with_the_text_and_the_cursor_at_its_end_and_the_box_saves_it_as_acted_on()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger");
        await using var panel = await OpenOnSuggestionsAsync(chromium, daemon);

        await PanelPage.Button(Card(panel, ids[0]), "Remind me").ClickAsync();

        await Expect(Box(panel)).ToHaveValueAsync("A retention dashboard");
        await Expect(Box(panel)).ToBeFocusedAsync();
        Assert.Equal("A retention dashboard".Length, await Box(panel).EvaluateAsync<int>("box => box.selectionStart"));
        Assert.Equal("A retention dashboard".Length, await Box(panel).EvaluateAsync<int>("box => box.selectionEnd"));

        await panel.Page.Keyboard.TypeAsync(" tomorrow at 10");
        await panel.Page.Clock.RunForAsync(200);
        await Expect(panel.Page.Locator("#capture-reading")).ToHaveTextAsync("reminds you Thu 5 Nov, 10:00");
        await Box(panel).PressAsync("Enter");

        await Expect(panel.Page.Locator("#capture-saved")).ToContainTextAsync("✓ Saved");
        await Expect(Card(panel, ids[0])).ToHaveCountAsync(0);
        await Expect(panel.Tab("suggestions")).ToHaveTextAsync("Suggestions 1");
        var plan = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
        Assert.Equal("A retention dashboard tomorrow at 10", plan.GetProperty("steps")[0].GetProperty("description").GetString());
        var acted = await ActedAsync(mcp);
        Assert.Equal((ids[0], plan.GetProperty("id").GetString()), (acted.GetProperty("id").GetString(), acted.GetProperty("plan").GetString()));
    }

    [Fact]
    public async Task Write_it_down_opens_the_box_with_the_text_and_no_reminder_and_the_box_saves_it_on_your_list()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard");
        await using var panel = await OpenOnSuggestionsAsync(chromium, daemon);

        await PanelPage.Button(Card(panel, ids[0]), "Write it down").ClickAsync();

        await Expect(Box(panel)).ToHaveValueAsync("A retention dashboard");
        await Expect(Box(panel)).ToBeFocusedAsync();
        // "No reminder" is a button of the box only under the setting that asks for a time; with the
        // default, the reading says where the line goes.
        await Expect(panel.Page.Locator("#capture-reading")).ToHaveTextAsync("no date: on your list");

        await Box(panel).PressAsync("Enter");

        await Expect(panel.Page.Locator("#capture-saved")).ToContainTextAsync("✓ Saved");
        await Expect(Card(panel, ids[0])).ToHaveCountAsync(0);
        await Expect(panel.Tab("suggestions")).ToHaveTextAsync("Suggestions");
        await Expect(panel.Tab("list")).ToHaveTextAsync("Your list 1");
        await Expect(panel.YourList).ToContainTextAsync("no reminder");
        Assert.Equal(ids[0], (await ActedAsync(mcp)).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_line_emptied_with_esc_is_no_longer_the_suggestions_and_the_next_line_saved_leaves_it_open()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard");
        await using var panel = await OpenOnSuggestionsAsync(chromium, daemon);
        await PanelPage.Button(Card(panel, ids[0]), "Remind me").ClickAsync();
        await Expect(Box(panel)).ToHaveValueAsync("A retention dashboard");

        await Box(panel).PressAsync("Escape");
        await Box(panel).FillAsync("Comprare il latte");
        await panel.Page.Clock.RunForAsync(200);
        await Box(panel).PressAsync("Enter");

        await Expect(panel.Page.Locator("#capture-saved")).ToContainTextAsync("✓ Saved");
        await Expect(Card(panel, ids[0])).ToBeVisibleAsync();
        Assert.Empty((await mcp.CallAsync("list_suggestions", new { state = "acted" })).GetProperty("suggestions").EnumerateArray());
    }

    [Fact]
    public async Task A_hidden_type_is_named_under_the_cards_with_how_many_were_ignored_and_show_again_brings_its_cards_back()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path, settings: new Dictionary<string, string?> { ["Suggestions:HideAfterIgnored"] = "2" });
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger", "A runbook for the export");
        await using var panel = await OpenOnSuggestionsAsync(chromium, daemon);
        await Expect(Tab(panel).Locator("article[data-suggestion]")).ToHaveCountAsync(3);

        await PanelPage.Button(Card(panel, ids[0]), "Ignore").ClickAsync();
        await Expect(Card(panel, ids[0])).ToHaveCountAsync(0);
        await PanelPage.Button(Card(panel, ids[1]), "Ignore").ClickAsync();

        await Expect(Tab(panel).Locator("article[data-suggestion]")).ToHaveCountAsync(0);
        await Expect(panel.Tab("suggestions")).ToHaveTextAsync("Suggestions");
        var hidden = Tab(panel).Locator("#suggestions-hidden");
        await Expect(hidden).ToContainTextAsync("Hidden: Pasted text · note, 2 ignored");

        await PanelPage.Button(hidden, "Show again").ClickAsync();

        await Expect(Card(panel, ids[2])).ToBeVisibleAsync();
        await Expect(panel.Tab("suggestions")).ToHaveTextAsync("Suggestions 1");
        await Expect(hidden).ToBeHiddenAsync();
    }
}
