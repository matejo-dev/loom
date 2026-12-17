using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The panel's *Your list* through the daemon in memory: <c>GET /tray/panel</c>
/// lists every step waiting in the confirmed plans, the lines written down and the steps of extracted plans alike, in the
/// list's order, each with when it reminds (<c>when</c>), its source line, its image and "Done" and "Drop"; a candidate's
/// steps are not on it. <c>POST /tray/steps/{id}/answer</c> drops a step of an extracted plan as MCP's <c>drop_step</c> does,
/// recorded as an answer. The daemon's zone is UTC, its day starts at 09:00, and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class YourListScenarios : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_panel_lists_every_step_waiting_in_order_with_when_it_reminds_where_it_comes_from_its_image_and_done_and_drop()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await Polls.StartedAsync(mcp);
        var monday = await CaptureAsync(tray, new { text = "Rispondere a Luca sul layout", quick = "monday", image = new { mediaType = "image/png", data = TestImages.Base64(TestImages.Png) } });
        var milk = await CaptureAsync(tray, new { text = "Comprare il latte", noReminder = true });
        var steps = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday), Extracted.AfterPrevious("Book the review"));
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Write the ADR", Thursday)));
        await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") });
        var image = Assert.Single((await mcp.CallAsync("get_plan", new { planId = monday.Plan })).GetProperty("images").EnumerateArray()).GetProperty("id").GetString();

        var list = (await PanelAsync(tray)).GetProperty("list").EnumerateArray().ToList();

        Assert.Equal(
            [
                (steps[0], "Send the retention ADR", "Thu 5 Nov, 09:00", "pasted text, Wed 4 Nov, 09:30"),
                (monday.Step, "Rispondere a Luca sul layout", "Mon 9 Nov, 09:00", "private item, Wed 4 Nov, 09:30"),
                (steps[1], "Book the review", "after: Send the retention ADR", "pasted text, Wed 4 Nov, 09:30"),
                (milk.Step, "Comprare il latte", "no reminder", "private item, Wed 4 Nov, 09:30"),
            ],
            list.Select(i => (
                i.GetProperty("id").GetString()!,
                i.GetProperty("description").GetString()!,
                i.GetProperty("when").GetString()!,
                i.GetProperty("sourceLine").GetString()!)));
        Assert.Equal([null, image, null, null], list.Select(i => i.TryGetProperty("image", out var id) ? id.GetString() : null));
        Assert.All(list, i => Assert.Equal(
            [("done", "Done"), ("drop", "Drop")],
            i.GetProperty("options").EnumerateArray().Select(o => (o.GetProperty("kind").GetString(), o.GetProperty("label").GetString()))));
    }

    [Fact]
    public async Task Drop_on_a_step_of_an_extracted_plan_drops_it_as_drop_step_does_and_is_an_answer_whose_undo_puts_it_back_on_the_list()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        var steps = await ConfirmedAsync(daemon, mcp, Extracted.OnDate("Send the retention ADR", Thursday));
        Assert.Equal(steps[0], Assert.Single((await PanelAsync(tray)).GetProperty("list").EnumerateArray()).GetProperty("id").GetString());

        using var dropped = await PostAsync(tray, $"/tray/steps/{steps[0]}/answer", new { option = "drop" });

        Assert.Equal(HttpStatusCode.OK, dropped.StatusCode);
        var planId = (await mcp.CallAsync("list_plans")).EnumerateArray().Single().GetProperty("id").GetString();
        var detail = await mcp.CallAsync("get_plan", new { planId });
        Assert.Equal("dropped", detail.GetProperty("plan").GetProperty("steps")[0].GetProperty("state").GetString());
        Assert.Equal("step_dropped", detail.GetProperty("history").EnumerateArray().Last().GetProperty("kind").GetString());
        var panel = await PanelAsync(tray);
        Assert.Empty(panel.GetProperty("list").EnumerateArray());
        var answer = Assert.Single(panel.GetProperty("answered").EnumerateArray());
        Assert.Equal(("step", steps[0], "Drop"), (answer.GetProperty("card").GetString(), answer.GetProperty("cardId").GetString(), answer.GetProperty("taken").GetString()));

        using var undone = await PostAsync(tray, $"/tray/answers/{answer.GetProperty("id").GetString()}/undo", null);

        Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
        Assert.Equal(steps[0], Assert.Single((await PanelAsync(tray)).GetProperty("list").EnumerateArray()).GetProperty("id").GetString());
    }

    private sealed record Saved(string Plan, string Step);

    // A line written down through the box's route, as the panel sends it.
    private static async Task<Saved> CaptureAsync(HttpClient tray, object body)
    {
        using var response = await PostAsync(tray, "/tray/capture", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return new(json.RootElement.GetProperty("plan").GetProperty("id").GetString()!, json.RootElement.GetProperty("step").GetString()!);
    }

    // A pasted text the extraction reads as the given steps, confirmed through MCP; returns its step ids in order.
    private static async Task<List<string>> ConfirmedAsync(DaemonFactory daemon, LoomMcp mcp, params Loom.Core.Extraction.ExtractedStep[] steps)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(steps));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        var plan = await mcp.CallAsync("confirm_candidate", new { planId });
        return [.. plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!)];
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string route, object? body) =>
        http.PostAsync(new Uri(route, UriKind.Relative), body is null ? null : JsonContent.Create(body), Ct);

    private static async Task<JsonElement> PanelAsync(HttpClient tray)
    {
        using var panel = JsonDocument.Parse(await tray.GetStringAsync(new Uri("/tray/panel", UriKind.Relative), Ct));
        return panel.RootElement.Clone();
    }

    private static HttpClient Bearer(DaemonFactory daemon)
    {
        var http = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }
}
