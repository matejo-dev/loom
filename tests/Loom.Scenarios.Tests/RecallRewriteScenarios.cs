using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The rewrite of the question for recall through the daemon in memory,
/// with the Rewrite question and Answer recall operations stubbed at the level of their meaning: the MCP tool <c>recall</c>
/// asks the rewrite for terms, searches on the question's own terms and the rewrite's, and answers the rewrite beside its
/// usual fields; when the rewrite fails it answers, saying so. <c>search_meetings</c> and the panel's search
/// route stay word-based, with no model call. JSON is camelCase; enum values are snake_case strings.
/// </summary>
public sealed class RecallRewriteScenarios : IDisposable
{
    private const string October = """
        [00:40] Sara Galli: Retention is thirty days for now.
        [01:10] Dario Conti: Agreed.
        """;

    private const string November = """
        [00:05] Elena Rossi: We keep the retention at ninety days.
        [00:12] Dario Conti: Fine.
        [00:20] Elena Rossi: Release on Friday.
        """;

    // Its terms, "deciso", "conservazione" and "dati", are in none of the meetings, held in English.
    private const string Italian = "Cosa abbiamo deciso sulla conservazione dei dati?";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string November, string October)> MeetingsAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        daemon.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days")] });
        var november = (await mcp.CallAsync("add_transcript", new { text = November, subject = "Export sync", start = "2026-11-03T14:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        daemon.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Retention is 30 days", "retention is thirty days")] });
        var october = (await mcp.CallAsync("add_transcript", new { text = October, subject = "Retention review", start = "2026-10-27T10:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        return (november, october);
    }

    private static List<string?> Strings(JsonElement array) => [.. array.EnumerateArray().Select(t => t.GetString())];

    [Fact]
    public async Task Recall_answers_from_the_rewrites_terms_and_lists_the_terms_searched_with_those_the_rewrite_added()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (november, october) = await MeetingsAsync(daemon, mcp);
        daemon.Rewrite.Gives("retention", "data retention", "conservazione");
        daemon.Recall.Shows("We keep the retention at ninety days", "The retention is 90 days");

        var answer = await mcp.CallAsync("recall", new { question = Italian });

        Assert.Equal(("ok", true), (answer.GetProperty("status").GetString(), answer.GetProperty("covered").GetBoolean()));
        Assert.Equal([november], answer.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("meeting").GetString()));
        var found = answer.GetProperty("found");
        Assert.Equal(["deciso", "conservazione", "dati", "retention", "data retention"], Strings(found.GetProperty("terms")));
        Assert.Equal([november, october], found.GetProperty("meetings").EnumerateArray().Select(m => m.GetProperty("id").GetString()));
        var rewrite = answer.GetProperty("rewrite");
        Assert.Equal("ok", rewrite.GetProperty("status").GetString());
        Assert.Equal(["retention", "data retention"], Strings(rewrite.GetProperty("terms")));
        Assert.Equal(JsonValueKind.Null, rewrite.GetProperty("detail").ValueKind);
        var request = Assert.Single(daemon.Rewrite.Requests);
        Assert.Equal((Italian, "English,Italian"), (request.Question, string.Join(',', request.Languages)));
    }

    [Fact]
    public async Task When_the_rewrite_is_unavailable_recall_answers_from_the_questions_own_terms_and_says_the_rewrite_failed()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (november, _) = await MeetingsAsync(daemon, mcp);
        daemon.Rewrite.Fails(ExtractionStatus.Unavailable);
        daemon.Recall.Shows("We keep the retention at ninety days", "The retention is 90 days");

        var answer = await mcp.CallAsync("recall", new { question = "What did we decide about the retention?" });

        Assert.Equal(("ok", true), (answer.GetProperty("status").GetString(), answer.GetProperty("covered").GetBoolean()));
        Assert.Equal([november], answer.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("meeting").GetString()));
        Assert.Equal(["decide", "retention"], Strings(answer.GetProperty("found").GetProperty("terms")));
        var rewrite = answer.GetProperty("rewrite");
        Assert.Equal("unavailable", rewrite.GetProperty("status").GetString());
        Assert.Empty(rewrite.GetProperty("terms").EnumerateArray());
        Assert.False(string.IsNullOrWhiteSpace(rewrite.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task Search_meetings_and_the_panels_search_route_make_no_model_call_and_search_the_querys_own_words()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await MeetingsAsync(daemon, mcp);
        daemon.Rewrite.Gives("retention", "ninety days");
        using var tray = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);

        var found = await mcp.CallAsync("search_meetings", new { query = Italian });
        using var routed = await tray.GetAsync(new Uri("/tray/meetings/search?q=" + Uri.EscapeDataString(Italian), UriKind.Relative), Ct);

        Assert.Equal(["deciso", "conservazione", "dati"], Strings(found.GetProperty("terms")));
        Assert.Empty(found.GetProperty("meetings").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, routed.StatusCode);
        using var json = JsonDocument.Parse(await routed.Content.ReadAsStringAsync(Ct));
        Assert.Empty(json.RootElement.GetProperty("meetings").EnumerateArray());
        Assert.Empty(daemon.Rewrite.Requests);
        Assert.Empty(daemon.Recall.Requests);
    }
}
