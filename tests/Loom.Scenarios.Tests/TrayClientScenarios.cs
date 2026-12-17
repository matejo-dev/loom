using System.Net;
using Loom.Core.Extraction;
using Loom.Shell.Windows.TrayApi;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The Windows tray's client of the tray API, run against the daemon in memory: what the shell reads is what
/// the daemon writes, and what it sends is what the daemon takes. The window that renders it is checked by hand; this is the part a renamed field or a changed route would break silently.
/// The daemon's zone is UTC and its start of day, the digest time, 09:00.
/// </summary>
public sealed class TrayClientScenarios : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_shell_reads_every_text_it_renders_from_the_flyout_and_its_shown_report_presents_the_decision()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        var steps = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        Assert.Null(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));

        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));

        var decision = Assert.Single(flyout.Decisions);
        Assert.Contains("09:00", decision.Title, StringComparison.Ordinal);
        Assert.Equal("pasted text, Wed 4 Nov, 09:30", decision.SourceLine);
        Assert.Null(decision.DeepDive);
        Assert.Null(decision.Acknowledge);
        var step = Assert.Single(decision.Steps);
        Assert.Equal((steps[0], "Send the retention ADR", "remind", "reminder"), (step.Id, step.Description, step.Action, step.ActionLabel));
        Assert.Equal(["done", "drop", "snooze_one_hour", "snooze_until_start_of_day", "postpone"], step.Options.Select(o => o.Kind));
        Assert.All(step.Options, o => Assert.True(o.Available && !string.IsNullOrWhiteSpace(o.Label)));
        Assert.False(string.IsNullOrWhiteSpace(flyout.Later));
        Assert.True(flyout.MeetingHoldInactive);
        Assert.Null(flyout.Digest);

        await tray.ReportAsync(FlyoutReportKind.Shown, flyout, TestContext.Current.CancellationToken);

        Assert.Equal("presented", Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("disposition").GetString());
    }

    [Fact]
    public async Task The_shell_reads_a_work_item_steps_card_with_the_reminders_options_each_of_which_it_can_pick()
    {
        // A work item step is a reminder: its card has the reminder's options and no
        // "I do it myself" or "loom does it". Each still reads as available in a shell published before that day, which takes
        // each option's "available" from the daemon.
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        var steps = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Open the cleanup item", Thursday, ExtractedAction.CreateWorkItem));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);

        var flyout = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));

        var step = Assert.Single(Assert.Single(flyout.Decisions).Steps);
        Assert.Equal((steps[0], "new work item"), (step.Id, step.ActionLabel));
        Assert.Equal(
            [
                ("done", "Done", true),
                ("drop", "Drop", true),
                ("snooze_one_hour", "In an hour", true),
                ("snooze_until_start_of_day", "At the start of day", true),
                ("postpone", "Postpone", true),
            ],
            step.Options.Select(o => (o.Kind, o.Label, o.Available)));
    }

    [Fact]
    public async Task An_answer_forwarded_by_the_shell_is_taken_once_and_the_second_comes_back_with_the_daemons_reason()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        var steps = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
        await tray.ReportAsync(FlyoutReportKind.Shown, flyout, TestContext.Current.CancellationToken);
        var id = Assert.Single(flyout.Decisions).Id;

        var first = await tray.AnswerAsync(id, [(steps[0], "done")], TestContext.Current.CancellationToken);
        var second = await tray.AnswerAsync(id, [(steps[0], "drop")], TestContext.Current.CancellationToken);

        Assert.Null(first);
        Assert.Contains("already answered", second, StringComparison.Ordinal);
        Assert.Null(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_digests_end_sent_back_by_the_shell_closes_the_digest_it_showed()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
        await tray.ReportAsync(FlyoutReportKind.Shown, flyout, TestContext.Current.CancellationToken);
        await tray.ReportAsync(FlyoutReportKind.Later, flyout, TestContext.Current.CancellationToken);
        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddDays(1));
        var digest = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
        Assert.Empty(digest.Decisions);
        Assert.Equal(Assert.Single(flyout.Decisions).Id, Assert.Single(Assert.IsType<FlyoutDigest>(digest.Digest).Decisions).Id);
        await tray.ReportAsync(FlyoutReportKind.Shown, digest, TestContext.Current.CancellationToken);

        await tray.ReportAsync(FlyoutReportKind.Dismissed, digest, TestContext.Current.CancellationToken);

        Assert.Null(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
        var window = (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days");
        Assert.Equal((1, 1), (window.GetProperty("flyoutsLater").GetInt32(), window.GetProperty("flyoutsDismissed").GetInt32()));
    }

    [Fact]
    public async Task A_token_the_daemon_refuses_reaches_the_shell_as_unauthorized()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = daemon.CreateClient();
        var tray = new TrayClient(http, () => new DaemonAddress(http.BaseAddress!, "not-the-token"));

        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => tray.GetFlyoutAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.DoesNotContain("not-the-token", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_shell_reads_each_candidates_card_of_the_digest_its_shown_report_presents_it_and_its_answer_is_taken_once()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnConditions("Send the retention ADR", "Anna is back")));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;

        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));

        var digest = Assert.IsType<FlyoutDigest>(flyout.Digest);
        Assert.Empty(digest.Lines);
        var card = Assert.Single(digest.Candidates);
        Assert.Equal((planId, "To review", "pasted text, Wed 4 Nov, 09:30"), (card.Id, card.Title, card.SourceLine));
        var step = Assert.Single(card.Steps);
        Assert.Equal(("Send the retention ADR", "reminder", "when you say: Anna is back"), (step.Description, step.ActionLabel, step.When));
        Assert.Equal(["confirm", "already_done", "not_a_commitment", "duplicate", "other"], card.Options.Select(o => o.Kind));
        Assert.All(card.Options, o => Assert.True(o.Available && !string.IsNullOrWhiteSpace(o.Label)));
        await tray.ReportAsync(FlyoutReportKind.Shown, flyout, TestContext.Current.CancellationToken);
        var noise = (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days");
        Assert.Equal(1, noise.GetProperty("presented").GetInt32());
        var stepId = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("id").GetString();
        Assert.Equal(stepId, step.Id);

        var first = await tray.AnswerCandidateAsync(card.Id, "already_done", TestContext.Current.CancellationToken);
        var second = await tray.AnswerCandidateAsync(card.Id, "confirm", TestContext.Current.CancellationToken);

        Assert.Null(first);
        Assert.Contains("already answered", second, StringComparison.Ordinal);
        Assert.Null(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal(("confirmed", "done"), (plan.GetProperty("status").GetString(), plan.GetProperty("steps")[0].GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_shell_reads_postpone_links_and_details_sends_a_postponement_and_merges_candidates()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var older = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Send it to Anna")));
        var newer = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        await Polls.AtAsync(daemon, mcp, ThursdayNine);

        var flyout = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));

        var decision = Assert.Single(flyout.Decisions);
        Assert.Null(decision.SourceUrl);
        var step = Assert.Single(decision.Steps);
        Assert.Empty(step.Links);
        var postpone = Assert.IsType<FlyoutPostpone>(step.Options.Single(o => o.Kind == "postpone").Postpone);
        Assert.Equal((2, "hours", 1, 99), (postpone.Amount, postpone.Unit, postpone.Least, postpone.Most));
        Assert.Equal(["hours", "days", "months"], postpone.Units.Select(u => u.Unit));
        var cards = Assert.IsType<FlyoutDigest>(flyout.Digest).Candidates;
        Assert.Equal([newer, older], cards.Select(c => c.Id)); // newest first
        Assert.All(cards, c => Assert.Equal((null, null), (c.SourceUrl, c.DeepDive)));
        Assert.All(cards.SelectMany(c => c.Steps), s => Assert.Empty(s.Links));

        var postponed = await tray.AnswerAsync(decision.Id, [new TrayStepAnswer(step.Id, "postpone", Amount: 3, Unit: "days")], TestContext.Current.CancellationToken);
        var merged = await tray.MergeCandidatesAsync([newer, older], TestContext.Current.CancellationToken);
        var again = await tray.MergeCandidatesAsync([newer, older], TestContext.Current.CancellationToken);

        Assert.Null(postponed);
        Assert.Null(merged);
        Assert.Contains("already answered", again, StringComparison.Ordinal);
        var plan = (await mcp.CallAsync("list_plans")).EnumerateArray().Single();
        Assert.Equal(ThursdayNine.AddDays(3), plan.GetProperty("steps")[0].GetProperty("nextPromptAt").GetDateTimeOffset());
        var card = Assert.Single(Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken)).Digest).Candidates);
        Assert.Equal((older, "Also from: pasted text, Wed 4 Nov, 09:31"), (card.Id, card.DeepDive));
        Assert.Equal(["Write the ADR", "Send it to Anna"], card.Steps.Select(s => s.Description));
    }

    [Fact]
    public async Task The_shells_open_the_panel_gets_an_address_without_the_token_that_signs_the_browser_in_once()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        using var browser = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

        var address = await tray.PanelLoginAsync(TestContext.Current.CancellationToken);
        using var login = await browser.GetAsync(address, TestContext.Current.CancellationToken);
        using var again = await browser.GetAsync(address, TestContext.Current.CancellationToken);

        Assert.Equal(new Uri(http.BaseAddress!, "/panel/login"), new Uri(address.GetLeftPart(UriPartial.Path)));
        Assert.DoesNotContain(daemon.Token, address.OriginalString, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.StartsWith("loom_panel=", Assert.Single(login.Headers.GetValues("Set-Cookie")), StringComparison.Ordinal);
        Assert.False(again.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task The_shells_quit_stops_the_daemon()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        var lifetime = daemon.Services.GetRequiredService<IHostApplicationLifetime>();

        await tray.ShutdownAsync(TestContext.Current.CancellationToken);

        await Eventually.HoldsAsync(() => Task.FromResult(lifetime.ApplicationStopped.IsCancellationRequested), "the daemon stopped");
    }

    [Fact]
    public async Task The_shells_open_the_panel_and_quit_fail_with_the_status_when_the_daemon_refuses_the_token()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = daemon.CreateClient();
        var tray = new TrayClient(http, () => new DaemonAddress(http.BaseAddress!, "not-the-token"));

        var open = await Assert.ThrowsAsync<HttpRequestException>(() => tray.PanelLoginAsync(TestContext.Current.CancellationToken));
        var quit = await Assert.ThrowsAsync<HttpRequestException>(() => tray.ShutdownAsync(TestContext.Current.CancellationToken));

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (open.StatusCode, quit.StatusCode));
        Assert.False(daemon.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
    }

    [Fact]
    public async Task The_shells_box_reads_the_preview_saves_the_line_and_undoes_it_by_dropping_its_step()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);

        var (preview, notRead) = await tray.PreviewCaptureAsync(new CaptureLine("Comprare il latte", "tomorrow"), TestContext.Current.CancellationToken);
        var (saved, notSaved) = await tray.CaptureAsync(new CaptureLine("Comprare il latte", "tomorrow"), TestContext.Current.CancellationToken);

        Assert.Null(notRead);
        Assert.Equal(("reminds you Thu 5 Nov, 09:00", "tomorrow", true, (string?)null), (preview!.Reading, preview.Quick, preview.Saveable, preview.NoReminder));
        Assert.Equal(["this_afternoon", "tomorrow", "monday", "in_a_week"], preview.QuickTimes.Select(q => q.Quick));
        Assert.All(preview.QuickTimes, q => Assert.False(string.IsNullOrWhiteSpace(q.Label) || string.IsNullOrWhiteSpace(q.When)));
        Assert.Empty(preview.Links);
        Assert.Null(notSaved);
        Assert.Equal("reminds you Thu 5 Nov, 09:00", saved!.Reading);

        var undone = await tray.AnswerStepAsync(saved.Step, "drop", TestContext.Current.CancellationToken);

        Assert.Null(undone);
        var plan = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
        Assert.Equal("dropped", plan.GetProperty("steps")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_shells_box_undo_drops_the_step_it_saved_and_is_not_an_answer()
    {
        // The capture box's "Undo" is not an answer.
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        var (saved, _) = await tray.CaptureAsync(new CaptureLine("Comprare il latte", "tomorrow"), TestContext.Current.CancellationToken);

        var undone = await tray.UndoCaptureAsync(saved!.Step, TestContext.Current.CancellationToken);

        Assert.Null(undone);
        var plan = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
        Assert.Equal("dropped", plan.GetProperty("steps")[0].GetProperty("state").GetString());
        Assert.Empty((await mcp.CallAsync("list_answers")).EnumerateArray());
    }

    [Fact]
    public async Task The_shells_box_gets_the_daemons_reason_for_a_line_it_refuses()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["QuickAdd:NoDate"] = "ask" });
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);

        var (preview, _) = await tray.PreviewCaptureAsync(new CaptureLine("Comprare il latte"), TestContext.Current.CancellationToken);
        var (saved, refused) = await tray.CaptureAsync(new CaptureLine("Comprare il latte"), TestContext.Current.CancellationToken);
        var (listed, _) = await tray.CaptureAsync(new CaptureLine("Comprare il latte", NoReminder: true), TestContext.Current.CancellationToken);

        Assert.Equal((false, "No reminder"), (preview!.Saveable, preview.NoReminder));
        Assert.Null(saved);
        Assert.False(string.IsNullOrWhiteSpace(refused));
        Assert.Equal("no date: on your list", listed!.Reading);
    }

    [Fact]
    public async Task The_shell_reads_the_answered_cards_and_each_cards_first_seen_line_and_its_undo_brings_the_card_back()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        var first = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the minutes", Thursday));
        await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Book the retro", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var shown = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
        await tray.ReportAsync(FlyoutReportKind.Shown, shown, TestContext.Current.CancellationToken);
        var answeredCard = shown.Decisions.Single(d => d.Steps[0].Id == first[0]);
        Assert.Null(await tray.AnswerAsync(answeredCard.Id, [(first[0], "done")], TestContext.Current.CancellationToken));

        var flyout = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));

        Assert.Equal("first seen Wed 4 Nov, 09:30", Assert.Single(flyout.Decisions).FirstSeenLine);
        var answered = Assert.Single(flyout.Answered ?? []);
        Assert.Equal(("decision", answeredCard.Id, "Send the minutes", "Done"), (answered.Card, answered.CardId, answered.Title, answered.Taken));

        Assert.Null(await tray.UndoAnswerAsync(answered.Id, TestContext.Current.CancellationToken));

        var again = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, again.Decisions.Count);
        Assert.Empty(again.Answered ?? []);
    }

    [Fact]
    public async Task The_shells_box_sends_a_line_with_its_image_and_the_shell_reads_the_image_on_its_card_through_the_daemon()
    {
        // The flyout opens the image in a window of the tray, read through GET /tray/images/{id}, never from the data folder.
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = daemon.CreateClient();
        var tray = Client(daemon, http);
        await Polls.StartedAsync(mcp);

        var (saved, refused) = await tray.CaptureAsync(
            new CaptureLine("Call Luca tomorrow at 10", Image: new CaptureImage("image/png", TestImages.Png)), TestContext.Current.CancellationToken);

        Assert.Null(refused);
        await Polls.AtAsync(daemon, mcp, new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var flyout = Assert.IsType<Flyout>(await tray.GetFlyoutAsync(TestContext.Current.CancellationToken));
        var step = Assert.Single(Assert.Single(flyout.Decisions).Steps);
        Assert.Equal(saved!.Step, step.Id);
        var image = Assert.IsType<string>(step.Image);
        var read = await tray.GetImageAsync(image, TestContext.Current.CancellationToken);
        Assert.Equal(TestImages.Png, read!.Value.Bytes);
        Assert.Equal("image/png", read.Value.MediaType);
        Assert.Null(await tray.GetImageAsync("c0000000-0000-4000-8000-000000000001", TestContext.Current.CancellationToken));
    }

    private static TrayClient Client(DaemonFactory daemon, HttpClient http) =>
        new(http, () => new DaemonAddress(http.BaseAddress!, daemon.Token));

    private static async Task<List<string>> ConfirmedAsync(DaemonFactory daemon, LoomMcp mcp, params ExtractedStep[] steps)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(steps));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        var plan = await mcp.CallAsync("confirm_candidate", new { planId });
        return [.. plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!)];
    }
}
