using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// A model per operation in the panel's Settings tab, on the in-memory daemon:
/// three entries, the extraction's model, the mention matching's and the calendar read's, each offering only the models
/// measured for that operation, each with its last measurement, as <c>Extraction:Provider</c> offers its providers. Mention
/// matching follows the extraction's provider; both model entries apply on the Claude subscription only and are greyed with
/// the provider's pin otherwise. Haiku is the mentions' default; extraction offers Sonnet alone and the calendar Haiku alone
/// (not on the subscription).
/// </summary>
public sealed class OperationModelsScenarios : IDisposable
{
    private const string Extract = "Operations:Extract:Model";
    private const string Mentions = "Operations:MatchMentions:Model";
    private const string Calendar = "Operations:ReadCalendar:Model";
    private const string Recall = "Operations:AnswerRecall:Model";
    private const string Rewrite = "Operations:RewriteQuestion:Model";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private string UserFile => Path.Combine(_root.Path, "config", "loom.json");

    [Fact]
    public async Task On_the_subscription_each_operation_offers_only_its_measured_models_each_with_its_measurement_haiku_for_the_mentions_by_default()
    {
        await WriteUserFileAsync("""{ "Extraction": { "Provider": "ClaudeSubscription" } }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);

        var extract = Setting(answer, Extract);
        var mentions = Setting(answer, Mentions);
        var calendar = Setting(answer, Calendar);
        Assert.All([extract, mentions, calendar], s =>
        {
            Assert.Equal("choice", s.GetProperty("kind").GetString());
            Assert.Equal("default", s.GetProperty("source").GetString());
            Assert.Equal("restart", s.GetProperty("applies").GetString());
            Assert.False(s.GetProperty("inactive").GetBoolean());
            Assert.All(s.GetProperty("choices").EnumerateArray(), c =>
            {
                Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("label").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("detail").GetString()));
            });
        });

        Assert.Equal("claude-sonnet-5-5", extract.GetProperty("value").GetString());
        Assert.Equal(["claude-sonnet-5-5"], Values(extract));
        Assert.Contains("measured by the evaluation through Claude Code", Detail(extract, "claude-sonnet-5-5"), StringComparison.Ordinal);

        Assert.Equal("claude-haiku-5-5", mentions.GetProperty("value").GetString());
        Assert.Equal(["claude-haiku-5-5", "claude-sonnet-5-5"], Values(mentions));
        Assert.Contains("measured on the mention cases with Haiku", Detail(mentions, "claude-haiku-5-5"), StringComparison.Ordinal);
        Assert.Contains("measured on the mention cases with Sonnet", Detail(mentions, "claude-sonnet-5-5"), StringComparison.Ordinal);

        Assert.Equal("claude-haiku-5-5", calendar.GetProperty("value").GetString());
        Assert.Equal(["claude-haiku-5-5"], Values(calendar));
        Assert.Contains("tested for this read", Detail(calendar, "claude-haiku-5-5"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_another_provider_the_extraction_and_mention_models_are_greyed_with_that_providers_pin_and_the_calendars_is_not()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);

        Assert.Equal("Foundry", Setting(answer, "Extraction:Provider").GetProperty("value").GetString());
        foreach (var key in new[] { Extract, Mentions })
        {
            var entry = Setting(answer, key);
            Assert.True(entry.GetProperty("inactive").GetBoolean(), key);
            Assert.Contains("gpt-6.1-terra", entry.GetProperty("inactiveLabel").GetString(), StringComparison.Ordinal);
        }

        var calendar = Setting(answer, Calendar);
        Assert.False(calendar.GetProperty("inactive").GetBoolean());
        Assert.Equal(JsonValueKind.Null, calendar.GetProperty("inactiveLabel").ValueKind);
    }

    [Fact]
    public async Task A_measured_model_is_saved_and_a_model_not_measured_for_its_operation_is_refused_with_nothing_written()
    {
        await WriteUserFileAsync("""{ "Extraction": { "Provider": "ClaudeSubscription" } }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        _ = await ReadAsync(tray);

        foreach (var (key, model) in new[] { (Extract, "claude-haiku-5-5"), (Mentions, "claude-opus-5-5"), (Calendar, "claude-sonnet-5-5") })
        {
            var before = await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken);

            using var refused = await PutAsync(tray, new() { [key] = model });

            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var reason = Assert.Single(await ReasonsAsync(refused));
            Assert.Equal(key, reason.Key);
            Assert.Contains(model, reason.Value, StringComparison.Ordinal);
            Assert.Equal(before, await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken));
        }

        using var taken = await PutAsync(tray, new() { [Mentions] = "claude-sonnet-5-5" });

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        Assert.Equal("claude-sonnet-5-5", json["Operations"]!["MatchMentions"]!["Model"]!.GetValue<string>());
        var answer = await taken.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("claude-sonnet-5-5", Setting(answer, Mentions).GetProperty("saved").GetString());
        Assert.True(Setting(answer, Mentions).GetProperty("pending").GetBoolean());
    }

    // The copy in loom.json never freezes a pin shipped with loom: the
    // mentions' and the calendar's models sit in the shipped appsettings.json, and the copy holds a model only once chosen.
    [Fact]
    public async Task The_copy_in_loom_json_holds_no_shipped_model_and_holds_a_model_once_it_is_chosen()
    {
        await WriteUserFileAsync("""{ "Extraction": { "Provider": "ClaudeSubscription" } }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);

        Assert.Equal("claude-haiku-5-5", Setting(answer, Mentions).GetProperty("value").GetString());
        Assert.Equal("claude-haiku-5-5", Setting(answer, Calendar).GetProperty("value").GetString());
        Assert.Null(JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!["Operations"]);

        using var taken = await PutAsync(tray, new() { [Mentions] = "claude-sonnet-5-5" });

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var operations = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!["Operations"]!.AsObject();
        Assert.Equal(["MatchMentions"], operations.Select(p => p.Key));
        Assert.Equal("claude-sonnet-5-5", operations["MatchMentions"]!["Model"]!.GetValue<string>());
    }

    // Recall's model, Sonnet by default and Haiku the other choice, an entry like the mentions' that
    // applies on the Claude subscription only.
    [Fact]
    public async Task On_the_subscription_recall_offers_sonnet_by_default_and_haiku_each_with_a_detail_and_refuses_another_model()
    {
        await WriteUserFileAsync("""{ "Extraction": { "Provider": "ClaudeSubscription" } }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var recall = Setting(await ReadAsync(tray), Recall);

        Assert.Equal(("choice", "default", "restart", false), (recall.GetProperty("kind").GetString(), recall.GetProperty("source").GetString(), recall.GetProperty("applies").GetString(), recall.GetProperty("inactive").GetBoolean()));
        Assert.Equal("claude-sonnet-5-5", recall.GetProperty("value").GetString());
        Assert.Equal(["claude-sonnet-5-5", "claude-haiku-5-5"], Values(recall));
        Assert.Contains("measured by the evaluation, the better score", Detail(recall, "claude-sonnet-5-5"), StringComparison.Ordinal);
        Assert.Contains("measured by the evaluation, below Sonnet", Detail(recall, "claude-haiku-5-5"), StringComparison.Ordinal);

        using var refused = await PutAsync(tray, new() { [Recall] = "claude-opus-5-5" });
        using var taken = await PutAsync(tray, new() { [Recall] = "claude-haiku-5-5" });

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.OK), (refused.StatusCode, taken.StatusCode));
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        Assert.Equal("claude-haiku-5-5", json["Operations"]!["AnswerRecall"]!["Model"]!.GetValue<string>());
    }

    [Fact]
    public async Task With_another_provider_recalls_model_is_greyed_with_that_providers_pin()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var recall = Setting(await ReadAsync(tray), Recall);

        Assert.True(recall.GetProperty("inactive").GetBoolean());
        Assert.Contains("gpt-6.1-terra", recall.GetProperty("inactiveLabel").GetString(), StringComparison.Ordinal);
    }

    // The rewrite's model, Haiku by default and Sonnet the other choice, an entry like recall's that applies
    // on the Claude subscription only.
    [Fact]
    public async Task On_the_subscription_the_rewrite_offers_haiku_by_default_and_sonnet_each_with_a_detail_and_refuses_another_model()
    {
        await WriteUserFileAsync("""{ "Extraction": { "Provider": "ClaudeSubscription" } }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var rewrite = Setting(await ReadAsync(tray), Rewrite);

        Assert.Equal(("choice", "default", "restart", false), (rewrite.GetProperty("kind").GetString(), rewrite.GetProperty("source").GetString(), rewrite.GetProperty("applies").GetString(), rewrite.GetProperty("inactive").GetBoolean()));
        Assert.Equal("claude-haiku-5-5", rewrite.GetProperty("value").GetString());
        Assert.Equal(["claude-haiku-5-5", "claude-sonnet-5-5"], Values(rewrite));
        Assert.Contains("measured by the evaluation", Detail(rewrite, "claude-haiku-5-5"), StringComparison.Ordinal);
        Assert.Contains("measured by the evaluation", Detail(rewrite, "claude-sonnet-5-5"), StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(rewrite.GetProperty("label").GetString()));

        using var refused = await PutAsync(tray, new() { [Rewrite] = "claude-opus-5-5" });
        using var taken = await PutAsync(tray, new() { [Rewrite] = "claude-sonnet-5-5" });

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.OK), (refused.StatusCode, taken.StatusCode));
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        Assert.Equal("claude-sonnet-5-5", json["Operations"]!["RewriteQuestion"]!["Model"]!.GetValue<string>());
    }

    [Fact]
    public async Task With_another_provider_the_rewrites_model_is_greyed_with_that_providers_pin()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var rewrite = Setting(await ReadAsync(tray), Rewrite);

        Assert.True(rewrite.GetProperty("inactive").GetBoolean());
        Assert.Contains("gpt-6.1-terra", rewrite.GetProperty("inactiveLabel").GetString(), StringComparison.Ordinal);
    }

    // The length of a meeting drafted from a line that gives a time.
    [Fact]
    public async Task The_meeting_length_is_a_whole_number_of_minutes_30_by_default()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var length = Setting(await ReadAsync(tray), "Calendar:MeetingMinutes");

        Assert.Equal(("number", "30", "default"), (length.GetProperty("kind").GetString(), length.GetProperty("value").GetString(), length.GetProperty("source").GetString()));
        foreach (var bad in new[] { "0", "half an hour" })
        {
            using var refused = await PutAsync(tray, new() { ["Calendar:MeetingMinutes"] = bad });

            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("Calendar:MeetingMinutes", Assert.Single(await ReasonsAsync(refused)).Value, StringComparison.Ordinal);
        }

        using var taken = await PutAsync(tray, new() { ["Calendar:MeetingMinutes"] = "45" });
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
    }

    private async Task WriteUserFileAsync(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserFile)!);
        await File.WriteAllTextAsync(UserFile, text, new UTF8Encoding(false), TestContext.Current.CancellationToken);
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/tray/settings", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, Dictionary<string, JsonNode?> values)
    {
        var body = new JsonObject { ["values"] = new JsonObject([.. values]) };
        return client.PutAsync(
            new Uri("/tray/settings", UriKind.Relative),
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
    }

    private static async Task<Dictionary<string, string>> ReasonsAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        return body.GetProperty("reasons").EnumerateArray().ToDictionary(
            r => r.GetProperty("key").ValueKind == JsonValueKind.Null ? string.Empty : r.GetProperty("key").GetString()!,
            r => r.GetProperty("reason").GetString()!,
            StringComparer.Ordinal);
    }

    private static JsonElement Setting(JsonElement answer, string key) =>
        answer.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("key").GetString() == key);

    private static List<string?> Values(JsonElement setting) =>
        [.. setting.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("value").GetString())];

    private static string Detail(JsonElement setting, string value) =>
        setting.GetProperty("choices").EnumerateArray().Single(c => c.GetProperty("value").GetString() == value).GetProperty("detail").GetString()!;

    private static HttpClient Tray(DaemonFactory daemon)
    {
        var client = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return client;
    }
}
