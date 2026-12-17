using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Host;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// An image pasted into the capture box through the daemon in memory:
/// <c>POST /tray/capture</c> takes it as base64 in its JSON, <c>image: {mediaType, data}</c>, and saves the line and the
/// image or neither; <c>GET /tray/images/{id}</c> returns its bytes with their media type and <c>Cache-Control: no-store</c>
/// under the tray routes' rules (the token or the panel's cookie, the daemon's own <c>Host</c> and <c>Origin</c>, one
/// owner's images only); each poll deletes the file of an image whose step has been done or dropped for longer than
/// <c>Capture:ImageDaysKept</c> days, a setting of the panel applied at once, keeping its row and writing "image deleted" in
/// the plan's history; <c>get_plan</c> says a step has an image, never its bytes; MCP's <c>capture</c> and <c>loom add</c>
/// take none. The daemon's zone is UTC, its day starts at 09:00, and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class ImageScenarios : IDisposable
{
    private const string DaysKeptKey = "Capture:ImageDaysKept";
    private const string EmptyLine = "The line is empty; there is nothing to write down. Nothing was saved.";
    private const string NotAnImage = "The image is neither a PNG nor a JPEG, so it is not kept. Nothing was saved.";
    private const string TooLarge = "The image is larger than 10 MB, so it is not kept. Nothing was saved.";

    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string ImagesFolder(DaemonFactory daemon) => Path.Combine(daemon.DataDir, "images");

    private static string[] ImageFiles(DaemonFactory daemon) =>
        Directory.Exists(ImagesFolder(daemon)) ? Directory.GetFiles(ImagesFolder(daemon)) : [];

    [Fact]
    public async Task A_line_with_an_image_is_saved_with_it_and_the_image_route_returns_its_bytes_as_received_with_their_type_and_no_store()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);

        var image = await ImageOfAsync(mcp, captured);
        Assert.Equal(
            (captured.Step, "png", TestImages.Png.Length, JsonValueKind.Null),
            (image.GetProperty("step").GetString(), image.GetProperty("mediaType").GetString(), image.GetProperty("size").GetInt32(),
                image.GetProperty("deletedAt").ValueKind));
        Assert.Equal(T0, image.GetProperty("receivedAt").GetDateTimeOffset());
        var id = image.GetProperty("id").GetString()!;
        using var response = await tray.GetAsync(new Uri($"/tray/images/{id}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(TestImages.Png, await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal([Path.Combine(ImagesFolder(daemon), id + ".png")], ImageFiles(daemon));
        Assert.Empty(daemon.Extraction.Requests);
    }

    [Fact]
    public async Task Get_plan_says_a_step_has_an_image_never_its_bytes()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);

        var detail = await mcp.CallAsync("get_plan", new { planId = captured.Plan });

        var image = Assert.Single(detail.GetProperty("images").EnumerateArray());
        Assert.Equal(
            ["deletedAt", "id", "mediaType", "receivedAt", "size", "step"],
            image.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(TestImages.Base64(TestImages.Png), detail.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_bytes_decide_what_the_image_is_whatever_media_type_the_box_declares()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Jpeg, noReminder: true, declared: "image/png");

        var id = (await ImageOfAsync(mcp, captured)).GetProperty("id").GetString()!;
        using var response = await tray.GetAsync(new Uri($"/tray/images/{id}", UriKind.Relative), Ct);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal([Path.Combine(ImagesFolder(daemon), id + ".jpg")], ImageFiles(daemon));
    }

    [Fact]
    public async Task An_image_of_ten_megabytes_is_taken_through_the_route()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.PngOfSize(10 * 1024 * 1024), noReminder: true);

        Assert.Equal(10 * 1024 * 1024, (await ImageOfAsync(mcp, captured)).GetProperty("size").GetInt32());
    }

    [Theory]
    [InlineData("", "png", HttpStatusCode.Conflict, EmptyLine)]
    [InlineData("   ", "png", HttpStatusCode.Conflict, EmptyLine)]
    [InlineData("Comprare il latte", "gif", HttpStatusCode.Conflict, NotAnImage)]
    [InlineData("Comprare il latte", "too large", HttpStatusCode.Conflict, TooLarge)]
    [InlineData("Comprare il latte", "not base64", HttpStatusCode.BadRequest, null)]
    [InlineData("Comprare il latte", "no data", HttpStatusCode.BadRequest, null)]
    public async Task A_line_or_an_image_the_daemon_refuses_saves_neither_the_line_nor_the_image(
        string text, string image, HttpStatusCode status, string? reason)
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        JsonObject sent = image switch
        {
            "png" => new() { ["mediaType"] = "image/png", ["data"] = TestImages.Base64(TestImages.Png) },
            "gif" => new() { ["mediaType"] = "image/gif", ["data"] = TestImages.Base64(TestImages.Gif) },
            "too large" => new() { ["mediaType"] = "image/png", ["data"] = TestImages.Base64(TestImages.PngOfSize((10 * 1024 * 1024) + 1)) },
            "not base64" => new() { ["mediaType"] = "image/png", ["data"] = "this is not base64!" },
            _ => new() { ["mediaType"] = "image/png" },
        };

        using var response = await PostJsonAsync(tray, "/tray/capture", new JsonObject { ["text"] = text, ["image"] = sent });

        Assert.Equal(status, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var detail = problem.RootElement.GetProperty("detail").GetString();
        if (reason is null)
        {
            Assert.False(string.IsNullOrWhiteSpace(detail));
        }
        else
        {
            Assert.Equal(reason, detail);
        }

        Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());
        Assert.Empty((await mcp.CallAsync("list_excerpts")).EnumerateArray());
        Assert.Empty(ImageFiles(daemon));
    }

    [Fact]
    public async Task The_image_route_answers_the_token_or_the_panels_cookie_on_the_daemons_own_host_and_origin_only()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);
        var id = (await ImageOfAsync(mcp, captured)).GetProperty("id").GetString()!;
        var route = new Uri($"/tray/images/{id}", UriKind.Relative);
        using var anonymous = Browser(daemon);
        using var foreign = Bearer(daemon);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var panel = await SignedInAsync(daemon);

        using var withoutToken = await anonymous.GetAsync(route, Ct);
        using var fromAfar = await foreign.GetAsync(route, Ct);
        using var rebound = await tray.GetAsync(new Uri($"http://rebound.example/tray/images/{id}"), Ct);
        using var withCookie = await panel.GetAsync(route, Ct);

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.OK),
            (withoutToken.StatusCode, fromAfar.StatusCode, rebound.StatusCode, withCookie.StatusCode));
        Assert.Equal(TestImages.Png, await withCookie.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("no-store", withCookie.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task An_unknown_image_is_not_found_a_malformed_id_is_a_400_and_another_owners_image_is_not_found()
    {
        string id;
        using (var daemon = new DaemonFactory(_root.Path))
        {
            await using var mcp = await daemon.ConnectAsync();
            using var tray = Bearer(daemon);
            var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);
            id = (await ImageOfAsync(mcp, captured)).GetProperty("id").GetString()!;

            using var unknown = await tray.GetAsync(new Uri("/tray/images/c0000000-0000-4000-8000-000000000001", UriKind.Relative), Ct);
            using var malformed = await tray.GetAsync(new Uri("/tray/images/not-an-image", UriKind.Relative), Ct);

            Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.BadRequest), (unknown.StatusCode, malformed.StatusCode));
        }

        using var anna = new DaemonFactory(_root.Path, owner: "anna");
        using var annas = Bearer(anna);

        using var other = await annas.GetAsync(new Uri($"/tray/images/{id}", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public async Task Two_days_after_its_step_is_done_the_poll_deletes_the_file_keeps_the_row_and_writes_image_deleted()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await Polls.StartedAsync(mcp);
        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);
        var id = (await ImageOfAsync(mcp, captured)).GetProperty("id").GetString()!;
        await AnswerStepAsync(tray, captured.Step, "done");

        await Polls.AtAsync(daemon, mcp, T0.AddDays(2));
        Assert.Equal(HttpStatusCode.OK, await StatusOfImageAsync(tray, id));

        var deletedAt = T0.AddDays(2).AddMinutes(15);
        await Polls.AtAsync(daemon, mcp, deletedAt);

        Assert.Equal(HttpStatusCode.NotFound, await StatusOfImageAsync(tray, id));
        Assert.Empty(ImageFiles(daemon));
        var detail = await mcp.CallAsync("get_plan", new { planId = captured.Plan });
        var image = Assert.Single(detail.GetProperty("images").EnumerateArray());
        Assert.Equal((id, deletedAt), (image.GetProperty("id").GetString(), image.GetProperty("deletedAt").GetDateTimeOffset()));
        var deleted = Assert.Single(detail.GetProperty("history").EnumerateArray(), e => e.GetProperty("kind").GetString() == "image_deleted");
        Assert.Equal((deletedAt, captured.Step), (deleted.GetProperty("at").GetDateTimeOffset(), deleted.GetProperty("step").GetString()));
    }

    [Fact]
    public async Task A_step_answered_done_then_undone_starts_its_count_again_from_its_next_done()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await Polls.StartedAsync(mcp);
        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);
        var id = (await ImageOfAsync(mcp, captured)).GetProperty("id").GetString()!;
        await AnswerStepAsync(tray, captured.Step, "done");
        var answer = Assert.Single((await mcp.CallAsync("list_answers")).EnumerateArray()).GetProperty("id").GetString()!;
        using (var undone = await PostJsonAsync(tray, $"/tray/answers/{answer}/undo", null))
        {
            Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
        }

        var again = new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);
        await Polls.AtAsync(daemon, mcp, again);
        await AnswerStepAsync(tray, captured.Step, "done");

        await Polls.AtAsync(daemon, mcp, T0.AddDays(2).AddMinutes(15));
        Assert.Equal(HttpStatusCode.OK, await StatusOfImageAsync(tray, id));

        await Polls.AtAsync(daemon, mcp, again.AddDays(2).AddMinutes(15));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOfImageAsync(tray, id));
    }

    [Fact]
    public async Task The_days_an_image_is_kept_are_a_setting_of_the_panel_from_1_to_30_2_by_default_that_applies_at_once()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Bearer(daemon);

        var setting = Setting(await ReadSettingsAsync(tray), DaysKeptKey);
        Assert.Equal(
            ("number", "2", "default", "now", "Applies at once", false),
            (setting.GetProperty("kind").GetString(), setting.GetProperty("value").GetString(), setting.GetProperty("source").GetString(),
                setting.GetProperty("applies").GetString(), setting.GetProperty("appliesLabel").GetString(), setting.GetProperty("readOnly").GetBoolean()));
        Assert.False(string.IsNullOrWhiteSpace(setting.GetProperty("label").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(setting.GetProperty("help").GetString()));

        foreach (var bad in new[] { "0", "31", "two", "1.5" })
        {
            using var refused = await PutSettingsAsync(tray, new() { [DaysKeptKey] = bad });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var reason = (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("reasons").EnumerateArray()
                .Single(r => r.GetProperty("key").GetString() == DaysKeptKey).GetProperty("reason").GetString();
            Assert.Contains("1 to 30", reason, StringComparison.Ordinal);
        }

        using (var taken = await PutSettingsAsync(tray, new() { [DaysKeptKey] = "7" }))
        {
            Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        }

        var read = await ReadSettingsAsync(tray);
        var saved = Setting(read, DaysKeptKey);
        Assert.Equal(("7", "store", false), (saved.GetProperty("value").GetString(), saved.GetProperty("source").GetString(), saved.GetProperty("pending").GetBoolean()));
        Assert.False(read.GetProperty("restartNeeded").GetBoolean());
    }

    [Fact]
    public async Task A_changed_number_of_days_applies_at_the_next_poll_without_a_restart()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await Polls.StartedAsync(mcp);
        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);
        var id = (await ImageOfAsync(mcp, captured)).GetProperty("id").GetString()!;
        await AnswerStepAsync(tray, captured.Step, "done");
        using (var longer = await PutSettingsAsync(tray, new() { [DaysKeptKey] = "5" }))
        {
            Assert.Equal(HttpStatusCode.OK, longer.StatusCode);
        }

        await Polls.AtAsync(daemon, mcp, T0.AddDays(3));
        Assert.Equal(HttpStatusCode.OK, await StatusOfImageAsync(tray, id));

        using (var shorter = await PutSettingsAsync(tray, new() { [DaysKeptKey] = "1" }))
        {
            Assert.Equal(HttpStatusCode.OK, shorter.StatusCode);
        }

        await Polls.AtAsync(daemon, mcp, T0.AddDays(3).AddMinutes(15));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOfImageAsync(tray, id));
    }

    [Fact]
    public async Task The_steps_image_is_on_its_card_in_your_list_in_the_flyout_and_among_the_answered()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await Polls.StartedAsync(mcp);
        var listed = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);
        var due = await CaptureAsync(tray, "Call Luca tomorrow at 10", TestImages.Jpeg);
        var listedImage = (await ImageOfAsync(mcp, listed)).GetProperty("id").GetString();
        var dueImage = (await ImageOfAsync(mcp, due)).GetProperty("id").GetString();

        // The line with a reminder is on the list too, with its own image, until it reminds.
        var list = (await GetJsonAsync(tray, "/tray/panel")).GetProperty("list").EnumerateArray().ToList();
        Assert.Equal(listedImage, list.Single(i => i.GetProperty("id").GetString() == listed.Step).GetProperty("image").GetString());
        Assert.Equal(dueImage, list.Single(i => i.GetProperty("id").GetString() == due.Step).GetProperty("image").GetString());

        await Polls.AtAsync(daemon, mcp, new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
        var decision = Assert.Single((await GetJsonAsync(tray, "/tray/flyout")).GetProperty("decisions").EnumerateArray());
        Assert.Equal(dueImage, Assert.Single(decision.GetProperty("steps").EnumerateArray()).GetProperty("image").GetString());

        await AnswerStepAsync(tray, listed.Step, "done");

        var answered = Assert.Single((await GetJsonAsync(tray, "/tray/panel")).GetProperty("answered").EnumerateArray());
        Assert.Equal(listedImage, answered.GetProperty("image").GetString());
    }

    [Fact]
    public async Task A_file_removed_by_hand_is_not_found_by_the_image_route_and_the_card_keeps_its_image()
    {
        // NOTE: loom deletes an image's file only through the poll, which marks its row. A file removed by hand leaves the row
        // unmarked: the route answers 404 and the card keeps the image's id, a thumbnail that does not load. No further
        // handling.
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        var captured = await CaptureAsync(tray, "Rispondere a Luca sul layout", TestImages.Png, noReminder: true);
        var id = (await ImageOfAsync(mcp, captured)).GetProperty("id").GetString()!;

        File.Delete(Path.Combine(ImagesFolder(daemon), id + ".png"));

        Assert.Equal(HttpStatusCode.NotFound, await StatusOfImageAsync(tray, id));
        var item = Assert.Single((await GetJsonAsync(tray, "/tray/panel")).GetProperty("list").EnumerateArray());
        Assert.Equal(id, item.GetProperty("image").GetString());
        Assert.Equal(JsonValueKind.Null, (await ImageOfAsync(mcp, captured)).GetProperty("deletedAt").ValueKind);
    }

    [Fact]
    public async Task Mcps_capture_and_loom_add_take_no_image()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var http = Browser(daemon);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var tools = await mcp.Client.ListToolsAsync(cancellationToken: Ct);
        var capture = tools.Single(t => t.Name == "capture").ProtocolTool.InputSchema;
        var exit = await new TerminalCapture(http).AddAsync(
            PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={daemon.ConfigDir}", "--Port=80"]), "Rispondere a Luca sul layout", false, output, error, Ct);

        Assert.Equal(["noReminder", "quick", "suggestion", "text"], capture.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.True(exit == 0, $"exit {exit}: {error}");
        var planId = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString();
        Assert.Empty((await mcp.CallAsync("get_plan", new { planId })).GetProperty("images").EnumerateArray());
    }

    // ---- Helpers ----

    private sealed record Saved(string Plan, string Step);

    private static async Task<Saved> CaptureAsync(HttpClient tray, string text, byte[] image, bool noReminder = false, string declared = "image/png")
    {
        using var response = await PostJsonAsync(tray, "/tray/capture", new JsonObject
        {
            ["text"] = text,
            ["noReminder"] = noReminder,
            ["image"] = new JsonObject { ["mediaType"] = declared, ["data"] = TestImages.Base64(image) },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return new Saved(json.RootElement.GetProperty("plan").GetProperty("id").GetString()!, json.RootElement.GetProperty("step").GetString()!);
    }

    // The one image get_plan lists for the plan saved.
    private static async Task<JsonElement> ImageOfAsync(LoomMcp mcp, Saved saved) =>
        Assert.Single((await mcp.CallAsync("get_plan", new { planId = saved.Plan })).GetProperty("images").EnumerateArray());

    private static async Task AnswerStepAsync(HttpClient tray, string step, string option)
    {
        using var response = await PostJsonAsync(tray, $"/tray/steps/{step}/answer", new JsonObject { ["option"] = option });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<HttpStatusCode> StatusOfImageAsync(HttpClient tray, string id)
    {
        using var response = await tray.GetAsync(new Uri($"/tray/images/{id}", UriKind.Relative), Ct);
        return response.StatusCode;
    }

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient http, string route, JsonNode? body) =>
        http.PostAsync(
            new Uri(route, UriKind.Relative),
            body is null ? null : new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            Ct);

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string route)
    {
        using var response = await http.GetAsync(new Uri(route, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.Clone();
    }

    private static Task<JsonElement> ReadSettingsAsync(HttpClient tray) => GetJsonAsync(tray, "/tray/settings");

    private static Task<HttpResponseMessage> PutSettingsAsync(HttpClient tray, Dictionary<string, JsonNode?> values)
    {
        var body = new JsonObject { ["values"] = new JsonObject([.. values]) };
        return tray.PutAsync(new Uri("/tray/settings", UriKind.Relative), new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), Ct);
    }

    private static JsonElement Setting(JsonElement answer, string key) =>
        answer.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("key").GetString() == key);

    private static HttpClient Browser(DaemonFactory daemon) =>
        daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    private static HttpClient Bearer(DaemonFactory daemon)
    {
        var http = Browser(daemon);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }

    private static async Task<HttpClient> SignedInAsync(DaemonFactory daemon)
    {
        using var http = Browser(daemon);
        using var opened = await http.PostAsync(new Uri("/panel/session", UriKind.Relative), JsonContent.Create(new { token = daemon.Token }), Ct);
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        var panel = Browser(daemon);
        panel.DefaultRequestHeaders.Add("Cookie", Assert.Single(opened.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return panel;
    }
}
