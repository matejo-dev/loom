using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end through the daemon's tray API: what the tray reads,
/// what it reports, and how the user answers, defers and closes, with the daemon's own polls on the fake clock. The
/// daemon's zone is UTC and its start of day, the digest time, 09:00.
/// </summary>
public sealed class TrayScenarios : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_tray_api_answers_only_with_the_local_api_token_and_from_a_loopback_origin()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var anonymous = daemon.CreateClient();
        using var foreign = daemon.CreateClient();
        foreign.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");

        using var withoutToken = await anonymous.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);
        using var body = JsonContent.Create(new { decisions = Array.Empty<string>() });
        using var fromAfar = await foreign.PostAsync(new Uri("/tray/flyout/shown", UriKind.Relative), body, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, withoutToken.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, fromAfar.StatusCode);
    }

    [Fact]
    public async Task A_reminder_due_at_its_time_is_on_the_tray_with_every_label_and_is_presented_once_the_tray_reports_it_shown()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var (_, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        Assert.Null(await tray.FlyoutAsync());

        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());

        var decision = Assert.Single(flyout.GetProperty("decisions").EnumerateArray());
        Assert.Equal("steps_due", decision.GetProperty("kind").GetString());
        Assert.Contains("09:00", decision.GetProperty("title").GetString(), StringComparison.Ordinal);
        // The source is one line on the card, and "Details" is left empty for a pasted text.
        Assert.StartsWith("pasted text, ", decision.GetProperty("sourceLine").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, decision.GetProperty("deepDive").ValueKind);
        var step = Assert.Single(decision.GetProperty("steps").EnumerateArray());
        Assert.Equal((steps[0], "Send the retention ADR", "remind"), (step.GetProperty("id").GetString(), step.GetProperty("description").GetString(), step.GetProperty("action").GetString()));
        Assert.Equal(
            ["done", "drop", "snooze_one_hour", "snooze_until_start_of_day", "postpone"],
            step.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
        Assert.All(step.GetProperty("options").EnumerateArray(), o => Assert.False(string.IsNullOrWhiteSpace(o.GetProperty("label").GetString())));
        Assert.False(string.IsNullOrWhiteSpace(flyout.GetProperty("later").GetString()));
        Assert.True(flyout.GetProperty("meetingHoldInactive").GetBoolean());
        Assert.Equal(JsonValueKind.Null, flyout.GetProperty("digest").ValueKind);
        Assert.Equal("open", Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("disposition").GetString());

        await tray.ShownAsync(flyout);

        var presented = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal("presented", presented.GetProperty("disposition").GetString());
        Assert.Equal(ThursdayNine, presented.GetProperty("presentedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_flyout_answered_later_does_not_come_back_at_the_next_poll_and_is_listed_in_the_next_digest()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());
        var decisionId = Assert.Single(flyout.GetProperty("decisions").EnumerateArray()).GetProperty("id").GetString();
        await tray.ShownAsync(flyout);

        await tray.LaterAsync(flyout);

        Assert.Equal("deferred", Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("disposition").GetString());
        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddMinutes(15));
        Assert.Null(await tray.FlyoutAsync());
        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddDays(1));
        var digest = Assert.IsType<JsonElement>(await tray.FlyoutAsync()).GetProperty("digest");
        Assert.Equal(ThursdayNine.AddDays(1), digest.GetProperty("until").GetDateTimeOffset());
        Assert.Equal(decisionId, Assert.Single(digest.GetProperty("decisions").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task An_answer_through_the_tray_changes_the_step_and_a_second_answer_gets_already_answered()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());
        var decisionId = Assert.Single(flyout.GetProperty("decisions").EnumerateArray()).GetProperty("id").GetString()!;
        await tray.ShownAsync(flyout);

        using var first = await tray.AnswerAsync(decisionId, new { answers = new[] { new { stepId = steps[0], option = "done" } } });
        using var second = await tray.AnswerAsync(decisionId, new { answers = new[] { new { stepId = steps[0], option = "drop" } } });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("already answered", await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal("done", plan.GetProperty("steps")[0].GetProperty("state").GetString());
        Assert.Null(await tray.FlyoutAsync());
    }

    [Fact]
    public async Task Steps_due_while_the_daemon_was_stopped_are_one_flyout_at_the_first_read_after_start()
    {
        using (var first = new DaemonFactory(_root.Path))
        {
            await using var mcp = await first.ConnectAsync();
            await ConfirmedAsync(first, mcp, Extracted.OnDate("Send the minutes", Thursday));
            await ConfirmedAsync(first, mcp, Extracted.OnDate("Book the retro", Thursday.AddDays(1)));
            await ConfirmedAsync(first, mcp, Extracted.OnDate("Chase Luca for the load test", Thursday.AddDays(2)));
        }

        using var second = new DaemonFactory(_root.Path);
        second.Time.SetUtcNow(ThursdayNine.AddDays(4).AddMinutes(90));
        await using var again = await second.ConnectAsync();
        using var tray = Tray.Of(second);
        await Polls.StartedAsync(again);

        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());
        var decisions = flyout.GetProperty("decisions").EnumerateArray().ToList();
        Assert.Equal(3, decisions.Count);
        Assert.Equal(
            [ThursdayNine, ThursdayNine.AddDays(1), ThursdayNine.AddDays(2)],
            decisions.Select(d => Assert.Single(d.GetProperty("steps").EnumerateArray()).GetProperty("late").GetDateTimeOffset()).Order());
    }

    [Fact]
    public async Task A_feed_failing_at_three_polls_in_a_row_is_one_notice_on_the_tray_naming_it_answered_in_one_click()
    {
        // The PR listing is unavailable: the PR feed fails at every poll, the poll at start included, while the work item
        // feed, sharing the organisation and the PAT, reads as usual.
        using var daemon = new DaemonFactory(
            _root.Path,
            settings: new Dictionary<string, string?> { ["Sources:Ado:Organization"] = "example", ["AdoPat"] = FakeAdo.DefaultPat });
        daemon.Ado.Fail("/_apis/git/pullrequests", HttpStatusCode.ServiceUnavailable);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var start = daemon.Time.GetUtcNow();
        await Polls.AtAsync(daemon, mcp, start.AddMinutes(15));
        Assert.Null(await tray.FlyoutAsync());

        await Polls.AtAsync(daemon, mcp, start.AddMinutes(30));

        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());
        var notice = Assert.Single(flyout.GetProperty("decisions").EnumerateArray());
        Assert.Equal("source_unreachable", notice.GetProperty("kind").GetString());
        // The feed's words in the title, its key behind "Details".
        Assert.StartsWith("Azure DevOps pull requests cannot be read since ", notice.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Contains("ado-prs", notice.GetProperty("deepDive").GetString(), StringComparison.Ordinal);
        Assert.Equal(start, notice.GetProperty("since").GetDateTimeOffset());
        Assert.Empty(notice.GetProperty("steps").EnumerateArray());
        Assert.False(string.IsNullOrWhiteSpace(notice.GetProperty("acknowledge").GetString()));
        await tray.ShownAsync(flyout);

        using var answered = await tray.AnswerAsync(notice.GetProperty("id").GetString()!, new { answers = Array.Empty<object>() });

        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        Assert.Null(await tray.FlyoutAsync());
        await Polls.AtAsync(daemon, mcp, start.AddMinutes(45));
        Assert.Null(await tray.FlyoutAsync());
    }

    [Fact]
    public async Task The_digest_lists_an_i_will_tell_you_condition_whose_one_click_it_happened_makes_its_step_due()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnConditions("Review the ADR streams", "PR 7101 is merged"));
        Assert.Null(await tray.FlyoutAsync());

        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());
        Assert.Empty(flyout.GetProperty("decisions").EnumerateArray());
        var question = Assert.Single(flyout.GetProperty("digest").GetProperty("decisions").EnumerateArray());
        Assert.Equal("condition_happened", question.GetProperty("kind").GetString());
        Assert.Contains("PR 7101 is merged", question.GetProperty("title").GetString(), StringComparison.Ordinal);
        var option = Assert.Single(Assert.Single(question.GetProperty("steps").EnumerateArray()).GetProperty("options").EnumerateArray());
        Assert.Equal("it_happened", option.GetProperty("kind").GetString());
        await tray.ShownAsync(flyout);

        using var answered = await tray.AnswerAsync(question.GetProperty("id").GetString()!, new { answers = new[] { new { stepId = steps[0], option = "it_happened" } } });

        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal("due", plan.GetProperty("steps")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task Closing_the_flyout_window_defers_its_decisions_and_is_logged_as_dismissed_in_the_noise_counts()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());
        await tray.ShownAsync(flyout);

        await tray.DismissedAsync(flyout);

        Assert.Equal("deferred", Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("disposition").GetString());
        var window = (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days");
        Assert.Equal((1, 0, 1), (window.GetProperty("flyoutsShown").GetInt32(), window.GetProperty("flyoutsLater").GetInt32(), window.GetProperty("flyoutsDismissed").GetInt32()));
    }

    [Fact]
    public async Task get_status_says_the_meeting_rule_is_inactive_without_a_calendar()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();

        var status = await mcp.CallAsync("get_status");

        Assert.False(status.GetProperty("meetingHoldActive").GetBoolean());
    }

    // ---- Candidates answered from the digest ----

    [Fact]
    public async Task A_candidate_waiting_is_a_card_of_every_digest_until_answered_in_one_click_through_the_tray()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var planId = await ProposedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday.AddDays(1)));
        Assert.Null(await tray.FlyoutAsync());

        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());

        var digest = flyout.GetProperty("digest");
        Assert.Empty(digest.GetProperty("lines").EnumerateArray());
        var card = Assert.Single(digest.GetProperty("candidates").EnumerateArray());
        Assert.Equal((planId, "To review"), (card.GetProperty("id").GetString(), card.GetProperty("title").GetString()));
        Assert.StartsWith("pasted text, ", card.GetProperty("sourceLine").GetString(), StringComparison.Ordinal);
        var step = Assert.Single(card.GetProperty("steps").EnumerateArray());
        Assert.Equal(
            ("Send the retention ADR", "reminder", "on Fri 6 Nov, 09:00"),
            (step.GetProperty("description").GetString(), step.GetProperty("actionLabel").GetString(), step.GetProperty("when").GetString()));
        Assert.Equal(
            ["confirm", "already_done", "not_a_commitment", "duplicate", "other"],
            card.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
        Assert.All(
            card.GetProperty("options").EnumerateArray(),
            o => Assert.True(o.GetProperty("available").GetBoolean() && !string.IsNullOrWhiteSpace(o.GetProperty("label").GetString())));
        Assert.Equal(0, await PresentedAsync(mcp));
        await tray.ShownAsync(flyout);
        Assert.Equal(1, await PresentedAsync(mcp));
        await tray.LaterAsync(flyout);

        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddDays(1));
        var again = Assert.Single(Assert.IsType<JsonElement>(await tray.FlyoutAsync()).GetProperty("digest").GetProperty("candidates").EnumerateArray());
        Assert.Equal(planId, again.GetProperty("id").GetString());
        using var answered = await tray.AnswerCandidateAsync(planId, new { option = "confirm" });

        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        using var plan = JsonDocument.Parse(await answered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal((planId, "confirmed"), (plan.RootElement.GetProperty("id").GetString(), plan.RootElement.GetProperty("status").GetString()));
        Assert.Null(await tray.FlyoutAsync());
    }

    [Theory]
    [InlineData("confirm", "confirmed", "pending")]
    [InlineData("already_done", "confirmed", "done")]
    [InlineData("not_a_commitment", "rejected", "pending")]
    [InlineData("duplicate", "rejected", "pending")]
    [InlineData("other", "rejected", "pending")]
    public async Task Each_answer_of_a_candidates_card_through_the_tray_confirms_or_rejects_it_with_that_reason(string option, string status, string state)
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var planId = await ProposedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday.AddDays(1)));

        using var answered = await tray.AnswerCandidateAsync(planId, new { option });

        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        var detail = await mcp.CallAsync("get_plan", new { planId });
        var plan = detail.GetProperty("plan");
        Assert.Equal((status, state), (plan.GetProperty("status").GetString(), plan.GetProperty("steps")[0].GetProperty("state").GetString()));
        var answer = Assert.Single(detail.GetProperty("history").EnumerateArray(), e => e.GetProperty("kind").GetString() == (status == "confirmed" ? "confirmed" : "rejected"));
        Assert.Equal(option == "confirm" ? null : option, answer.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task A_second_answer_to_a_candidate_gets_already_answered_and_an_answer_its_card_does_not_name_is_a_bad_request()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var planId = await ProposedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));

        using var unknown = await tray.AnswerCandidateAsync(planId, new { option = "maybe" });
        using var none = await tray.AnswerCandidateAsync(planId, new { });
        using var notAnId = await tray.AnswerCandidateAsync("not-a-plan", new { option = "confirm" });
        using var first = await tray.AnswerCandidateAsync(planId, new { option = "not_a_commitment" });
        using var second = await tray.AnswerCandidateAsync(planId, new { option = "confirm" });

        Assert.Equal(
            [HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.OK, HttpStatusCode.Conflict],
            new[] { unknown, none, notAnId, first, second }.Select(r => r.StatusCode));
        Assert.Contains("already answered", await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal("rejected", plan.GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_candidate_answer_route_answers_only_with_the_local_api_token_and_from_a_loopback_origin()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var planId = await ProposedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));
        using var anonymous = daemon.CreateClient();
        using var foreign = daemon.CreateClient();
        foreign.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        var route = new Uri($"/tray/candidates/{planId}/answer", UriKind.Relative);

        using var body = JsonContent.Create(new { option = "confirm" });
        using var withoutToken = await anonymous.PostAsync(route, body, TestContext.Current.CancellationToken);
        using var fromAfar = await foreign.PostAsync(route, body, TestContext.Current.CancellationToken);

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden), (withoutToken.StatusCode, fromAfar.StatusCode));
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal("candidate", plan.GetProperty("status").GetString());
    }

    // ---- Postpone, merging candidates, links ----

    [Fact]
    public async Task A_reminders_card_carries_postpone_with_its_number_box_and_units_and_each_step_its_links()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);

        var decision = Assert.Single(Assert.IsType<JsonElement>(await tray.FlyoutAsync()).GetProperty("decisions").EnumerateArray());

        Assert.Equal(JsonValueKind.Null, decision.GetProperty("sourceUrl").ValueKind);
        var step = Assert.Single(decision.GetProperty("steps").EnumerateArray());
        Assert.Empty(step.GetProperty("links").EnumerateArray());
        var postpone = step.GetProperty("options").EnumerateArray().Single(o => o.GetProperty("kind").GetString() == "postpone");
        Assert.Equal(("Postpone", true), (postpone.GetProperty("label").GetString(), postpone.GetProperty("available").GetBoolean()));
        var box = postpone.GetProperty("postpone");
        Assert.Equal(
            (2, "hours", 1, 99),
            (box.GetProperty("amount").GetInt32(), box.GetProperty("unit").GetString(), box.GetProperty("least").GetInt32(), box.GetProperty("most").GetInt32()));
        Assert.Equal(
            [("hours", "hours"), ("days", "days"), ("months", "months")],
            box.GetProperty("units").EnumerateArray().Select(u => (u.GetProperty("unit").GetString(), u.GetProperty("label").GetString())));
        Assert.All(
            step.GetProperty("options").EnumerateArray().Where(o => o.GetProperty("kind").GetString() != "postpone"),
            o => Assert.Equal(JsonValueKind.Null, o.GetProperty("postpone").ValueKind));
    }

    // An answer the route cannot read, a null one included, is a bad request, and the
    // decision stays as it was.
    [Fact]
    public async Task A_null_answer_through_the_tray_is_a_bad_request_and_the_decision_stays_open()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var decisionId = Assert.Single(Assert.IsType<JsonElement>(await tray.FlyoutAsync()).GetProperty("decisions").EnumerateArray()).GetProperty("id").GetString()!;

        using var response = await tray.AnswerAsync(decisionId, new { answers = new object?[] { null } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal((decisionId, "open"), (decision.GetProperty("id").GetString(), decision.GetProperty("disposition").GetString()));
    }

    [Fact]
    public async Task Postpone_through_the_tray_takes_a_number_from_1_to_99_and_a_unit_and_anything_else_is_a_bad_request()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var decisionId = Assert.Single(Assert.IsType<JsonElement>(await tray.FlyoutAsync()).GetProperty("decisions").EnumerateArray()).GetProperty("id").GetString()!;

        async Task<HttpStatusCode> StatusAsync(object answer)
        {
            using var response = await tray.AnswerAsync(decisionId, new { answers = new[] { answer } });
            return response.StatusCode;
        }

        HttpStatusCode[] refused =
        [
            await StatusAsync(new { stepId = steps[0], option = "postpone" }),
            await StatusAsync(new { stepId = steps[0], option = "postpone", amount = 0, unit = "days" }),
            await StatusAsync(new { stepId = steps[0], option = "postpone", amount = 100, unit = "days" }),
            await StatusAsync(new { stepId = steps[0], option = "postpone", amount = 3, unit = "weeks" }),
            await StatusAsync(new { stepId = steps[0], option = "postpone", amount = 3 }),
        ];
        using var taken = await tray.AnswerAsync(decisionId, new { answers = new[] { new { stepId = steps[0], option = "postpone", amount = 3, unit = "days" } } });

        Assert.All(refused, status => Assert.Equal(HttpStatusCode.BadRequest, status));
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var step = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0];
        Assert.Equal(("due", ThursdayNine.AddDays(3)), (step.GetProperty("state").GetString(), step.GetProperty("nextPromptAt").GetDateTimeOffset()));
    }

    [Fact]
    public async Task Merging_candidates_through_the_tray_answers_the_plan_that_stays_and_refuses_what_cannot_be_merged()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray.Of(daemon);
        var first = await ProposedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));
        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await ProposedAsync(daemon, mcp, Extracted.Manual("Send it to Anna"));
        var third = await ProposedAsync(daemon, mcp, Extracted.Manual("Book the room"));

        using var none = await tray.MergeAsync(new { });
        using var notAnId = await tray.MergeAsync(new { plans = new[] { first, "not-a-plan" } });
        using var one = await tray.MergeAsync(new { plans = new[] { first } });
        using var merged = await tray.MergeAsync(new { plans = new[] { second, first } });
        using var again = await tray.MergeAsync(new { plans = new[] { second, third } });

        Assert.Equal(
            [HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.Conflict, HttpStatusCode.OK, HttpStatusCode.Conflict],
            new[] { none, notAnId, one, merged, again }.Select(r => r.StatusCode));
        using var plan = JsonDocument.Parse(await merged.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(first, plan.RootElement.GetProperty("id").GetString());
        Assert.Equal(
            ["Write the ADR", "Send it to Anna"],
            plan.RootElement.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("description").GetString()));
        Assert.Contains("already answered", await again.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        var gone = (await mcp.CallAsync("get_plan", new { planId = second })).GetProperty("plan");
        Assert.Equal(("rejected", first), (gone.GetProperty("status").GetString(), gone.GetProperty("mergedInto").GetString()));
        Assert.Equal([first, third], (await mcp.CallAsync("list_candidates")).EnumerateArray().Select(c => c.GetProperty("id").GetString()));
    }

    // A candidate from a pasted text, never listed: not yet presented.
    private static async Task<string> ProposedAsync(DaemonFactory daemon, LoomMcp mcp, params ExtractedStep[] steps)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(steps));
        return (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
    }

    private static async Task<int> PresentedAsync(LoomMcp mcp) =>
        (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days").GetProperty("presented").GetInt32();

    private static async Task<(string PlanId, List<string> Steps)> ConfirmedAsync(DaemonFactory daemon, LoomMcp mcp, params ExtractedStep[] steps)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(steps));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        var plan = await mcp.CallAsync("confirm_candidate", new { planId });
        return (planId, [.. plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!)]);
    }

    /// <summary>The tray's side of the tray API: an HTTP client with the local API token.</summary>
    internal sealed class Tray(HttpClient http) : IDisposable
    {
        public static Tray Of(DaemonFactory daemon)
        {
            var http = daemon.CreateClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
            return new Tray(http);
        }

        /// <summary>What must be on screen now, or null when the daemon answers that nothing must.</summary>
        public async Task<JsonElement?> FlyoutAsync()
        {
            using var response = await http.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return null;
            }

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            return json.RootElement.Clone();
        }

        public Task ShownAsync(JsonElement flyout) => ReportAsync("shown", flyout);

        public Task LaterAsync(JsonElement flyout) => ReportAsync("later", flyout);

        public Task DismissedAsync(JsonElement flyout) => ReportAsync("dismissed", flyout);

        public async Task<HttpResponseMessage> AnswerAsync(string decisionId, object body)
        {
            using var content = JsonContent.Create(body);
            return await http.PostAsync(new Uri($"/tray/decisions/{decisionId}/answer", UriKind.Relative), content, TestContext.Current.CancellationToken);
        }

        public async Task<HttpResponseMessage> MergeAsync(object body)
        {
            using var content = JsonContent.Create(body);
            return await http.PostAsync(new Uri("/tray/candidates/merge", UriKind.Relative), content, TestContext.Current.CancellationToken);
        }

        public async Task<HttpResponseMessage> AnswerCandidateAsync(string planId, object body)
        {
            using var content = JsonContent.Create(body);
            return await http.PostAsync(new Uri($"/tray/candidates/{planId}/answer", UriKind.Relative), content, TestContext.Current.CancellationToken);
        }

        public void Dispose() => http.Dispose();

        // The report names what the tray has on screen: the flyout's decisions and, when it shows one, the digest's end and
        // its candidates.
        private async Task ReportAsync(string what, JsonElement flyout)
        {
            var digest = flyout.GetProperty("digest") is { ValueKind: JsonValueKind.Object } shown ? shown : (JsonElement?)null;
            var report = new
            {
                decisions = flyout.GetProperty("decisions").EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToArray(),
                digestUntil = digest?.GetProperty("until").GetString(),
                candidates = digest?.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToArray(),
            };
            using var content = JsonContent.Create(report);
            using var response = await http.PostAsync(new Uri($"/tray/flyout/{what}", UriKind.Relative), content, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
    }
}
