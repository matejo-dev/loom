using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// A model per operation in the Settings tab, in Chromium against the daemon
/// on a real loopback port: the entries of extraction, mention matching and the calendar read each offer the models measured
/// for that operation, the chosen one's measurement beside it, as the provider's entry does; off the subscription the
/// extraction's and the mentions' entries are greyed and show the provider's pin. The page holds no rule: the daemon says
/// which entry is greyed and why.
/// </summary>
public sealed class PanelOperationModelsTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Field(PanelPage panel, string key) => panel.Page.Locator($"#settings [data-key=\"{key}\"]");

    private async Task<PanelPage> SettingsAsync(Scenarios.Tests.DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.Tab("settings").ClickAsync();
        return panel;
    }

    [Fact]
    public async Task On_the_subscription_each_operation_offers_its_measured_models_with_the_chosen_ones_measurement()
    {
        var file = Path.Combine(_root.Path, "config", "loom.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, """{ "Extraction": { "Provider": "ClaudeSubscription" } }""", TestContext.Current.CancellationToken);
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await SettingsAsync(daemon);

        var mentions = Field(panel, "Operations:MatchMentions:Model");
        await Expect(mentions.Locator("select")).ToBeEnabledAsync();
        await Expect(mentions.Locator("select")).ToHaveValueAsync("claude-haiku-5-5");
        await Expect(mentions).ToContainTextAsync("measured on the mention cases with Haiku");

        await mentions.Locator("select").SelectOptionAsync("claude-sonnet-5-5");

        await Expect(mentions).ToContainTextAsync("measured on the mention cases with Sonnet");
        await Expect(Field(panel, "Operations:Extract:Model").Locator("select")).ToHaveValueAsync("claude-sonnet-5-5");
        await Expect(Field(panel, "Operations:Extract:Model")).ToContainTextAsync("measured by the evaluation through Claude Code");
        await Expect(Field(panel, "Operations:Extract:Model").Locator("select option")).ToHaveCountAsync(1);
        var calendar = Field(panel, "Operations:ReadCalendar:Model").Locator("select");
        await Expect(calendar).ToHaveValueAsync("claude-haiku-5-5");
        await Expect(calendar.Locator("option")).ToHaveCountAsync(1);
    }

    [Fact]
    public async Task Off_the_subscription_the_extraction_and_mention_models_are_greyed_with_the_providers_pin()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await SettingsAsync(daemon);

        foreach (var key in new[] { "Operations:Extract:Model", "Operations:MatchMentions:Model" })
        {
            var entry = Field(panel, key);
            await Expect(entry.Locator("select")).ToBeDisabledAsync();
            await Expect(entry).ToContainTextAsync("gpt-6.1-terra");
        }

        await Expect(Field(panel, "Operations:ReadCalendar:Model").Locator("select")).ToBeEnabledAsync();
    }
}
