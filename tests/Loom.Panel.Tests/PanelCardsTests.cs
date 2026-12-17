using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The cards of the page after the first days of answering, in Chromium against the daemon on a
/// real loopback port: postpone with a number and a unit, merging candidates, links to the
/// tracker's pages, and every step's options in one grid of equal columns.
/// </summary>
public sealed class PanelCardsTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task Postpone_on_a_card_of_one_step_starts_at_two_hours_and_answers_with_the_number_and_unit_picked()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, planId, _) = await Holding.DueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var card = panel.Card(decisionId);
        var amount = card.GetByLabel("How many");
        var unit = card.GetByLabel("Unit");

        await Expect(amount).ToHaveValueAsync("2");
        await Expect(unit).ToHaveValueAsync("hours");
        Assert.Equal(["hours", "days", "months"], await unit.Locator("option").AllTextContentsAsync());
        Assert.Equal(("1", "99"), (await amount.GetAttributeAsync("min"), await amount.GetAttributeAsync("max")));
        await amount.FillAsync("3");
        await unit.SelectOptionAsync("days");
        await PanelPage.Button(card, "Postpone").ClickAsync();

        // Sent at once, with no undo moment: the card leaves Now for Answered.
        await Expect(card).ToHaveCountAsync(0);
        await Expect(panel.Page.Locator("#answered article")).ToContainTextAsync("Postpone 3 days");
        var step = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0];
        Assert.Equal(("due", Holding.ThursdayNine.AddDays(3)), (step.GetProperty("state").GetString(), step.GetProperty("nextPromptAt").GetDateTimeOffset()));
    }

    [Fact]
    public async Task On_a_card_of_several_steps_postpone_is_a_choice_like_the_others_sent_with_its_number_and_unit()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, planId, steps) = await TwoStepsDueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var card = panel.Card(decisionId);
        var send = PanelPage.Button(card, "Send");

        await card.Locator($"[data-step=\"{steps[0]}\"]").GetByLabel("How many").FillAsync("5");
        await card.Locator($"[data-step=\"{steps[0]}\"]").GetByRole(AriaRole.Radio, new LocatorGetByRoleOptions { Name = "Postpone" }).CheckAsync();
        await Expect(send).ToBeDisabledAsync();
        await card.Locator($"[data-step=\"{steps[1]}\"]").GetByRole(AriaRole.Radio, new LocatorGetByRoleOptions { Name = "Done" }).CheckAsync();
        await send.ClickAsync();

        await Expect(card).ToHaveCountAsync(0);
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps");
        Assert.Equal(("due", Holding.ThursdayNine.AddHours(5)), (plan[0].GetProperty("state").GetString(), plan[0].GetProperty("nextPromptAt").GetDateTimeOffset()));
        Assert.Equal("done", plan[1].GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_options_of_every_step_of_a_card_sit_in_one_grid_of_two_equal_columns_with_postpone_on_a_row_of_its_own()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _, steps) = await TwoStepsDueAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var card = panel.Card(decisionId);
        await Expect(card).ToBeVisibleAsync();

        var first = await BoxesAsync(card.Locator($"[data-step=\"{steps[0]}\"] .option"));
        var second = await BoxesAsync(card.Locator($"[data-step=\"{steps[1]}\"] .option"));

        Assert.Equal(5, first.Count);
        Assert.Equal(first.Select(b => Math.Round(b.X)), second.Select(b => Math.Round(b.X)));
        Assert.Equal(first.Select(b => Math.Round(b.Width)), second.Select(b => Math.Round(b.Width)));
        // Done and Drop on one row, the two snoozes under them in the same columns, Postpone alone on the last row.
        Assert.Equal((Math.Round(first[0].Y), Math.Round(first[0].X)), (Math.Round(first[1].Y), Math.Round(first[2].X)));
        Assert.Equal((Math.Round(first[2].Y), Math.Round(first[1].X)), (Math.Round(first[3].Y), Math.Round(first[3].X)));
        Assert.True(first[1].X > first[0].X && first[2].Y > first[0].Y && first[4].Y > first[2].Y);
        Assert.Equal(Math.Round(first[0].Width), Math.Round(first[1].Width));
    }

    [Fact]
    public async Task Two_candidates_checked_in_waiting_are_merged_into_the_older_which_names_the_other_in_its_details()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var older = await Holding.CandidateAsync(daemon, mcp);
        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        var newer = await Holding.CandidateAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        var merge = PanelPage.Button(panel.Waiting, "Merge");
        var olderCard = panel.Waiting.Locator($"article[data-candidate=\"{older}\"]");
        var newerCard = panel.Waiting.Locator($"article[data-candidate=\"{newer}\"]");

        await Expect(merge).ToBeDisabledAsync();
        await newerCard.GetByRole(AriaRole.Checkbox).CheckAsync();
        await Expect(merge).ToBeDisabledAsync();
        await olderCard.GetByRole(AriaRole.Checkbox).CheckAsync();
        await Expect(merge).ToBeEnabledAsync();
        await merge.ClickAsync();

        await Expect(newerCard).ToHaveCountAsync(0);
        await Expect(olderCard).ToContainTextAsync("Also from: pasted text, ");
        await Expect(olderCard.GetByRole(AriaRole.Checkbox)).Not.ToBeCheckedAsync();
        await Expect(merge).ToBeDisabledAsync();
        Assert.Equal(("candidate", "rejected"), (await Holding.PlanStatusAsync(mcp, older), await Holding.PlanStatusAsync(mcp, newer)));
    }

    [Fact]
    public async Task A_pr_or_work_item_with_an_https_page_is_a_link_opening_a_new_tab_and_any_other_stays_text()
    {
        using var daemon = LoopbackDaemon.Start(_root.Path);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await Expect(panel.TokenField).ToBeVisibleAsync();
        // The daemon writes only https pages (CardLinkScenarios); the page is given one that is not, to show it is not a link.
        await panel.Page.RouteAsync("**/tray/panel", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = """
                {
                  "now": null,
                  "deferred": [],
                  "candidates": [{
                    "id": "a0000000-0000-4000-8000-000000000001",
                    "title": "To review",
                    "sourceLine": "Pull request 1301 'Migrate the ledger', Wed 4 Nov, 10:30",
                    "sourceUrl": "https://dev.azure.com/example/Billing/_git/billing-service/pullrequest/1301",
                    "deepDive": null,
                    "steps": [{
                      "id": "b0000000-0000-4000-8000-000000000001",
                      "description": "Drop LEDGER_OLD",
                      "actionLabel": "code change",
                      "when": null,
                      "links": [
                        { "text": "PR 1301", "url": "https://dev.azure.com/example/Billing/_git/billing-service/pullrequest/1301" },
                        { "text": "work item 4512", "url": "http://tracker.example/4512" }
                      ]
                    }],
                    "options": [{ "kind": "confirm", "label": "Confirm", "available": true }]
                  }]
                }
                """,
        }));
        await panel.SignInAsync(daemon.Token);
        var card = panel.Waiting.Locator("article[data-candidate=\"a0000000-0000-4000-8000-000000000001\"]");
        await Expect(card).ToBeVisibleAsync();

        var source = card.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Pull request 1301 'Migrate the ledger', Wed 4 Nov, 10:30" });
        var pr = card.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "PR 1301", Exact = true });
        foreach (var link in new[] { source, pr })
        {
            await Expect(link).ToHaveAttributeAsync("href", "https://dev.azure.com/example/Billing/_git/billing-service/pullrequest/1301");
            await Expect(link).ToHaveAttributeAsync("target", "_blank");
            await Expect(link).ToHaveAttributeAsync("rel", "noopener noreferrer");
        }

        await Expect(card).ToContainTextAsync("work item 4512");
        await Expect(card.GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "work item 4512" })).ToHaveCountAsync(0);
        await Expect(card.Locator("a[href^=\"http:\"]")).ToHaveCountAsync(0);
    }

    // Two reminders due on Thursday at 09:00, on the same trigger, so one decision asks about both.
    private static async Task<(string DecisionId, string PlanId, List<string> Steps)> TwoStepsDueAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        var (planId, steps) = await Holding.ConfirmedAsync(
            daemon, mcp, Extracted.OnDate("Send the retention ADR", Holding.Thursday), Extracted.OnDate("Book the review", Holding.Thursday));
        await Polls.AtAsync(daemon, mcp, Holding.ThursdayNine);
        var decision = (await mcp.CallAsync("list_decisions")).EnumerateArray().Single(d => d.GetProperty("plan").GetString() == planId);
        Assert.Equal(2, decision.GetProperty("steps").GetArrayLength());
        return (decision.GetProperty("id").GetString()!, planId, steps);
    }

    private static async Task<List<LocatorBoundingBoxResult>> BoxesAsync(ILocator options)
    {
        List<LocatorBoundingBoxResult> boxes = [];
        for (var i = 0; i < await options.CountAsync(); i++)
        {
            boxes.Add((await options.Nth(i).BoundingBoxAsync())!);
        }

        return boxes;
    }
}
