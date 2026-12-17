using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end: a line that sets up a meeting, through the daemon in
/// memory. The capture box's preview route carries "Open the draft", a meeting draft in Outlook on the web; the line is saved
/// as a <c>prepare_meeting</c> step that reminds as a line with no date or at the quick time picked, on the panel's list with its draft until it is due, then on the tray's card with the
/// draft and "Sent", which marks it done; the slot the line gave survives a restart; the meeting length is
/// <c>Calendar:MeetingMinutes</c>. No calendar is configured: nothing is read to set a meeting up. The daemon's zone is UTC,
/// its day starts at 09:00, and it is Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class MeetingDraftScenarios : IDisposable
{
    private const string Line = "Fissare una call con Sara sul budget giovedì alle 10";

    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_preview_carries_the_draft_the_list_and_after_a_restart_the_card_carry_it_too_and_sent_marks_the_step_done()
    {
        string url;
        string planId;
        string step;
        using (var daemon = new DaemonFactory(_root.Path))
        {
            await using var mcp = await daemon.ConnectAsync();
            using var tray = Bearer(daemon);
            await mcp.CallAsync("add_person", new { alias = "Sara", name = "Sara Galli", address = "sara.galli@example.com" });

            var preview = await JsonAsync(await PostAsync(tray, "/tray/capture/preview", new { text = Line }));

            url = Draft(preview);
            Assert.Equal(
                [
                    ("subject", "sul budget"),
                    ("startdt", "2026-11-05T10:00:00"),
                    ("enddt", "2026-11-05T10:30:00"),
                    ("to", "sara.galli@example.com"),
                    ("body", Line),
                ],
                DraftLinks.Parameters(url));
            Assert.Equal("no date: in the next digest", preview.GetProperty("reading").GetString());
            Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());

            var captured = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = Line, quick = "tomorrow" }));
            planId = captured.GetProperty("plan").GetProperty("id").GetString()!;
            step = captured.GetProperty("step").GetString()!;
            var saved = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0];
            Assert.Equal(("prepare_meeting", Line), (saved.GetProperty("action").GetString(), saved.GetProperty("description").GetString()));

            var item = Assert.Single((await JsonAsync(await tray.GetAsync(new Uri("/tray/panel", UriKind.Relative), Ct))).GetProperty("list").EnumerateArray());
            Assert.Equal(step, item.GetProperty("id").GetString());
            Assert.Equal(url, Draft(item));
            Assert.Equal(("done", "Sent"), FirstOption(item));
        }

        using var restarted = new DaemonFactory(_root.Path);
        await using var again = await restarted.ConnectAsync();
        using var tray2 = Bearer(restarted);
        await Polls.AtAsync(restarted, again, ThursdayNine);

        var flyout = await JsonAsync(await tray2.GetAsync(new Uri("/tray/flyout", UriKind.Relative), Ct));
        var card = Assert.Single(flyout.GetProperty("decisions").EnumerateArray());
        var shown = Assert.Single(card.GetProperty("steps").EnumerateArray());
        Assert.Equal(("prepare_meeting", step), (shown.GetProperty("action").GetString(), shown.GetProperty("id").GetString()));
        Assert.Equal(url, Draft(shown));
        Assert.Equal(("done", "Sent"), FirstOption(shown));
        Assert.DoesNotContain(shown.GetProperty("options").EnumerateArray(), o => o.GetProperty("label").GetString() == "Done");

        using var sent = await PostAsync(
            tray2, $"/tray/decisions/{card.GetProperty("id").GetString()}/answer", new { answers = new[] { new { stepId = step, option = "done" } } });

        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Equal("done", (await again.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_name_not_in_people_gives_a_draft_with_no_attendee_and_the_preview_says_to_add_them()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Bearer(daemon);

        var preview = await JsonAsync(await PostAsync(tray, "/tray/capture/preview", new { text = "Organizzare la riunione con Luca" }));

        Assert.Equal(
            [("subject", "Meeting with Luca"), ("body", "Organizzare la riunione con Luca")],
            DraftLinks.Parameters(Draft(preview)));
        Assert.Equal("no date: in the next digest; Luca is not in People: add them to fill the attendee", preview.GetProperty("reading").GetString());
    }

    [Fact]
    public async Task The_meeting_length_is_the_setting_calendar_meeting_minutes()
    {
        using var daemon = new DaemonFactory(_root.Path, environment: new Dictionary<string, string?> { ["Calendar:MeetingMinutes"] = "45" });
        using var tray = Bearer(daemon);

        var preview = await JsonAsync(await PostAsync(tray, "/tray/capture/preview", new { text = Line }));

        Assert.Equal("2026-11-05T10:45:00", DraftLinks.Query(Draft(preview))["enddt"]);
    }

    // The link "Open the draft" of a preview, a list item or a card's step.
    private static string Draft(JsonElement holder)
    {
        var draft = holder.GetProperty("draft");
        Assert.Equal(JsonValueKind.Object, draft.ValueKind);
        Assert.Equal("Open the draft", draft.GetProperty("text").GetString());
        return draft.GetProperty("url").GetString()!;
    }

    private static (string?, string?) FirstOption(JsonElement holder)
    {
        var option = holder.GetProperty("options")[0];
        return (option.GetProperty("kind").GetString(), option.GetProperty("label").GetString());
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string route, object body) =>
        http.PostAsync(new Uri(route, UriKind.Relative), JsonContent.Create(body), Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return json.RootElement.Clone();
        }
    }

    private static HttpClient Bearer(DaemonFactory daemon)
    {
        var http = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }
}
