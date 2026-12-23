using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// Writing something down from the panel, in Chromium against the daemon on a real loopback
/// port: the box at the top of the page, <c>n</c> to reach it, the reading under the line as the user types (read again
/// 150 ms after the last key), the quick times as buttons, Enter to save, Esc to clear, "✓ Saved" with "Undo" for five
/// seconds, and the section "Your list". The page's clock is the test's; the daemon's zone is UTC and it is Wednesday 4
/// November 2026, 09:30.
/// </summary>
public sealed class PanelCaptureTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Box(PanelPage panel) => panel.Page.GetByLabel("Write something down");

    private static ILocator Reading(PanelPage panel) => panel.Page.Locator("#capture-reading");

    private static ILocator Saved(PanelPage panel) => panel.Page.Locator("#capture-saved");

    private static ILocator YourList(PanelPage panel) => panel.Page.Locator("#list");

    // Types the line and lets the page's clock pass the pause after the last key.
    private static async Task TypeAsync(PanelPage panel, string line)
    {
        await Box(panel).FillAsync(line);
        await panel.Page.Clock.RunForAsync(200);
    }

    [Fact]
    public async Task The_box_at_the_top_is_reached_with_n_reads_the_line_while_typing_and_enter_saves_it_with_saved_and_undo_for_five_seconds()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        await panel.Page.Locator("body").ClickAsync();
        await panel.Page.Keyboard.PressAsync("n");
        await Expect(Box(panel)).ToBeFocusedAsync();
        await Expect(Box(panel)).ToHaveValueAsync("");
        Assert.True(
            await panel.Page.EvaluateAsync<bool>(
                "() => document.querySelector('#capture').compareDocumentPosition(document.querySelector('#now')) & Node.DOCUMENT_POSITION_FOLLOWING"),
            "the box is above Now");

        await TypeAsync(panel, "Call Luca tomorrow at 10");
        await Expect(Reading(panel)).ToHaveTextAsync("reminds you Thu 5 Nov, 10:00");
        await Expect(PanelPage.Button(panel.Page.Locator("#capture"), "This afternoon")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(panel.Page.Locator("#capture"), "In a week")).ToBeVisibleAsync();

        await panel.StopClockAsync();
        await Box(panel).PressAsync("Enter");

        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved: reminds you Thu 5 Nov, 10:00");
        await Expect(PanelPage.Button(Saved(panel), "Undo")).ToBeVisibleAsync();
        await Expect(Box(panel)).ToHaveValueAsync("");
        var plan = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
        Assert.Equal("Call Luca tomorrow at 10", plan.GetProperty("steps")[0].GetProperty("description").GetString());

        await panel.Page.Clock.RunForAsync(5_100);

        await Expect(Saved(panel)).ToBeHiddenAsync();
        Assert.Equal("pending", (await mcp.CallAsync("list_plans"))[0].GetProperty("steps")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task Undo_within_five_seconds_drops_the_step_just_saved()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await TypeAsync(panel, "Comprare il latte");
        await panel.StopClockAsync();
        await Box(panel).PressAsync("Enter");
        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved");

        await PanelPage.Button(Saved(panel), "Undo").ClickAsync();

        await Expect(Saved(panel)).ToBeHiddenAsync();
        var planId = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString()!;
        await Eventually.HoldsAsync(async () => await Holding.StepStateAsync(mcp, planId) == "dropped", "the step was dropped");
    }

    [Fact]
    public async Task The_boxs_undo_is_not_an_answer_and_leaves_answered_empty()
    {
        // The capture box's "Undo" is not an answer.
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await TypeAsync(panel, "Comprare il latte");
        await panel.StopClockAsync();
        await Box(panel).PressAsync("Enter");
        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved");

        await PanelPage.Button(Saved(panel), "Undo").ClickAsync();

        var planId = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString()!;
        await Eventually.HoldsAsync(async () => await Holding.StepStateAsync(mcp, planId) == "dropped", "the step was dropped");
        await panel.ReadAgainAsync();
        await Expect(panel.Page.Locator("#answered article")).ToHaveCountAsync(0);
        Assert.Empty((await mcp.CallAsync("list_answers")).EnumerateArray());
    }

    [Fact]
    public async Task A_quick_time_picked_is_read_under_the_line_and_saved_with_it()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await TypeAsync(panel, "Comprare il latte");
        await Expect(Reading(panel)).ToHaveTextAsync("no date: in the next digest");

        await PanelPage.Button(panel.Page.Locator("#capture"), "Tomorrow").ClickAsync();
        await Expect(Reading(panel)).ToHaveTextAsync("reminds you Thu 5 Nov, 09:00");
        await Box(panel).PressAsync("Enter");

        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved: reminds you Thu 5 Nov, 09:00");
        var trigger = Assert.Single((await mcp.CallAsync("list_plans"))[0].GetProperty("steps")[0].GetProperty("triggers").EnumerateArray());
        Assert.Equal(Holding.ThursdayNine, trigger.GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public async Task Esc_clears_the_line_and_its_reading_and_saves_nothing()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await TypeAsync(panel, "Call Luca tomorrow at 10");
        await Expect(Reading(panel)).ToHaveTextAsync("reminds you Thu 5 Nov, 10:00");

        await Box(panel).PressAsync("Escape");

        await Expect(Box(panel)).ToHaveValueAsync("");
        await Expect(Reading(panel)).ToHaveTextAsync("");
        Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());
    }

    [Fact]
    public async Task Asked_for_a_date_enter_saves_nothing_until_no_reminder_then_the_line_is_on_your_list_and_done_there()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path, new Dictionary<string, string?> { ["QuickAdd:NoDate"] = "ask" });
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await TypeAsync(panel, "Comprare il latte");
        await Expect(Reading(panel)).ToHaveTextAsync("no date: pick a time or No reminder");

        await Box(panel).PressAsync("Enter");
        await panel.Page.Clock.RunForAsync(200);
        Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());
        await Expect(Box(panel)).ToHaveValueAsync("Comprare il latte");

        await PanelPage.Button(panel.Page.Locator("#capture"), "No reminder").ClickAsync();
        await Expect(Reading(panel)).ToHaveTextAsync("no date: on your list");
        await Box(panel).PressAsync("Enter");
        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved: no date: on your list");

        var item = YourList(panel).Locator("article");
        await Expect(item).ToHaveCountAsync(1);
        await Expect(item).ToContainTextAsync("Comprare il latte");
        // The page opened on Now, empty then, and a read never changes the tab.
        await panel.Tab("list").ClickAsync();
        await PanelPage.Button(item, "Done").ClickAsync();

        // Sent at once, like every card.
        await Expect(item).ToHaveCountAsync(0);
        var planId = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString()!;
        Assert.Equal("done", await Holding.StepStateAsync(mcp, planId));
    }

    [Fact]
    public async Task Enter_pressed_again_while_the_save_is_on_its_way_sends_nothing_more()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var held = new TaskCompletionSource();
        var sent = 0;
        await panel.Page.RouteAsync("**/tray/capture", async route =>
        {
            Interlocked.Increment(ref sent);
            await held.Task;
            await route.ContinueAsync();
        });
        await TypeAsync(panel, "Call Luca tomorrow at 10");

        await Box(panel).PressAsync("Enter");
        await Box(panel).PressAsync("Enter");
        await panel.Page.Clock.RunForAsync(200);
        held.SetResult();

        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved: reminds you Thu 5 Nov, 10:00");
        Assert.Equal(1, Volatile.Read(ref sent));
        Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
    }
    // The box empties when the answer comes: what was typed meanwhile would go with it.
    [Fact]
    public async Task The_box_takes_nothing_while_a_save_is_on_its_way_and_is_open_again_once_it_is_saved_or_refused()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var held = new TaskCompletionSource();
        await panel.Page.RouteAsync("**/tray/capture", async route =>
        {
            await held.Task;
            await route.ContinueAsync();
        });
        await TypeAsync(panel, "Call Luca tomorrow at 10");

        await Box(panel).PressAsync("Enter");
        await panel.Page.Keyboard.TypeAsync("Send the quote");

        await Expect(Box(panel)).Not.ToBeEditableAsync();
        await Expect(Box(panel)).ToHaveValueAsync("Call Luca tomorrow at 10");
        held.SetResult();
        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved: reminds you Thu 5 Nov, 10:00");
        await Expect(Box(panel)).ToHaveValueAsync("");
        await Expect(Box(panel)).ToBeEditableAsync();

        await panel.Page.UnrouteAsync("**/tray/capture");
        await panel.Page.RouteAsync("**/tray/capture", route => route.AbortAsync());
        await TypeAsync(panel, "Send the quote tomorrow at 10");
        await Box(panel).PressAsync("Enter");
        await Expect(panel.Page.Locator("#capture-refused")).ToContainTextAsync("loom does not answer");
        await Expect(Box(panel)).ToBeEditableAsync();
        await Expect(Box(panel)).ToHaveValueAsync("Send the quote tomorrow at 10");
    }
}
