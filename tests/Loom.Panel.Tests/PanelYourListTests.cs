using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The tab *Your list*, in Chromium against the daemon on a real loopback port: every step
/// waiting in the confirmed plans, in the daemon's order, one <c>article[data-step]</c> each, with the step's words, when it
/// reminds, its source line, the image's thumbnail when there is one, and "Done" and "Drop", answers like any
/// card's. The daemon's zone is UTC and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class PanelYourListTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task Each_row_shows_the_step_when_it_reminds_its_source_line_its_thumbnail_and_done_and_drop_and_drop_on_an_extracted_step_drops_it()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var monday = await Holding.WrittenDownAsync(
            daemon, mcp, new { text = "Rispondere a Luca sul layout", quick = "monday", image = new { mediaType = "image/png", data = TestImages.Base64(TestImages.Png) } });
        var milk = await Holding.WrittenDownAsync(daemon, mcp, new { text = "Comprare il latte", noReminder = true });
        var (planId, steps) = await Holding.ConfirmedAsync(
            daemon, mcp, Extracted.OnDate("Send the retention ADR", Holding.Thursday), Extracted.AfterPrevious("Book the review"));
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        await Expect(panel.Tab("list")).ToHaveAttributeAsync("aria-selected", "true");
        var rows = panel.YourList.Locator("article");
        await Expect(rows).ToHaveCountAsync(4);
        Assert.Equal([steps[0], monday, steps[1], milk], await rows.EvaluateAllAsync<string[]>("rows => rows.map(r => r.getAttribute('data-step'))"));
        (string Step, string Words, string When, string Source)[] expected =
        [
            (steps[0], "Send the retention ADR", "Thu 5 Nov, 09:00", "pasted text, Wed 4 Nov, 09:30"),
            (monday, "Rispondere a Luca sul layout", "Mon 9 Nov, 09:00", "private item, Wed 4 Nov, 09:30"),
            (steps[1], "Book the review", "after: Send the retention ADR", "pasted text, Wed 4 Nov, 09:30"),
            (milk, "Comprare il latte", "no reminder", "private item, Wed 4 Nov, 09:30"),
        ];
        foreach (var (step, words, when, source) in expected)
        {
            var row = panel.YourList.Locator($"article[data-step=\"{step}\"]");
            await Expect(row).ToContainTextAsync(words);
            await Expect(row).ToContainTextAsync(when);
            await Expect(row).ToContainTextAsync(source);
            await Expect(PanelPage.Button(row, "Done")).ToBeVisibleAsync();
            await Expect(PanelPage.Button(row, "Drop")).ToBeVisibleAsync();
            await Expect(row.Locator("img.thumbnail")).ToHaveCountAsync(step == monday ? 1 : 0);
        }

        var thumbnail = panel.YourList.Locator($"article[data-step=\"{monday}\"] a[href^=\"/tray/images/\"] img.thumbnail");
        await Expect(thumbnail).ToBeVisibleAsync();
        // The width once the image has loaded, as PanelImageTests reads it: visible comes before decoded, and the gate
        // once read 0 under load. decode() rejects an image that cannot be loaded, so a broken one still fails.
        Assert.Equal(1, await thumbnail.EvaluateAsync<int>("(img) => img.decode().then(() => img.naturalWidth)"));

        var review = panel.YourList.Locator($"article[data-step=\"{steps[1]}\"]");
        await PanelPage.Button(review, "Drop").ClickAsync();

        await Expect(review).ToHaveCountAsync(0);
        await Expect(panel.Tab("list")).ToHaveTextAsync("Your list 3");
        await Expect(panel.Answered.Locator($"article[data-card=\"{steps[1]}\"]")).ToContainTextAsync("Drop");
        var dropped = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[1];
        Assert.Equal("dropped", dropped.GetProperty("state").GetString());
    }
}
