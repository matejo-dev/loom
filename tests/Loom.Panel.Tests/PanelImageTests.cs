using System.Net.Http.Headers;
using System.Net.Http.Json;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// An image pasted into the panel's box, in Chromium against the daemon on
/// a real loopback port: Ctrl+V of an image in the line shows it as a thumbnail beside the reading
/// (<c>#capture-image img</c>) with an X ("Remove the image") that takes it away before saving; a second paste replaces the
/// first; Enter saves the line with it. On a card, in Now, in Your list and among the answered, the step's image is a
/// thumbnail (<c>img.thumbnail</c>) in a link to <c>/tray/images/{id}</c> that opens the full image in a new tab, read with the
/// panel's cookie. The daemon's zone is UTC and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class PanelImageTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Box(PanelPage panel) => panel.Page.GetByLabel("Write something down");

    private static ILocator Pasted(PanelPage panel) => panel.Page.Locator("#capture-image img");

    private static ILocator Saved(PanelPage panel) => panel.Page.Locator("#capture-saved");

    private static async Task TypeAsync(PanelPage panel, string line)
    {
        await Box(panel).FillAsync(line);
        await panel.Page.Clock.RunForAsync(200);
    }

    // What Ctrl+V of an image does to the box: a paste event whose clipboard holds one image file.
    private static async Task PasteAsync(PanelPage panel, byte[] bytes, string type) =>
        await Box(panel).EvaluateAsync(
            """
            (input, [data, type]) => {
              const bytes = Uint8Array.from(atob(data), (c) => c.charCodeAt(0));
              const clipboard = new DataTransfer();
              clipboard.items.add(new File([bytes], 'image', { type }));
              input.dispatchEvent(new ClipboardEvent('paste', { clipboardData: clipboard, bubbles: true, cancelable: true }));
            }
            """,
            new object[] { TestImages.Base64(bytes), type });

    // The image's width once it has loaded: a thumbnail is visible to Playwright before then, by its border. decode()
    // rejects an image that cannot be loaded, so a broken one still fails the test.
    private static Task<int> NaturalWidthAsync(ILocator image) =>
        image.EvaluateAsync<int>("(img) => img.decode().then(() => img.naturalWidth)");

    [Fact]
    public async Task A_pasted_image_is_a_thumbnail_beside_the_reading_and_enter_saves_it_with_the_line()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await TypeAsync(panel, "Rispondere a Luca sul layout");

        await PasteAsync(panel, TestImages.Png, "image/png");

        await Expect(Pasted(panel)).ToHaveCountAsync(1);
        await Expect(Pasted(panel)).ToBeVisibleAsync();
        Assert.Equal(1, await NaturalWidthAsync(Pasted(panel)));
        await Expect(PanelPage.Button(panel.Page.Locator("#capture"), "Remove the image")).ToBeVisibleAsync();
        await Expect(Box(panel)).ToHaveValueAsync("Rispondere a Luca sul layout");

        await Box(panel).PressAsync("Enter");

        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved");
        await Expect(Pasted(panel)).ToHaveCountAsync(0);
        var image = Assert.Single((await PlanDetailAsync(mcp)).GetProperty("images").EnumerateArray());
        Assert.Equal(("png", TestImages.Png.Length), (image.GetProperty("mediaType").GetString(), image.GetProperty("size").GetInt32()));
    }

    [Fact]
    public async Task The_x_takes_the_pasted_image_away_and_the_line_is_saved_without_it()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await TypeAsync(panel, "Rispondere a Luca sul layout");
        await PasteAsync(panel, TestImages.Png, "image/png");
        await Expect(Pasted(panel)).ToHaveCountAsync(1);

        await PanelPage.Button(panel.Page.Locator("#capture"), "Remove the image").ClickAsync();

        await Expect(Pasted(panel)).ToHaveCountAsync(0);
        await Expect(Box(panel)).ToHaveValueAsync("Rispondere a Luca sul layout");
        await Box(panel).PressAsync("Enter");
        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved");
        Assert.Empty((await PlanDetailAsync(mcp)).GetProperty("images").EnumerateArray());
    }

    [Fact]
    public async Task A_second_paste_replaces_the_first_image()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await TypeAsync(panel, "Rispondere a Luca sul layout");
        await PasteAsync(panel, TestImages.Png, "image/png");
        await Expect(Pasted(panel)).ToHaveCountAsync(1);

        await PasteAsync(panel, TestImages.Jpeg, "image/jpeg");
        await Box(panel).PressAsync("Enter");

        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved");
        var image = Assert.Single((await PlanDetailAsync(mcp)).GetProperty("images").EnumerateArray());
        Assert.Equal(("jpeg", TestImages.Jpeg.Length), (image.GetProperty("mediaType").GetString(), image.GetProperty("size").GetInt32()));
    }

    [Fact]
    public async Task The_thumbnail_on_a_card_of_your_list_opens_the_full_image_in_a_new_tab_read_with_the_panels_cookie()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var imageId = await CaptureAsync(daemon, mcp, "Rispondere a Luca sul layout", noReminder: true);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        var card = panel.Page.Locator("#list article");
        await Expect(card).ToHaveCountAsync(1);
        var thumbnail = card.Locator("img.thumbnail");

        await Expect(thumbnail).ToBeVisibleAsync();
        Assert.Equal(1, await NaturalWidthAsync(thumbnail));
        var link = card.Locator($"a[href=\"/tray/images/{imageId}\"]");
        await Expect(link).ToHaveAttributeAsync("target", "_blank");

        var tab = await panel.Page.RunAndWaitForPopupAsync(() => thumbnail.ClickAsync());
        await tab.WaitForLoadStateAsync();

        Assert.EndsWith($"/tray/images/{imageId}", tab.Url, StringComparison.Ordinal);
        Assert.Equal(1, await tab.Locator("img").EvaluateAsync<int>("(img) => img.naturalWidth"));
    }

    [Fact]
    public async Task The_thumbnail_is_on_the_steps_card_in_now_and_on_its_answered_card()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var imageId = await CaptureAsync(daemon, mcp, "Call Luca tomorrow at 10", noReminder: false);
        await Polls.AtAsync(daemon, mcp, new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        var card = panel.Now.Locator("article[data-decision]");
        await Expect(card).ToHaveCountAsync(1);
        await Expect(card.Locator($"a[href=\"/tray/images/{imageId}\"] img.thumbnail")).ToBeVisibleAsync();

        await PanelPage.Button(card, "Done").ClickAsync();

        var answered = panel.Page.Locator("#answered article");
        await Expect(answered).ToHaveCountAsync(1);
        // The answer is in the tab Answered only.
        await panel.Tab("answered").ClickAsync();
        await Expect(answered.Locator($"a[href=\"/tray/images/{imageId}\"] img.thumbnail")).ToBeVisibleAsync();
    }

    // A line with the PNG, written down through the tray API as the box sends it; returns the image's id.
    private static async Task<string> CaptureAsync(DaemonFactory daemon, LoomMcp mcp, string text, bool noReminder)
    {
        await Polls.StartedAsync(mcp);
        using var http = daemon.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var response = await http.PostAsync(
            new Uri("/tray/capture", UriKind.Relative),
            JsonContent.Create(new { text, noReminder, image = new { mediaType = "image/png", data = TestImages.Base64(TestImages.Png) } }),
            TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var planId = (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("plan").GetProperty("id").GetString();
        var images = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("images");
        return Assert.Single(images.EnumerateArray()).GetProperty("id").GetString()!;
    }

    // The detail of the one plan the daemon holds.
    private static async Task<System.Text.Json.JsonElement> PlanDetailAsync(LoomMcp mcp)
    {
        var planId = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString();
        return await mcp.CallAsync("get_plan", new { planId });
    }
}
