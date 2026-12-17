using System.Net.Http.Headers;
using System.Net.Http.Json;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The panel page end to end: Chromium against the daemon on a real loopback port. The page's
/// clock is the test's, so that its reads every 30 seconds pass at once; the daemon's clock is its fake one, moved by the
/// test as in the scenarios. An answer is sent at once; its "Undo" is the daemon's, in
/// <see cref="PanelAnsweredTests"/>.
/// </summary>
public sealed class PanelPageTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_page_asks_for_the_token_once_refuses_a_wrong_one_and_then_opens_on_a_cookie_its_scripts_cannot_read()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await Expect(panel.TokenField).ToBeVisibleAsync();
        await Expect(panel.Now).ToBeHiddenAsync();

        await panel.SignInAsync("not-the-token");
        await Expect(panel.Page.GetByRole(AriaRole.Alert)).ToContainTextAsync("not loom's token");
        await Expect(panel.TokenField).ToBeVisibleAsync();

        await panel.SignInAsync(daemon.Token);
        await Expect(panel.Now).ToBeVisibleAsync();
        await Expect(panel.TokenField).ToBeHiddenAsync();
        // Waiting and Deferred are tabs of their own, not shown under Now.
        await Expect(panel.Tab("waiting")).ToBeVisibleAsync();
        await Expect(panel.Tab("deferred")).ToBeVisibleAsync();
        await Expect(panel.Page.Locator("#waiting")).ToBeHiddenAsync();
        await Expect(panel.Page.Locator("#deferred")).ToBeHiddenAsync();

        Assert.DoesNotContain("loom_panel", await panel.Page.EvaluateAsync<string>("() => document.cookie"), StringComparison.Ordinal);
        var cookie = Assert.Single(await panel.Context.CookiesAsync(), c => c.Name == "loom_panel");
        Assert.True(cookie.HttpOnly);
        Assert.Equal(SameSiteAttribute.Strict, cookie.SameSite);

        var second = await panel.Context.NewPageAsync();
        await second.GotoAsync("/");
        await Expect(second.Locator("#now")).ToBeVisibleAsync();
        await Expect(second.GetByLabel("Local API token")).ToBeHiddenAsync();
    }

    [Fact]
    public async Task The_login_address_an_opener_gets_lands_on_the_page_signed_in_with_neither_the_code_nor_the_token_in_the_address()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        using var tray = daemon.CreateClient();
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var given = await tray.PostAsync(new Uri("/tray/panel-code", UriKind.Relative), null, TestContext.Current.CancellationToken);
        given.EnsureSuccessStatusCode();
        var code = (await given.Content.ReadFromJsonAsync<CodeAnswer>(TestContext.Current.CancellationToken))!.Code;

        await using var panel = await PanelPage.OpenAsync(chromium, daemon, path: $"/panel/login?code={Uri.EscapeDataString(code)}");

        await Expect(panel.Now).ToBeVisibleAsync();
        await Expect(panel.TokenField).ToBeHiddenAsync();
        Assert.Equal(daemon.Address().ToString(), panel.Page.Url);
        Assert.DoesNotContain(code, panel.Page.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(daemon.Token, panel.Page.Url, StringComparison.Ordinal);
        var cookie = Assert.Single(await panel.Context.CookiesAsync(), c => c.Name == "loom_panel");
        Assert.True(cookie.HttpOnly);
        Assert.Equal(SameSiteAttribute.Strict, cookie.SameSite);
    }

    [Fact]
    public async Task Signing_out_brings_the_token_field_back()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await Expect(panel.Now).ToBeVisibleAsync();

        await panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Sign out" }).ClickAsync();

        await Expect(panel.TokenField).ToBeVisibleAsync();
        Assert.DoesNotContain(await panel.Context.CookiesAsync(), c => c.Name == "loom_panel");
    }

    [Fact]
    public async Task The_foot_of_the_page_shows_the_version_of_the_loom_that_answers()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);

        await Expect(panel.Page.Locator("footer #version"))
            .ToHaveTextAsync($"loom {typeof(Loom.Host.DaemonInfo).Assembly.GetName().Version!.ToString(3)}");
    }

    [Fact]
    public async Task A_decision_due_is_the_flyouts_card_and_one_click_answers_it_at_once()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, planId, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);

        var card = panel.Card(decisionId);
        await Expect(card).ToBeVisibleAsync();
        Assert.Equal(1, await panel.Now.Locator("article").CountAsync());
        await Expect(card).ToContainTextAsync("Due Thu 5 Nov, 09:00");
        await Expect(card).ToContainTextAsync("pasted text, ");
        await Expect(card).ToContainTextAsync("Send the retention ADR");
        await Expect(card).ToContainTextAsync("reminder");
        foreach (var label in new[] { "Done", "In an hour", "At the start of day", "Drop", "Later" })
        {
            await Expect(PanelPage.Button(card, label)).ToBeEnabledAsync();
        }

        await PanelPage.Button(card, "Done").ClickAsync();

        // No undo moment: the card leaves Now and the answer is in the daemon.
        await Expect(card).ToHaveCountAsync(0);
        await Expect(panel.Page.Locator("#answered article")).ToContainTextAsync("Done");
        Assert.Equal("done", await Holding.StepStateAsync(mcp, planId));
    }

    [Fact]
    public async Task Later_on_a_card_defers_its_decision_which_leaves_now()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var card = panel.Card(decisionId);

        await PanelPage.Button(card, "Later").ClickAsync();

        await Expect(panel.Now.Locator($"article[data-decision=\"{decisionId}\"]")).ToHaveCountAsync(0);
        Assert.Equal("deferred", await Holding.DispositionAsync(mcp, decisionId));
    }

    [Fact]
    public async Task An_answer_on_the_page_to_a_decision_the_flyout_already_answered_says_it_was_not_sent_because_already_answered()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, planId, stepId) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var card = panel.Card(decisionId);
        await Expect(card).ToBeVisibleAsync();

        using (var tray = daemon.CreateClient())
        {
            tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
            using var answered = await tray.PostAsJsonAsync(
                new Uri($"/tray/decisions/{decisionId}/answer", UriKind.Relative),
                new { answers = new[] { new { stepId, option = "done" } } },
                TestContext.Current.CancellationToken);
            answered.EnsureSuccessStatusCode();
        }

        await PanelPage.Button(card, "Drop").ClickAsync();

        await Expect(card).ToContainTextAsync("Not sent");
        await Expect(card).ToContainTextAsync("already answered");
        Assert.Equal("done", await Holding.StepStateAsync(mcp, planId));
    }

    [Fact]
    public async Task A_decision_that_comes_while_the_page_is_open_raises_one_notification_that_only_says_loom_has_something_to_look_at()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await panel.ReadAgainAsync();

        await Expect(panel.Card(decisionId)).ToBeVisibleAsync();
        var raised = Assert.Single(await panel.NotificationsAsync());
        Assert.Equal("loom", raised.Title);
        Assert.Equal(["body"], raised.Keys);
        Assert.Equal("loom has something to look at", raised.Body);
        Assert.True(raised.Clickable);

        await panel.ReadAgainAsync();
        await panel.ReadAgainAsync();
        Assert.Single(await panel.NotificationsAsync());
    }

    [Fact]
    public async Task The_first_read_after_the_page_opens_notifies_nothing()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);

        await panel.SignInAsync(daemon.Token);
        await Expect(panel.Card(decisionId)).ToBeVisibleAsync();
        await panel.ReadAgainAsync();

        Assert.Empty(await panel.NotificationsAsync());
    }

    [Fact]
    public async Task Without_the_users_permission_no_notification_is_raised_and_the_page_offers_to_allow_them()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon, notificationsAllowed: false);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await panel.ReadAgainAsync();

        await Expect(panel.Card(decisionId)).ToBeVisibleAsync();
        Assert.Empty(await panel.NotificationsAsync());
        await Expect(panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Allow notifications" })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task A_digest_that_comes_while_the_page_is_open_raises_one_notification()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await PanelPage.Button(panel.Card(decisionId), "Later").ClickAsync();
        await Expect(panel.Now.Locator("article")).ToHaveCountAsync(0);

        await Polls.AtAsync(daemon, mcp, Holding.ThursdayNine.AddDays(1));
        await panel.ReadAgainAsync();

        // Now holds the flyout's decisions and the digest's lines; the digest's deferred decision is a card of Deferred, a
        // tab the read does not open by itself.
        await Expect(panel.Deferred.Locator($"article[data-decision=\"{decisionId}\"]")).ToHaveCountAsync(1);
        await panel.Tab("deferred").ClickAsync();
        await Expect(panel.Deferred.Locator($"article[data-decision=\"{decisionId}\"]")).ToBeVisibleAsync();
        var raised = Assert.Single(await panel.NotificationsAsync());
        Assert.Equal(("loom", "loom has something to look at"), (raised.Title, raised.Body));

        await panel.ReadAgainAsync();
        Assert.Single(await panel.NotificationsAsync());
    }

    [Fact]
    public async Task A_candidate_waiting_is_the_digests_card_and_one_click_confirms_it_at_once()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var planId = await Holding.CandidateAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);

        var card = panel.Waiting.Locator($"article[data-candidate=\"{planId}\"]");
        await Expect(card).ToBeVisibleAsync();
        await Expect(card).ToContainTextAsync("To review");
        await Expect(card).ToContainTextAsync("pasted text, ");
        await Expect(card).ToContainTextAsync("Send the retention ADR");
        await Expect(card).ToContainTextAsync("on Thu 5 Nov, 09:00");
        foreach (var label in new[] { "Confirm", "Already done", "Not a commitment", "Duplicate", "Reject" })
        {
            await Expect(PanelPage.Button(card, label)).ToBeEnabledAsync();
        }

        await PanelPage.Button(card, "Confirm").ClickAsync();

        await Expect(card).ToHaveCountAsync(0);
        await Expect(panel.Page.Locator("#answered article")).ToContainTextAsync("Confirm");
        Assert.Equal("confirmed", await Holding.PlanStatusAsync(mcp, planId));
    }

    [Fact]
    public async Task A_candidate_the_flyout_already_answered_is_not_sent_from_the_page_which_says_already_answered()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var planId = await Holding.CandidateAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var card = panel.Waiting.Locator($"article[data-candidate=\"{planId}\"]");
        await Expect(card).ToBeVisibleAsync();

        using (var tray = daemon.CreateClient())
        {
            tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
            using var answered = await tray.PostAsJsonAsync(
                new Uri($"/tray/candidates/{planId}/answer", UriKind.Relative), new { option = "duplicate" }, TestContext.Current.CancellationToken);
            answered.EnsureSuccessStatusCode();
        }

        await PanelPage.Button(card, "Confirm").ClickAsync();

        await Expect(card).ToContainTextAsync("Not sent");
        await Expect(card).ToContainTextAsync("already answered");
        Assert.Equal("rejected", await Holding.PlanStatusAsync(mcp, planId));
    }

    [Fact]
    public async Task A_deferred_decision_is_in_deferred_marked_stale_once_stale_and_answered_there_in_one_click()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, planId, _) = await Holding.DueAsync(daemon, mcp);
        await mcp.CallAsync("defer_decision", new { decisionId });
        await Polls.AtAsync(daemon, mcp, Holding.ThursdayNine.AddDays(8));
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);

        var card = panel.Deferred.Locator($"article[data-decision=\"{decisionId}\"]");
        await Expect(card).ToBeVisibleAsync();
        await Expect(card).ToContainTextAsync("stale");
        await Expect(card).ToContainTextAsync("Send the retention ADR");
        await Expect(PanelPage.Button(card, "Later")).ToHaveCountAsync(0);

        await PanelPage.Button(card, "Done").ClickAsync();

        await Expect(panel.Page.Locator($"article[data-decision=\"{decisionId}\"]")).ToHaveCountAsync(0);
        Assert.Equal("done", await Holding.StepStateAsync(mcp, planId));
    }

    // What POST /tray/panel-code answers.
    private sealed record CodeAnswer(string Code);
}
