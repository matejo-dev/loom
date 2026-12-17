using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The user's own list of people through the daemon in memory: the MCP tools
/// <c>list_people</c>, <c>add_person</c>, <c>edit_person</c> and <c>remove_person</c>, and the routes of the panel's People
/// tab, <c>GET /tray/people</c>, <c>POST /tray/people</c>, <c>POST /tray/people/{id}</c> and
/// <c>POST /tray/people/{id}/remove</c>, under the tray routes' rules (the token or the panel's cookie).
/// </summary>
public sealed class PeopleScenarios : IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MCP_adds_lists_searches_changes_and_removes_a_person_with_its_id_alias_name_and_address()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();

        var ele = await mcp.CallAsync("add_person", new { alias = "Ele", name = "Elena Rossi", address = "elena.rossi@example.com" });
        await mcp.CallAsync("add_person", new { alias = "capo", name = "Marco Bianchi", address = "m.bianchi@example.com" });
        var id = ele.GetProperty("id").GetString()!;

        Assert.Equal(("Ele", "Elena Rossi", "elena.rossi@example.com"), (ele.GetProperty("alias").GetString(), ele.GetProperty("name").GetString(), ele.GetProperty("address").GetString()));
        Assert.True(Guid.TryParse(id, out _));
        Assert.Equal(["capo", "Ele"], Aliases(await mcp.CallAsync("list_people")));
        Assert.Equal(["Ele"], Aliases(await mcp.CallAsync("list_people", new { search = "ROSSI" })));

        var changed = await mcp.CallAsync("edit_person", new { personId = id, address = "e.rossi@example.com" });
        Assert.Equal(("Ele", "e.rossi@example.com"), (changed.GetProperty("alias").GetString(), changed.GetProperty("address").GetString()));

        var removed = await mcp.CallAsync("remove_person", new { personId = id });
        Assert.Equal(id, removed.GetProperty("id").GetString());
        Assert.Equal(["capo"], Aliases(await mcp.CallAsync("list_people")));
    }

    [Fact]
    public async Task MCP_says_why_a_person_is_refused_and_nothing_is_changed()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await mcp.CallAsync("add_person", new { alias = "Ele", name = "Elena Rossi", address = "elena.rossi@example.com" });

        var taken = await mcp.CallFailingAsync("add_person", new { alias = "ele", name = "Elena Neri", address = "elena.neri@example.com" });
        var notAnAddress = await mcp.CallFailingAsync("add_person", new { alias = "Sara", name = "Sara Galli", address = "sara" });
        var unknown = await mcp.CallFailingAsync("remove_person", new { personId = Guid.NewGuid().ToString() });
        var malformed = await mcp.CallFailingAsync("edit_person", new { personId = "not-an-id", alias = "Sara" });

        Assert.Contains("Ele is already the alias of Elena Rossi. Nothing was changed.", taken, StringComparison.Ordinal);
        Assert.Contains("\"sara\" is not an e-mail address. Nothing was changed.", notAnAddress, StringComparison.Ordinal);
        Assert.Contains("loom has no such person. Nothing was changed.", unknown, StringComparison.Ordinal);
        Assert.Contains("\"not-an-id\" is not a person id.", malformed, StringComparison.Ordinal);
        Assert.Equal(["Ele"], Aliases(await mcp.CallAsync("list_people")));
    }

    [Fact]
    public async Task The_people_routes_list_search_add_change_and_remove_and_answer_a_409_with_the_reason_or_a_400()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using var added = await PostAsync(tray, "/tray/people", new { alias = "Ele", name = "Elena Rossi", address = "elena.rossi@example.com" });
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var id = (await JsonAsync(added)).GetProperty("id").GetString()!;
        using var second = await PostAsync(tray, "/tray/people", new { alias = "Sara", name = "Sara Galli", address = "sara.galli@example.com" });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        Assert.Equal(["Ele", "Sara"], Aliases(await GetAsync(tray, "/tray/people")));
        Assert.Equal(["Sara"], Aliases(await GetAsync(tray, "/tray/people?search=galli")));

        using var changed = await PostAsync(tray, $"/tray/people/{id}", new { name = "Elena Rossi Neri" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(("Ele", "Elena Rossi Neri"), Pair(await JsonAsync(changed)));

        using var refused = await PostAsync(tray, $"/tray/people/{id}", new { alias = "sara" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("Sara is already the alias of Sara Galli. Nothing was changed.", (await JsonAsync(refused)).GetProperty("detail").GetString());

        using var malformed = await PostAsync(tray, "/tray/people/not-an-id/remove", new { });
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var noAlias = await PostAsync(tray, "/tray/people", new { name = "Luca Moretti", address = "luca.moretti@example.com" });
        Assert.Equal(HttpStatusCode.BadRequest, noAlias.StatusCode);

        using var removed = await PostAsync(tray, $"/tray/people/{id}/remove", new { });
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Equal(["Sara"], Aliases(await mcp.CallAsync("list_people")));
    }

    [Fact]
    public async Task The_people_routes_take_the_token_or_the_panels_cookie_and_refuse_a_foreign_origin()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await mcp.CallAsync("add_person", new { alias = "Ele", name = "Elena Rossi", address = "elena.rossi@example.com" });
        using var anonymous = Browser(daemon);
        using var foreign = Bearer(daemon);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var panel = await SignedInAsync(daemon);
        var route = new Uri("/tray/people", UriKind.Relative);

        using var withoutToken = await anonymous.GetAsync(route, Ct);
        using var fromAfar = await foreign.PostAsync(route, JsonContent.Create(new { alias = "Sara", name = "Sara Galli", address = "sara.galli@example.com" }), Ct);
        using var withCookie = await panel.GetAsync(route, Ct);

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.OK),
            (withoutToken.StatusCode, fromAfar.StatusCode, withCookie.StatusCode));
        Assert.Equal(["Ele"], Aliases(await JsonAsync(withCookie)));
    }

    private static string?[] Aliases(JsonElement people) => [.. people.EnumerateArray().Select(p => p.GetProperty("alias").GetString())];

    private static (string?, string?) Pair(JsonElement person) => (person.GetProperty("alias").GetString(), person.GetProperty("name").GetString());

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string route, object body) =>
        http.PostAsync(new Uri(route, UriKind.Relative), JsonContent.Create(body), Ct);

    private static async Task<JsonElement> GetAsync(HttpClient http, string route)
    {
        using var response = await http.GetAsync(new Uri(route, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await JsonAsync(response);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.Clone();
    }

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
