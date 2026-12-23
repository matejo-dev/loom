using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Loom.Core;
using Loom.Scenarios.Tests;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The panel's Settings, opened from its button at the top, end to end: Chromium against the daemon on a real loopback port. Every
/// label, source and "applies" mark comes from the daemon; the page sends the values changed and shows the daemon's
/// reasons beside their fields.
/// </summary>
public sealed class SettingsTabTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private string UserFile => Path.Combine(_root.Path, "config", "loom.json");

    [Fact]
    public async Task Settings_open_from_the_button_at_the_top_with_each_setting_where_it_comes_from_and_when_it_applies_and_a_tab_or_the_button_closes_them()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserFile)!);
        await File.WriteAllTextAsync(UserFile, """{ "PollIntervalMinutes": 10 }""", TestContext.Current.CancellationToken);
        using var daemon = LoopbackDaemon.Start(_root.Path, environment: new Dictionary<string, string?> { ["Sources:Ado:Organization"] = "example-org" });
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        // The page opens on Now when nothing is waiting. Settings is a button at the top, beside "Sign out", and no tab.
        var now = panel.Tab("now");
        var meetings = panel.Tab("meetings");
        var settings = panel.SettingsButton;
        await Expect(now).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(panel.Page.Locator("#settings")).ToBeHiddenAsync();
        await Expect(panel.Page.Locator("header").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Settings", Exact = true })).ToBeVisibleAsync();
        await Expect(panel.Page.GetByRole(AriaRole.Tab, new PageGetByRoleOptions { Name = "Settings" })).ToHaveCountAsync(0);
        await Expect(settings).ToHaveAttributeAsync("aria-expanded", "false");

        await settings.ClickAsync();

        await Expect(settings).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(now).ToHaveAttributeAsync("aria-selected", "false");
        await Expect(panel.Now).ToBeHiddenAsync();
        await Expect(panel.Waiting).ToBeHiddenAsync();
        var page = panel.Page.Locator("#settings");
        await Expect(page).ToBeVisibleAsync();
        await Expect(panel.Page.GetByLabel("Start of day", new PageGetByLabelOptions { Exact = true })).ToHaveValueAsync("09:00");
        await Expect(panel.Page.GetByLabel("Digest times", new PageGetByLabelOptions { Exact = true })).ToHaveValueAsync("09:00, 14:00");

        var poll = Field(panel, "PollIntervalMinutes");
        await Expect(poll.Locator("input")).ToHaveValueAsync("10");
        await Expect(poll).ToContainTextAsync("Saved in loom's store");
        await Expect(poll).ToContainTextAsync("Applies when loom restarts");

        // Set by the environment: shown, not editable there.
        var ado = Field(panel, "Sources:Ado:Organization");
        await Expect(ado.Locator("input")).ToHaveValueAsync("example-org");
        await Expect(ado.Locator("input")).ToBeDisabledAsync();
        await Expect(ado).ToContainTextAsync("environment");

        // The provider among the measured ones, the chosen one's pinned model and measurement beside it.
        var provider = panel.Page.GetByLabel("Extraction provider", new PageGetByLabelOptions { Exact = true });
        await Expect(provider).ToHaveValueAsync("Foundry");
        await Expect(Field(panel, "Extraction:Provider")).ToContainTextAsync("gpt-6.1-terra");
        await provider.SelectOptionAsync("Cursor");
        await Expect(Field(panel, "Extraction:Provider")).ToContainTextAsync("grok-4.7-high");

        // The button again goes back to the tab that was selected: Now.
        await settings.ClickAsync();

        await Expect(settings).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(page).ToBeHiddenAsync();
        await Expect(now).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(panel.Now).ToBeVisibleAsync();

        // Opened from Meetings, the button goes back to Meetings.
        await meetings.ClickAsync();
        await settings.ClickAsync();
        await Expect(page).ToBeVisibleAsync();
        await Expect(panel.Page.Locator("#meetings")).ToBeHiddenAsync();

        await settings.ClickAsync();

        await Expect(meetings).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(panel.Page.Locator("#meetings")).ToBeVisibleAsync();
        await Expect(page).ToBeHiddenAsync();

        // A tab closes Settings too, and shows its own panel.
        await settings.ClickAsync();
        await now.ClickAsync();

        await Expect(settings).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(page).ToBeHiddenAsync();
        await Expect(now).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(panel.Now).ToBeVisibleAsync();
    }

    [Theory]
    [InlineData("#open-settings", "#settings")]
    [InlineData("#tab-waiting", "#waiting")]
    public async Task What_the_user_opens_as_soon_as_the_page_shows_stays_open_while_the_page_still_reads_the_version(string opener, string opened)
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        var held = new TaskCompletionSource();
        await panel.Page.RouteAsync("**/tray/about", async route =>
        {
            await held.Task;
            await route.ContinueAsync();
        });
        await panel.SignInAsync(daemon.Token);

        await panel.Page.Locator(opener).ClickAsync();
        held.SetResult();
        await panel.ReadAsync();

        await Expect(panel.Page.Locator(opened)).ToBeVisibleAsync();
        await Expect(panel.Now).ToBeHiddenAsync();
    }

    [Fact]
    public async Task A_bad_value_is_refused_with_its_reason_beside_its_field_and_nothing_is_written()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.SettingsButton.ClickAsync();
        var copy = await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken);

        await panel.Page.GetByLabel("Start of day", new PageGetByLabelOptions { Exact = true }).FillAsync("9am");
        await panel.Page.GetByLabel("Poll interval (minutes)", new PageGetByLabelOptions { Exact = true }).FillAsync("20");
        await PanelPage.Button(panel.Page.Locator("#settings"), "Save").ClickAsync();

        var start = Field(panel, "StartOfDay");
        await Expect(start.Locator(".refused")).ToContainTextAsync("9am");
        await Expect(start.Locator(".refused")).ToContainTextAsync("HH:mm");
        await Expect(Field(panel, "PollIntervalMinutes").Locator(".refused")).ToHaveCountAsync(0);
        await Expect(panel.Page.GetByLabel("Start of day", new PageGetByLabelOptions { Exact = true })).ToHaveValueAsync("9am");
        await Expect(PanelPage.Button(panel.Page.Locator("#settings"), "Restart loom")).ToBeHiddenAsync();
        Assert.Equal(copy, await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_setting_saved_says_it_is_in_loom_s_store_and_reset_to_default_deletes_it_so_that_the_default_shows_again()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.SettingsButton.ClickAsync();
        var settings = panel.Page.Locator("#settings");
        var noDate = Field(panel, "QuickAdd:NoDate");
        await Expect(PanelPage.Button(noDate, "Reset to default")).ToBeHiddenAsync();

        await panel.Page.GetByLabel("A line with no date", new PageGetByLabelOptions { Exact = true }).SelectOptionAsync("list");
        await PanelPage.Button(settings, "Save").ClickAsync();

        await Expect(settings.GetByRole(AriaRole.Status)).ToContainTextAsync("Saved");
        await Expect(noDate.Locator("select")).ToHaveValueAsync("list");
        var reset = PanelPage.Button(noDate, "Reset to default");
        await Expect(reset).ToBeVisibleAsync();

        await reset.ClickAsync();

        await Expect(settings.GetByRole(AriaRole.Status)).ToContainTextAsync("Reset to default");
        await Expect(noDate.Locator("select")).ToHaveValueAsync("digest");
        await Expect(reset).ToBeHiddenAsync();
        await Expect(PanelPage.Button(settings, "Restart loom")).ToBeHiddenAsync();
    }

    [Fact]
    public async Task A_hand_edit_to_loom_json_is_said_not_to_be_used_while_the_store_is_the_source()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.SettingsButton.ClickAsync();
        var handEdits = panel.Page.Locator("#settings-hand-edits");
        await Expect(handEdits).ToBeHiddenAsync();
        await Expect(panel.Page.Locator("#settings-source")).ToBeHiddenAsync();
        await Expect(panel.Page.GetByLabel("Start of day", new PageGetByLabelOptions { Exact = true })).ToHaveValueAsync("09:00");

        var file = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!.AsObject();
        file["StartOfDay"] = "10:00";
        await File.WriteAllTextAsync(UserFile, file.ToJsonString(), TestContext.Current.CancellationToken);
        await panel.Tab("now").ClickAsync();
        await panel.SettingsButton.ClickAsync();

        await Expect(handEdits).ToBeVisibleAsync();
        await Expect(handEdits).ToContainTextAsync("Hand edits to loom.json are not used: the store is the source");
        await Expect(handEdits).ToContainTextAsync("StartOfDay");
        await Expect(panel.Page.GetByLabel("Start of day", new PageGetByLabelOptions { Exact = true })).ToHaveValueAsync("09:00");
    }

    [Fact]
    public async Task On_the_fallback_the_tab_heads_with_settings_from_the_file_and_why_and_each_value_says_loom_json()
    {
        Directory.CreateDirectory(Path.Combine(_root.Path, "data"));
        var stored = SqliteStore.Open(Path.Combine(_root.Path, "data", "loom.db")).Settings(new OwnerId("dario"));
        stored.ImportOnce(new Dictionary<string, string>(), UserFile, DateTimeOffset.UnixEpoch);
        stored.Save(new Dictionary<string, string?> { ["StartOfDay"] = "\"9am\"" }, DateTimeOffset.UnixEpoch);
        Directory.CreateDirectory(Path.GetDirectoryName(UserFile)!);
        await File.WriteAllTextAsync(UserFile, """{ "StartOfDay": "10:00" }""", TestContext.Current.CancellationToken);
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);

        await panel.SettingsButton.ClickAsync();

        var source = panel.Page.Locator("#settings-source");
        await Expect(source).ToBeVisibleAsync();
        await Expect(source).ToContainTextAsync("Settings from the file:");
        await Expect(source).ToContainTextAsync("9am");
        await Expect(panel.Page.GetByLabel("Start of day", new PageGetByLabelOptions { Exact = true })).ToHaveValueAsync("10:00");
        await Expect(Field(panel, "StartOfDay")).ToContainTextAsync("Set in loom.json");
    }

    [Fact]
    public async Task A_value_saved_asks_for_a_restart_and_once_loom_answers_again_the_page_shows_it_in_use()
    {
        var port = FreePort();
        using var first = LoopbackDaemon.Start(_root.Path, port: port);
        await using var panel = await PanelPage.OpenAsync(chromium, first);
        await panel.SignInAsync(first.Token);
        await panel.SettingsButton.ClickAsync();
        var settings = panel.Page.Locator("#settings");
        var poll = Field(panel, "PollIntervalMinutes");

        await panel.Page.GetByLabel("Poll interval (minutes)", new PageGetByLabelOptions { Exact = true }).FillAsync("20");
        await PanelPage.Button(settings, "Save").ClickAsync();

        await Expect(settings.GetByRole(AriaRole.Status)).ToContainTextAsync("Saved");
        await Expect(poll).ToContainTextAsync("20");
        await Expect(poll).ToContainTextAsync("15");
        var restart = PanelPage.Button(settings, "Restart loom");
        await Expect(restart).ToBeVisibleAsync();
        Assert.Equal(20, JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!["PollIntervalMinutes"]!.GetValue<int>());

        var lifetime = first.Services.GetRequiredService<IHostApplicationLifetime>();
        await restart.ClickAsync();

        await Expect(settings.GetByRole(AriaRole.Status)).ToContainTextAsync("Restarting loom");
        await Eventually.HoldsAsync(() => Task.FromResult(lifetime.ApplicationStopped.IsCancellationRequested), "the daemon stopped");
        first.Dispose();

        // What the tray (or systemd) does: the daemon starts again on the same folders and port.
        using var second = LoopbackDaemon.Start(_root.Path, port: port);
        await panel.Page.Clock.FastForwardAsync("00:03");

        await Expect(settings.GetByRole(AriaRole.Status)).ToContainTextAsync("loom restarted");
        await Expect(poll.Locator("input")).ToHaveValueAsync("20");
        await Expect(poll).Not.ToContainTextAsync("15");
        await Expect(restart).ToBeHiddenAsync();
    }

    private static ILocator Field(PanelPage panel, string key) => panel.Page.Locator($"#settings [data-key=\"{key}\"]");

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
