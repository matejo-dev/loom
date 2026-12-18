using System.Net.Http.Headers;
using System.Net.Http.Json;
using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// Answering without waiting on the page, in Chromium against the daemon on a real loopback
/// port: one click sends the answer at once, with no undo moment, a step of "Your list" included; the card leaves its tab
/// for the tab Answered, <c>#answered</c>, one <c>article</c> per answer since the last digest
/// (<c>data-answer</c> its id, <c>data-card</c> the card's), with the option taken and "Undo", which the daemon carries out;
/// an undo refused shows the reason, "Not undone:" and the later answer it names. Every card shows when loom first saw it;
/// Waiting lists the newest candidate first.
/// </summary>
public sealed class PanelAnsweredTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    // Answered is a tab, no longer the page's last section; the card leaves its tab.
    [Fact]
    public async Task One_click_answers_at_once_and_the_card_leaves_its_tab_for_the_tab_answered_with_undo()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, planId, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var card = panel.Card(decisionId);
        await Expect(card).ToBeVisibleAsync();

        await PanelPage.Button(card, "Done").ClickAsync();

        await Expect(card).ToHaveCountAsync(0);
        var answered = Answered(panel).Locator($"article[data-card=\"{decisionId}\"]");
        await Expect(answered).ToHaveCountAsync(1);
        await Expect(answered).ToContainTextAsync("Send the retention ADR");
        await Expect(answered).ToContainTextAsync("Done");
        Assert.Equal("done", await Holding.StepStateAsync(mcp, planId));
        await Expect(answered).ToBeHiddenAsync();

        await panel.Tab("answered").ClickAsync();

        await Expect(PanelPage.Button(answered, "Undo")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(answered, "Undo")).ToBeEnabledAsync();
    }

    [Fact]
    public async Task Undo_on_an_answered_card_puts_the_card_back_where_it_was_and_the_step_as_it_was()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, planId, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await PanelPage.Button(panel.Card(decisionId), "Drop").ClickAsync();
        var answered = Answered(panel).Locator($"article[data-card=\"{decisionId}\"]");
        await Expect(answered).ToHaveCountAsync(1);
        await panel.Tab("answered").ClickAsync();

        await PanelPage.Button(answered, "Undo").ClickAsync();

        await Expect(answered).ToHaveCountAsync(0);
        await Expect(PanelPage.Button(panel.Now.Locator($"article[data-decision=\"{decisionId}\"]"), "Drop")).ToBeEnabledAsync();
        Assert.Equal("due", await Holding.StepStateAsync(mcp, planId));
    }

    // Settings opened while the undo is on its way stays open; its button then goes back to the tab where the card is.
    [Fact]
    public async Task Settings_opened_while_an_undo_is_on_its_way_stays_open_and_its_button_goes_back_to_the_card()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await PanelPage.Button(panel.Card(decisionId), "Drop").ClickAsync();
        var answered = Answered(panel).Locator($"article[data-card=\"{decisionId}\"]");
        await Expect(answered).ToHaveCountAsync(1);
        await panel.Tab("answered").ClickAsync();
        var held = new TaskCompletionSource();
        await panel.Page.RouteAsync("**/tray/answers/*/undo", async route =>
        {
            await held.Task;
            await route.ContinueAsync();
        });

        await PanelPage.Button(answered, "Undo").ClickAsync();
        await panel.SettingsButton.ClickAsync();
        held.SetResult();

        await Expect(answered).ToHaveCountAsync(0);
        await Expect(panel.Page.Locator("#settings")).ToBeVisibleAsync();
        await Expect(panel.SettingsButton).ToHaveAttributeAsync("aria-expanded", "true");

        await panel.SettingsButton.ClickAsync();

        await Expect(panel.Tab("now")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(PanelPage.Button(panel.Now.Locator($"article[data-decision=\"{decisionId}\"]"), "Drop")).ToBeEnabledAsync();
    }

    [Fact]
    public async Task An_undo_a_later_answer_built_on_is_not_undone_and_the_answered_card_says_why_naming_that_answer()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await PanelPage.Button(panel.Waiting.Locator($"article[data-candidate=\"{planId}\"]"), "Confirm").ClickAsync();
        var confirmed = Answered(panel).Locator($"article[data-card=\"{planId}\"]");
        await Expect(confirmed).ToHaveCountAsync(1);

        // The confirmation opened a decision about the step; the flyout answers it.
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        var stepId = decision.GetProperty("steps")[0].GetString();
        using (var tray = daemon.CreateClient())
        {
            tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
            using var done = await tray.PostAsJsonAsync(
                new Uri($"/tray/decisions/{decision.GetProperty("id").GetString()}/answer", UriKind.Relative),
                new { answers = new[] { new { stepId, option = "done" } } },
                TestContext.Current.CancellationToken);
            done.EnsureSuccessStatusCode();
        }

        await panel.ReadAgainAsync();
        await panel.Tab("answered").ClickAsync();
        await PanelPage.Button(confirmed, "Undo").ClickAsync();

        await Expect(confirmed).ToContainTextAsync("Not undone");
        await Expect(confirmed).ToContainTextAsync("Write the ADR");
        await Expect(confirmed).ToContainTextAsync("Done");
        Assert.Equal("confirmed", await Holding.PlanStatusAsync(mcp, planId));
    }

    [Fact]
    public async Task Every_card_shows_when_loom_first_saw_it_and_waiting_lists_the_newest_candidate_first()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var older = await Holding.CandidateAsync(daemon, mcp);
        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        var newer = await Holding.CandidateAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);

        var cards = panel.Waiting.Locator("article");
        await Expect(cards).ToHaveCountAsync(2);

        Assert.Equal([newer, older], [await cards.Nth(0).GetAttributeAsync("data-candidate"), await cards.Nth(1).GetAttributeAsync("data-candidate")]);
        await Expect(cards.Nth(0)).ToContainTextAsync("first seen Wed 4 Nov, 09:31");
        await Expect(cards.Nth(1)).ToContainTextAsync("first seen Wed 4 Nov, 09:30");
    }

    [Fact]
    public async Task A_step_of_your_list_done_leaves_the_list_at_once_for_answered_and_undo_puts_it_back()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        string stepId;
        using (var tray = daemon.CreateClient())
        {
            tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
            using var saved = await tray.PostAsJsonAsync(
                new Uri("/tray/capture", UriKind.Relative), new { text = "Comprare il latte", noReminder = true }, TestContext.Current.CancellationToken);
            saved.EnsureSuccessStatusCode();
            stepId = (await saved.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken)).GetProperty("step").GetString()!;
        }

        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var item = panel.Page.Locator($"#list article[data-step=\"{stepId}\"]");
        await Expect(item).ToBeVisibleAsync();

        await PanelPage.Button(item, "Done").ClickAsync();

        await Expect(item).ToHaveCountAsync(0);
        var answered = Answered(panel).Locator($"article[data-card=\"{stepId}\"]");
        await Expect(answered).ToContainTextAsync("Comprare il latte");
        await Expect(answered).ToContainTextAsync("Done");
        await panel.Tab("answered").ClickAsync();

        await PanelPage.Button(answered, "Undo").ClickAsync();

        await Expect(answered).ToHaveCountAsync(0);
        await Expect(PanelPage.Button(item, "Done")).ToBeEnabledAsync();
    }

    private static ILocator Answered(PanelPage panel) => panel.Page.Locator("#answered");
}
