using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Host;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Writing something down in one line through the daemon in memory: the box's routes
/// <c>POST /tray/capture/preview</c> and <c>POST /tray/capture</c>, the list's and "Undo"'s <c>POST /tray/steps/{id}/answer</c>,
/// the MCP tool <c>capture</c>, and the terminal's <c>Loom.Host add</c>. The daemon's zone is UTC, its day starts at 09:00,
/// and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class CaptureScenarios : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_preview_route_answers_the_reading_the_links_and_the_quick_times_and_writes_nothing()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using var response = await PostAsync(tray, "/tray/capture/preview", new { text = "Call Luca tomorrow at 10" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var preview = json.RootElement;
        Assert.Equal("reminds you Thu 5 Nov, 10:00", preview.GetProperty("reading").GetString());
        Assert.Empty(preview.GetProperty("links").EnumerateArray());
        Assert.Equal(
            [
                ("this_afternoon", "This afternoon", T0.Date.AddHours(14), "Wed 4 Nov, 14:00"),
                ("tomorrow", "Tomorrow", T0.Date.AddDays(1).AddHours(9), "Thu 5 Nov, 09:00"),
                ("monday", "Monday", T0.Date.AddDays(5).AddHours(9), "Mon 9 Nov, 09:00"),
                ("in_a_week", "In a week", T0.Date.AddDays(7).AddHours(9), "Wed 11 Nov, 09:00"),
            ],
            preview.GetProperty("quickTimes").EnumerateArray().Select(q => (
                q.GetProperty("quick").GetString(),
                q.GetProperty("label").GetString(),
                q.GetProperty("at").GetDateTimeOffset().UtcDateTime,
                q.GetProperty("when").GetString())));
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("quick").ValueKind);
        Assert.True(preview.GetProperty("saveable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("noReminder").ValueKind);
        Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());
        Assert.Empty((await mcp.CallAsync("list_excerpts")).EnumerateArray());
    }

    [Fact]
    public async Task The_capture_route_saves_the_line_as_a_private_item_and_answers_its_step_and_reading()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using var response = await PostAsync(tray, "/tray/capture", new { text = "Comprare il latte", quick = "tomorrow" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var captured = json.RootElement;
        Assert.Equal("reminds you Thu 5 Nov, 09:00", captured.GetProperty("reading").GetString());
        var plan = captured.GetProperty("plan");
        Assert.True(plan.GetProperty("private").GetBoolean());
        var step = Assert.Single(plan.GetProperty("steps").EnumerateArray());
        Assert.Equal(captured.GetProperty("step").GetString(), step.GetProperty("id").GetString());
        Assert.Equal(("Comprare il latte", "remind"), (step.GetProperty("description").GetString(), step.GetProperty("action").GetString()));
        var listed = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
        Assert.Equal(plan.GetProperty("id").GetString(), listed.GetProperty("id").GetString());
        Assert.Empty(daemon.Extraction.Requests);
    }

    [Theory]
    [InlineData("/tray/capture/preview", """{}""", HttpStatusCode.BadRequest)]
    [InlineData("/tray/capture", """{"quick": "tomorrow"}""", HttpStatusCode.BadRequest)]
    [InlineData("/tray/capture", """{"text": "Comprare il latte", "quick": "tonight"}""", HttpStatusCode.BadRequest)]
    [InlineData("/tray/capture/preview", """{"text": "   "}""", HttpStatusCode.Conflict)]
    [InlineData("/tray/capture", """{"text": "Comprare il latte domani", "noReminder": true}""", HttpStatusCode.Conflict)]
    public async Task A_body_with_no_line_or_an_unknown_quick_time_is_a_400_and_a_line_the_core_refuses_a_409_with_its_reason(
        string route, string body, HttpStatusCode status)
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using var response = await tray.PostAsync(new Uri(route, UriKind.Relative), new StringContent(body, MediaTypeHeaderValue.Parse("application/json")), Ct);

        Assert.Equal(status, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("detail").GetString()));
        Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());
    }

    [Fact]
    public async Task Asked_for_a_date_a_line_with_none_is_refused_kept_on_the_list_with_no_reminder_listed_in_the_panel_and_closed_there()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { [DaemonSettings.NoDateKey] = "ask" });
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using (var refused = await PostAsync(tray, "/tray/capture", new { text = "Comprare il latte" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        }

        using var listed = await PostAsync(tray, "/tray/capture", new { text = "Comprare il latte", noReminder = true });
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        using var saved = JsonDocument.Parse(await listed.Content.ReadAsStringAsync(Ct));
        Assert.Equal("no date: on your list", saved.RootElement.GetProperty("reading").GetString());
        var stepId = saved.RootElement.GetProperty("step").GetString()!;

        var item = Assert.Single((await PanelAsync(tray)).GetProperty("list").EnumerateArray());
        Assert.Equal((stepId, "Comprare il latte"), (item.GetProperty("id").GetString(), item.GetProperty("description").GetString()));
        Assert.Equal(
            [("done", "Done"), ("drop", "Drop")],
            item.GetProperty("options").EnumerateArray().Select(o => (o.GetProperty("kind").GetString(), o.GetProperty("label").GetString())));

        using var done = await PostAsync(tray, $"/tray/steps/{stepId}/answer", new { option = "done" });

        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Empty((await PanelAsync(tray)).GetProperty("list").EnumerateArray());
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
    }

    [Fact]
    public async Task Undo_through_the_step_route_drops_the_step_just_saved_and_withdraws_its_question()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        using var saved = JsonDocument.Parse(await (await PostAsync(tray, "/tray/capture", new { text = "Comprare il latte" })).Content.ReadAsStringAsync(Ct));
        var stepId = saved.RootElement.GetProperty("step").GetString()!;
        var planId = saved.RootElement.GetProperty("plan").GetProperty("id").GetString()!;
        Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());

        using var undone = await PostAsync(tray, $"/tray/steps/{stepId}/answer", new { option = "drop" });

        Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal("dropped", plan.GetProperty("steps")[0].GetProperty("state").GetString());
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
    }

    [Fact]
    public async Task The_boxs_undo_says_so_and_is_not_an_answer_while_a_step_of_the_list_dropped_is_one()
    {
        // The capture box's "Undo" is not an answer: it is never recorded
        // and never in the panel's answered nor in list_answers; "Drop" on a step of the list is an answer.
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        using var saved = JsonDocument.Parse(await (await PostAsync(tray, "/tray/capture", new { text = "Comprare il latte" })).Content.ReadAsStringAsync(Ct));
        var stepId = saved.RootElement.GetProperty("step").GetString()!;
        var planId = saved.RootElement.GetProperty("plan").GetProperty("id").GetString()!;
        using var listed = JsonDocument.Parse(await (await PostAsync(tray, "/tray/capture", new { text = "Chiamare Anna", noReminder = true })).Content.ReadAsStringAsync(Ct));
        var listedStep = listed.RootElement.GetProperty("step").GetString()!;

        using var notDrop = await PostAsync(tray, $"/tray/steps/{stepId}/answer", new { option = "done", undoCapture = true });
        using var undone = await PostAsync(tray, $"/tray/steps/{stepId}/answer", new { option = "drop", undoCapture = true });

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.OK), (notDrop.StatusCode, undone.StatusCode));
        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal("dropped", plan.GetProperty("steps")[0].GetProperty("state").GetString());
        Assert.Empty((await PanelAsync(tray)).GetProperty("answered").EnumerateArray());
        Assert.Empty((await mcp.CallAsync("list_answers")).EnumerateArray());

        using var dropped = await PostAsync(tray, $"/tray/steps/{listedStep}/answer", new { option = "drop" });

        Assert.Equal(HttpStatusCode.OK, dropped.StatusCode);
        var answer = Assert.Single((await mcp.CallAsync("list_answers")).EnumerateArray());
        Assert.Equal((listedStep, "Drop"), (answer.GetProperty("cardId").GetString(), answer.GetProperty("taken").GetString()));
    }

    [Theory]
    [InlineData("b0000000-0000-4000-8000-000000000001", """{"option": "postpone"}""", HttpStatusCode.BadRequest)]
    [InlineData("b0000000-0000-4000-8000-000000000001", """{}""", HttpStatusCode.BadRequest)]
    [InlineData("not-a-step", """{"option": "done"}""", HttpStatusCode.BadRequest)]
    [InlineData("b0000000-0000-4000-8000-000000000001", """{"option": "done"}""", HttpStatusCode.Conflict)]
    public async Task A_step_is_answered_done_or_drop_only_and_an_unknown_step_is_refused(string step, string body, HttpStatusCode status)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Bearer(daemon);

        using var response = await tray.PostAsync(
            new Uri($"/tray/steps/{step}/answer", UriKind.Relative), new StringContent(body, MediaTypeHeaderValue.Parse("application/json")), Ct);

        Assert.Equal(status, response.StatusCode);
    }

    [Fact]
    public async Task The_mcp_tool_capture_writes_a_line_down_and_refuses_an_empty_one()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();

        var captured = await mcp.CallAsync("capture", new { text = "Comprare il latte", quick = "monday" });
        var refused = await mcp.CallFailingAsync("capture", new { text = " " });

        Assert.Equal("reminds you Mon 9 Nov, 09:00", captured.GetProperty("reading").GetString());
        var trigger = Assert.Single(captured.GetProperty("plan").GetProperty("steps")[0].GetProperty("triggers").EnumerateArray());
        Assert.Equal(T0.Date.AddDays(5).AddHours(9), trigger.GetProperty("at").GetDateTimeOffset().UtcDateTime);
        Assert.False(string.IsNullOrWhiteSpace(refused));
    }

    // ---- Loom.Host add ----

    [Fact]
    public async Task Loom_add_writes_the_line_down_through_the_daemon_and_prints_what_it_read()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = Browser(daemon);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await new TerminalCapture(http).AddAsync(Configuration(daemon), "Call Luca tomorrow at 10", false, output, error, Ct);

        Assert.True(exit == 0, $"exit {exit}: {error}");
        Assert.Contains("Saved: reminds you Thu 5 Nov, 10:00", output.ToString(), StringComparison.Ordinal);
        var plan = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
        Assert.Equal("Call Luca tomorrow at 10", plan.GetProperty("steps")[0].GetProperty("description").GetString());
    }

    [Fact]
    public async Task Loom_add_with_preview_only_prints_the_reading_and_saves_nothing()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = Browser(daemon);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await new TerminalCapture(http).AddAsync(Configuration(daemon), "Call Luca tomorrow at 10", true, output, error, Ct);

        Assert.True(exit == 0, $"exit {exit}: {error}");
        Assert.Contains("reminds you Thu 5 Nov, 10:00", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Saved", output.ToString(), StringComparison.Ordinal);
        Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());
    }

    [Fact]
    public async Task Loom_add_prints_the_daemons_reason_and_exits_1_when_the_line_is_refused()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { [DaemonSettings.NoDateKey] = "ask" });
        await using var mcp = await daemon.ConnectAsync();
        using var http = Browser(daemon);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await new TerminalCapture(http).AddAsync(Configuration(daemon), "Comprare il latte", false, output, error, Ct);

        Assert.Equal(1, exit);
        Assert.False(string.IsNullOrWhiteSpace(error.ToString()));
        Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());
    }

    [Fact]
    public async Task Loom_add_says_loom_is_not_running_and_exits_1_when_the_daemon_never_wrote_its_token()
    {
        var configDir = Path.Combine(_root.Path, "never-started");
        using var http = new HttpClient();
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await new TerminalCapture(http).AddAsync(
            PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={configDir}"]), "Comprare il latte", false, output, error, Ct);

        Assert.Equal(1, exit);
        Assert.Contains(PanelOpener.NotRunning, error.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(configDir), "loom add wrote a configuration folder");
    }

    [Fact]
    public async Task Loom_add_with_no_line_prints_the_usage_and_exits_2()
    {
        using var http = new HttpClient();
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await new TerminalCapture(http).AddAsync(
            PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={Path.Combine(_root.Path, "none")}"]), "  ", false, output, error, Ct);

        Assert.Equal(LoomVerbs.UsageExitCode, exit);
        Assert.Contains("add", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "Call Luca tomorrow" }, "Call Luca tomorrow", false, new string[0])]
    [InlineData(new[] { "Call", "Luca", "tomorrow" }, "Call Luca tomorrow", false, new string[0])]
    [InlineData(new[] { "--preview", "Call Luca tomorrow" }, "Call Luca tomorrow", true, new string[0])]
    [InlineData(new[] { "Call Luca tomorrow", "--Port=47900", "--preview" }, "Call Luca tomorrow", true, new[] { "--Port=47900" })]
    [InlineData(new string[0], "", false, new string[0])]
    public void The_arguments_of_add_are_the_line_preview_and_the_daemons_configuration(string[] args, string line, bool preview, string[] settings)
    {
        var parsed = TerminalCapture.Arguments(args);

        Assert.Equal((line, preview), (parsed.Line, parsed.Preview));
        Assert.Equal(settings, parsed.Settings);
    }

    [Fact]
    public void Add_is_a_verb()
    {
        Assert.Equal(LoomVerbs.Add, LoomVerbs.Of(["add", "Call Luca tomorrow"]));
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string route, object body) =>
        http.PostAsync(new Uri(route, UriKind.Relative), JsonContent.Create(body), Ct);

    private static async Task<JsonElement> PanelAsync(HttpClient tray)
    {
        using var panel = JsonDocument.Parse(await tray.GetStringAsync(new Uri("/tray/panel", UriKind.Relative), Ct));
        return panel.RootElement.Clone();
    }

    // The configuration loom add reads: the daemon's folder and the in-memory server's port (80).
    private static Microsoft.Extensions.Configuration.IConfiguration Configuration(DaemonFactory daemon)
    {
        _ = daemon.Token;
        return PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={daemon.ConfigDir}", "--Port=80"]);
    }

    private static HttpClient Browser(DaemonFactory daemon) =>
        daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    private static HttpClient Bearer(DaemonFactory daemon)
    {
        var http = Browser(daemon);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }
}
