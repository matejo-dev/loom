using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end: an answer through the tray API, a step of the list included, is taken at once and
/// listed in the panel's <c>answered</c> and by the MCP tool <c>list_answers</c>; <c>POST /tray/answers/{id}/undo</c> and
/// the MCP tool <c>undo_answer</c> undo it, a merge included, and refuse, naming the later answer, an undo another answer
/// built on. Every card carries <c>firstSeen</c>, <c>pushes</c>
/// and <c>firstSeenLine</c>; candidates come newest first. The daemon's zone is UTC and its start of day, a digest time,
/// 09:00.
/// </summary>
public sealed class UndoScenarios : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_answer_through_the_tray_is_in_the_panels_answered_and_its_undo_puts_the_step_and_the_card_back()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray(daemon);
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var decisionId = Assert.Single((await FlyoutAsync(tray))!.Value.GetProperty("decisions").EnumerateArray()).GetProperty("id").GetString()!;

        using var answered = await PostAsync(tray, $"/tray/decisions/{decisionId}/answer", new { answers = new[] { new { stepId = steps[0], option = "done" } } });

        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        Assert.Equal("done", await StepStateAsync(mcp, planId));
        var answer = Assert.Single((await PanelAsync(tray)).GetProperty("answered").EnumerateArray());
        Assert.Equal(
            ("decision", decisionId, "Send the retention ADR", "Done", ThursdayNine),
            (answer.GetProperty("card").GetString(), answer.GetProperty("cardId").GetString(), answer.GetProperty("title").GetString(),
                answer.GetProperty("taken").GetString(), answer.GetProperty("at").GetDateTimeOffset()));
        var answerId = answer.GetProperty("id").GetString()!;
        Assert.Equal(answer.GetRawText(), Assert.Single((await mcp.CallAsync("list_answers")).EnumerateArray()).GetRawText());

        using var undone = await PostAsync(tray, $"/tray/answers/{answerId}/undo", null);

        Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
        using var record = JsonDocument.Parse(await undone.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            (answerId, "decision", "done", ThursdayNine),
            (record.RootElement.GetProperty("id").GetString(), record.RootElement.GetProperty("card").GetString(),
                record.RootElement.GetProperty("option").GetString(), record.RootElement.GetProperty("undoneAt").GetDateTimeOffset()));
        Assert.Equal("due", await StepStateAsync(mcp, planId));
        Assert.Contains(decisionId, (await FlyoutAsync(tray))!.Value.GetProperty("decisions").EnumerateArray().Select(d => d.GetProperty("id").GetString()));
        Assert.Empty((await PanelAsync(tray)).GetProperty("answered").EnumerateArray());
        var history = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("history").EnumerateArray().Select(e => e.GetProperty("kind").GetString()).ToList();
        Assert.Equal(["step_done", "answer_undone"], history.TakeLast(2));
    }

    [Fact]
    public async Task The_undo_route_refuses_naming_the_later_answer_until_that_one_is_undone_and_a_bad_id_is_a_bad_request()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray(daemon);
        var planId = await ProposedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));
        using var confirmed = await PostAsync(tray, $"/tray/candidates/{planId}/answer", new { option = "confirm" });
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        var stepId = plan.GetProperty("steps")[0].GetProperty("id").GetString()!;
        var decisionId = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("id").GetString()!;
        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        using var done = await PostAsync(tray, $"/tray/decisions/{decisionId}/answer", new { answers = new[] { new { stepId, option = "done" } } });
        var answered = (await PanelAsync(tray)).GetProperty("answered").EnumerateArray().ToList();
        Assert.Equal(["decision", "candidate"], answered.Select(a => a.GetProperty("card").GetString()));
        var (later, first) = (answered[0].GetProperty("id").GetString()!, answered[1].GetProperty("id").GetString()!);

        using var refused = await PostAsync(tray, $"/tray/answers/{first}/undo", null);
        using var notAnId = await PostAsync(tray, "/tray/answers/not-an-answer/undo", null);
        using var unknown = await PostAsync(tray, $"/tray/answers/{Guid.NewGuid()}/undo", null);

        Assert.Equal(
            [HttpStatusCode.Conflict, HttpStatusCode.BadRequest, HttpStatusCode.Conflict],
            new[] { refused, notAnId, unknown }.Select(r => r.StatusCode));
        var reason = await refused.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Write the ADR", reason, StringComparison.Ordinal);
        Assert.Contains("Done", reason, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", reason, StringComparison.Ordinal);
        Assert.Contains("no answer", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(("confirmed", "done"), (await PlanStatusAsync(mcp, planId), await StepStateAsync(mcp, planId)));

        using var laterUndone = await PostAsync(tray, $"/tray/answers/{later}/undo", null);
        using var firstUndone = await PostAsync(tray, $"/tray/answers/{first}/undo", null);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (laterUndone.StatusCode, firstUndone.StatusCode));
        Assert.Equal(("candidate", "pending"), (await PlanStatusAsync(mcp, planId), await StepStateAsync(mcp, planId)));
        Assert.Contains(planId, (await mcp.CallAsync("list_candidates")).EnumerateArray().Select(c => c.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_step_of_your_list_answered_through_the_tray_is_in_the_panels_answered_and_its_undo_puts_it_back_on_the_list()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray(daemon);
        await Polls.StartedAsync(mcp);
        using var listed = await PostAsync(tray, "/tray/capture", new { text = "Comprare il latte", noReminder = true });
        using var saved = JsonDocument.Parse(await listed.Content.ReadAsStringAsync(Ct));
        var stepId = saved.RootElement.GetProperty("step").GetString()!;
        var planId = saved.RootElement.GetProperty("plan").GetProperty("id").GetString()!;

        using var done = await PostAsync(tray, $"/tray/steps/{stepId}/answer", new { option = "done" });

        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        var panel = await PanelAsync(tray);
        Assert.Empty(panel.GetProperty("list").EnumerateArray());
        var answer = Assert.Single(panel.GetProperty("answered").EnumerateArray());
        Assert.Equal(
            ("step", stepId, "Comprare il latte", "Done"),
            (answer.GetProperty("card").GetString(), answer.GetProperty("cardId").GetString(), answer.GetProperty("title").GetString(), answer.GetProperty("taken").GetString()));

        using var undone = await PostAsync(tray, $"/tray/answers/{answer.GetProperty("id").GetString()}/undo", null);

        Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
        Assert.Equal(stepId, Assert.Single((await PanelAsync(tray)).GetProperty("list").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal("pending", await StepStateAsync(mcp, planId));
    }

    [Fact]
    public async Task The_undo_route_answers_only_with_the_local_api_token_and_from_a_loopback_origin()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray(daemon);
        var planId = await ProposedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));
        using var confirmed = await PostAsync(tray, $"/tray/candidates/{planId}/answer", new { option = "confirm" });
        var answerId = Assert.Single((await PanelAsync(tray)).GetProperty("answered").EnumerateArray()).GetProperty("id").GetString()!;
        using var anonymous = daemon.CreateClient();
        using var foreign = daemon.CreateClient();
        foreign.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        var route = new Uri($"/tray/answers/{answerId}/undo", UriKind.Relative);

        using var withoutToken = await anonymous.PostAsync(route, null, Ct);
        using var fromAfar = await foreign.PostAsync(route, null, Ct);

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden), (withoutToken.StatusCode, fromAfar.StatusCode));
        Assert.Equal("confirmed", await PlanStatusAsync(mcp, planId));
    }

    [Fact]
    public async Task Undo_answer_through_mcp_with_the_id_list_answers_gives_undoes_a_merge_and_a_second_undo_is_a_tool_error()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray(daemon);
        var first = await ProposedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));
        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await ProposedAsync(daemon, mcp, Extracted.Manual("Send it to Anna"));
        await mcp.CallAsync("merge_candidates", new { planIds = new[] { second, first } });
        var answer = Assert.Single((await mcp.CallAsync("list_answers")).EnumerateArray());
        Assert.Equal(
            ("merge", first, "Write the ADR", "Merged"),
            (answer.GetProperty("card").GetString(), answer.GetProperty("cardId").GetString(), answer.GetProperty("title").GetString(), answer.GetProperty("taken").GetString()));
        var answerId = answer.GetProperty("id").GetString()!;

        var undone = await mcp.CallAsync("undo_answer", new { answerId });
        var again = await mcp.CallFailingAsync("undo_answer", new { answerId });

        Assert.Equal((answerId, "merge"), (undone.GetProperty("id").GetString(), undone.GetProperty("option").GetString()));
        Assert.NotEqual(JsonValueKind.Null, undone.GetProperty("undoneAt").ValueKind);
        Assert.Contains("already undone", again, StringComparison.Ordinal);
        Assert.Empty((await mcp.CallAsync("list_answers")).EnumerateArray());
        Assert.Equal([first, second], (await mcp.CallAsync("list_candidates")).EnumerateArray().Select(c => c.GetProperty("id").GetString()));
        var stays = (await mcp.CallAsync("get_plan", new { planId = first })).GetProperty("plan");
        Assert.Equal(["Write the ADR"], stays.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("description").GetString()));
        var merged = (await mcp.CallAsync("get_plan", new { planId = second })).GetProperty("plan");
        Assert.Equal(("candidate", JsonValueKind.Null), (merged.GetProperty("status").GetString(), merged.GetProperty("mergedInto").ValueKind));
    }

    [Fact]
    public async Task A_flyout_keeps_its_answered_card_with_its_answer_id_while_another_is_to_answer_and_answers_no_content_after_the_last()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray(daemon);
        var (_, first) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the minutes", Thursday));
        var (_, second) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Book the retro", Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var shown = (await FlyoutAsync(tray))!.Value;
        await ReportShownAsync(tray, shown);
        var ids = shown.GetProperty("decisions").EnumerateArray().ToDictionary(d => d.GetProperty("steps")[0].GetProperty("id").GetString()!, d => d.GetProperty("id").GetString()!);

        using var one = await PostAsync(tray, $"/tray/decisions/{ids[first[0]]}/answer", new { answers = new[] { new { stepId = first[0], option = "done" } } });

        var flyout = (await FlyoutAsync(tray))!.Value;
        Assert.Equal([ids[second[0]]], flyout.GetProperty("decisions").EnumerateArray().Select(d => d.GetProperty("id").GetString()));
        var answered = Assert.Single(flyout.GetProperty("answered").EnumerateArray());
        Assert.Equal((ids[first[0]], "Done"), (answered.GetProperty("cardId").GetString(), answered.GetProperty("taken").GetString()));
        Assert.False(string.IsNullOrEmpty(answered.GetProperty("id").GetString()));

        using var two = await PostAsync(tray, $"/tray/decisions/{ids[second[0]]}/answer", new { answers = new[] { new { stepId = second[0], option = "drop" } } });

        Assert.Null(await FlyoutAsync(tray));
    }

    [Fact]
    public async Task Every_card_of_the_panel_and_the_digest_carries_first_seen_and_pushes_and_candidates_come_newest_first()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Tray(daemon);
        var first = await ProposedAsync(daemon, mcp, Extracted.Manual("Write the ADR"));
        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await ProposedAsync(daemon, mcp, Extracted.Manual("Send it to Anna"));

        var candidates = (await PanelAsync(tray)).GetProperty("candidates").EnumerateArray().ToList();
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var digest = (await FlyoutAsync(tray))!.Value.GetProperty("digest").GetProperty("candidates").EnumerateArray().ToList();

        foreach (var cards in new[] { candidates, digest })
        {
            Assert.Equal([second, first], cards.Select(c => c.GetProperty("id").GetString()));
            Assert.Equal(
                [
                    (new DateTimeOffset(2026, 11, 4, 9, 31, 0, TimeSpan.Zero), 0, "first seen Wed 4 Nov, 09:31"),
                    (new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero), 0, "first seen Wed 4 Nov, 09:30"),
                ],
                cards.Select(c => (c.GetProperty("firstSeen").GetDateTimeOffset(), c.GetProperty("pushes").GetInt32(), c.GetProperty("firstSeenLine").GetString())));
        }
    }

    private static HttpClient Tray(DaemonFactory daemon)
    {
        var http = daemon.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string path, object? body) =>
        http.PostAsync(new Uri(path, UriKind.Relative), body is null ? null : JsonContent.Create(body), Ct);

    private static async Task<JsonElement?> FlyoutAsync(HttpClient http)
    {
        using var response = await http.GetAsync(new Uri("/tray/flyout", UriKind.Relative), Ct);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.Clone();
    }

    private static async Task<JsonElement> PanelAsync(HttpClient http)
    {
        using var response = await http.GetAsync(new Uri("/tray/panel", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.Clone();
    }

    // The tray's report of the flyout it shows: its decisions and, when it shows one, the digest's end and candidates.
    private static async Task ReportShownAsync(HttpClient http, JsonElement flyout)
    {
        var digest = flyout.GetProperty("digest");
        using var response = await PostAsync(http, "/tray/flyout/shown", new
        {
            decisions = flyout.GetProperty("decisions").EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToArray(),
            digestUntil = digest.ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : digest.GetProperty("until").GetDateTimeOffset(),
        });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task<string> PlanStatusAsync(LoomMcp mcp, string planId) =>
        (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("status").GetString()!;

    private static async Task<string> StepStateAsync(LoomMcp mcp, string planId) =>
        (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("state").GetString()!;

    // A candidate from a pasted text, never listed.
    private static async Task<string> ProposedAsync(DaemonFactory daemon, LoomMcp mcp, params ExtractedStep[] steps)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(steps));
        return (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
    }

    private static async Task<(string PlanId, List<string> Steps)> ConfirmedAsync(DaemonFactory daemon, LoomMcp mcp, params ExtractedStep[] steps)
    {
        var planId = await ProposedAsync(daemon, mcp, steps);
        var plan = await mcp.CallAsync("confirm_candidate", new { planId });
        return (planId, [.. plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!)]);
    }
}
