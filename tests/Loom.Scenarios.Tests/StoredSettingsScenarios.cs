using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Core;
using Loom.Host;
using Loom.Shell.Windows.TrayApi;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The settings in loom's store, on the in-memory daemon: <c>loom.json</c> imported once, the daemon
/// started from the store, the file rewritten as a complete copy at every start and after every save, a hand edit not used
/// while the store is the source, "Reset to default" deleting the row, the fallback to the file with its reason on every
/// surface, and the environment winning as before.
/// </summary>
public sealed class StoredSettingsScenarios : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private string ConfigDir => Path.Combine(_root.Path, "config");

    private string DataDir => Path.Combine(_root.Path, "data");

    private string UserFile => Path.Combine(ConfigDir, "loom.json");

    private string Backup => Path.Combine(ConfigDir, "loom.json.bak");

    private string Database => Path.Combine(DataDir, "loom.db");

    [Fact]
    public async Task The_first_start_imports_each_setting_of_loom_json_once_and_starts_from_the_store()
    {
        await WriteUserFileAsync("""
            { "PollIntervalMinutes": 10, "StartOfDay": "08:15", "Custom": "kept",
              "Sources": { "GitHub": { "Organizations": ["example-org"] }, "ClaudeCode": { "Enabled": true } } }
            """);

        using (var daemon = new DaemonFactory(_root.Path))
        {
            using var tray = Tray(daemon);
            var answer = await ReadAsync(tray);

            Assert.Equal("store", answer.GetProperty("source").GetString());
            Assert.Equal(JsonValueKind.Null, answer.GetProperty("sourceReason").ValueKind);
            Assert.Equal(JsonValueKind.Null, answer.GetProperty("sourceNotice").ValueKind);
            var poll = Setting(answer, "PollIntervalMinutes");
            Assert.Equal(("10", "store"), (poll.GetProperty("value").GetString(), poll.GetProperty("source").GetString()));
            Assert.Equal("store", Setting(answer, "StartOfDay").GetProperty("source").GetString());
            Assert.Equal("store", Setting(answer, "Sources:GitHub:Organizations").GetProperty("source").GetString());
            Assert.Equal("default", Setting(answer, "QuickAddHotkey").GetProperty("source").GetString());
            Assert.Equal(TimeSpan.FromMinutes(10), daemon.Services.GetRequiredService<PollSchedule>().Interval);
        }

        var rows = Settings().Read();
        Assert.Equal(
            ["PollIntervalMinutes", "Sources:ClaudeCode:Enabled", "Sources:GitHub:Organizations", "StartOfDay"],
            rows.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("10", rows["PollIntervalMinutes"]);
        Assert.Equal("\"08:15\"", rows["StartOfDay"]);
        Assert.Equal("""["example-org"]""", rows["Sources:GitHub:Organizations"]);

        // A hand edit while loom is stopped: not imported again, not used.
        var file = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!.AsObject();
        file["PollIntervalMinutes"] = 25;
        await WriteUserFileAsync(file.ToJsonString());

        using var restarted = new DaemonFactory(_root.Path);
        using var again = Tray(restarted);
        var read = await ReadAsync(again);

        Assert.Equal("10", Setting(read, "PollIntervalMinutes").GetProperty("value").GetString());
        Assert.Equal(TimeSpan.FromMinutes(10), restarted.Services.GetRequiredService<PollSchedule>().Interval);
        Assert.Equal("10", Settings().Read()["PollIntervalMinutes"]);
        Assert.Equal(10, JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!["PollIntervalMinutes"]!.GetValue<int>());
        Assert.Equal(25, JsonNode.Parse(await File.ReadAllTextAsync(Backup, Ct))!["PollIntervalMinutes"]!.GetValue<int>());
    }

    [Fact]
    public async Task With_no_loom_json_the_import_is_recorded_with_nothing_and_the_daemon_writes_the_copy()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);

        Assert.Equal("store", answer.GetProperty("source").GetString());
        Assert.Empty(Settings().Read());
        Assert.False(Settings().ImportOnce(new Dictionary<string, string> { ["StartOfDay"] = "\"10:00\"" }, UserFile, T0), "the import was not recorded");
        Assert.True(File.Exists(UserFile), "no copy was written");
        Assert.False(File.Exists(Backup), "a copy over no file keeps no previous file");
    }

    [Fact]
    public async Task The_copy_holds_every_setting_with_its_value_in_use_defaults_included_and_keeps_every_other_key_of_the_file()
    {
        const string original = """
            {
              "Zeta": 1,
              "Owner": "dario",
              "DaemonPath": "C:/Programs/loom/Loom.Host.exe",
              "Port": 47821,
              "Extraction": { "Foundry": { "Endpoint": "https://example.invalid/" } },
              "StartOfDay": "08:30",
              "Alpha": "Città"
            }
            """;
        await WriteUserFileAsync(original);
        using var daemon = new DaemonFactory(_root.Path, environment: new Dictionary<string, string?> { ["PollIntervalMinutes"] = "5" });
        using var tray = Tray(daemon);
        _ = await ReadAsync(tray);

        var written = await File.ReadAllTextAsync(UserFile, Ct);
        var json = JsonNode.Parse(written)!.AsObject();
        Assert.Equal(
            ["Zeta", "Owner", "DaemonPath", "Port", "Extraction", "StartOfDay", "Alpha", "UserName", "TimeZone", "DigestTimes", "PollIntervalMinutes", "Calendar", "Chats", "Sources", "QuickAddHotkey", "QuickAdd", "Capture", "Suggestions", "Panel"],
            json.Select(p => p.Key));
        Assert.Equal("https://example.invalid/", json["Extraction"]!["Foundry"]!["Endpoint"]!.GetValue<string>());
        Assert.Equal("Foundry", json["Extraction"]!["Provider"]!.GetValue<string>());
        Assert.Equal("08:30", json["StartOfDay"]!.GetValue<string>());
        Assert.Equal("Dario Conti", json["UserName"]!.GetValue<string>());
        Assert.Equal("UTC", json["TimeZone"]!.GetValue<string>());
        Assert.Equal(["08:30", "14:00"], json["DigestTimes"]!.AsArray().Select(n => n!.GetValue<string>()));

        // The environment's value is in use, but it is not the user's: the copy holds the default.
        Assert.Equal(15, json["PollIntervalMinutes"]!.GetValue<int>());
        Assert.Equal(30, json["Calendar"]!["ReadEveryMinutes"]!.GetValue<int>());
        Assert.Equal(30, json["Chats"]!["ReadEveryMinutes"]!.GetValue<int>());
        Assert.Equal("true", json["Sources"]!["ClaudeCode"]!["Enabled"]!.GetValue<string>());
        Assert.Equal([daemon.ProjectsDir], json["Sources"]!["ClaudeCode"]!["ProjectsFolders"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Null(json["Sources"]!["Ado"]);
        Assert.Null(json["Sources"]!["GitHub"]);
        Assert.Equal("Ctrl+Alt+L", json["QuickAddHotkey"]!.GetValue<string>());
        Assert.Equal("digest", json["QuickAdd"]!["NoDate"]!.GetValue<string>());
        Assert.Contains("\"Città\"", written, StringComparison.Ordinal);
        Assert.DoesNotContain(daemon.Token, written, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllTextAsync(Backup, Ct));

        // Atomic: the temporary file went to its place; nothing else is left in the folder.
        Assert.Equal(
            ["loom.json", "loom.json.bak", "secrets.json"],
            Directory.GetFiles(ConfigDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_time_zone_not_chosen_is_not_copied_so_that_the_file_follows_the_system_too()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["TimeZone"] = null });
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);

        Assert.Equal("default", Setting(answer, "TimeZone").GetProperty("source").GetString());
        Assert.Null(JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!["TimeZone"]);
    }

    [Fact]
    public async Task A_save_writes_the_store_then_the_copy_and_a_restart_puts_it_in_use()
    {
        using (var daemon = new DaemonFactory(_root.Path))
        {
            using var tray = Tray(daemon);

            using var response = await PutAsync(tray, new() { ["PollIntervalMinutes"] = "20", ["Sources:Ado:Organization"] = "example-org" });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.True(Setting(answer, "PollIntervalMinutes").GetProperty("pending").GetBoolean());
            Assert.Equal("20", Setting(answer, "PollIntervalMinutes").GetProperty("saved").GetString());
            Assert.True(Setting(answer, "PollIntervalMinutes").GetProperty("resettable").GetBoolean());
            Assert.False(Setting(answer, "StartOfDay").GetProperty("resettable").GetBoolean());
            var rows = Settings().Read();
            Assert.Equal("20", rows["PollIntervalMinutes"]);
            Assert.Equal("\"example-org\"", rows["Sources:Ado:Organization"]);
            var file = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!;
            Assert.Equal(20, file["PollIntervalMinutes"]!.GetValue<int>());
            Assert.Equal("example-org", file["Sources"]!["Ado"]!["Organization"]!.GetValue<string>());
        }

        using var restarted = new DaemonFactory(_root.Path);
        using var again = Tray(restarted);
        var read = await ReadAsync(again);

        Assert.Equal(("20", "store"), (Setting(read, "PollIntervalMinutes").GetProperty("value").GetString(), Setting(read, "PollIntervalMinutes").GetProperty("source").GetString()));
        Assert.False(read.GetProperty("restartNeeded").GetBoolean());
    }

    [Fact]
    public async Task A_hand_edit_to_loom_json_is_not_used_while_the_store_is_the_source_and_the_tab_says_so()
    {
        using (var daemon = new DaemonFactory(_root.Path))
        {
            using var tray = Tray(daemon);
            Assert.Equal(JsonValueKind.Null, (await ReadAsync(tray)).GetProperty("handEdits").ValueKind);

            var file = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!.AsObject();
            file["StartOfDay"] = "10:00";
            file["Custom"] = "a key that is not a setting";
            await WriteUserFileAsync(file.ToJsonString());

            var answer = await ReadAsync(tray);
            var notice = answer.GetProperty("handEdits").GetString()!;
            Assert.Contains("Hand edits to loom.json are not used: the store is the source", notice, StringComparison.Ordinal);
            Assert.Contains("StartOfDay", notice, StringComparison.Ordinal);
            Assert.DoesNotContain("Custom", notice, StringComparison.Ordinal);
            Assert.False(Setting(answer, "StartOfDay").GetProperty("pending").GetBoolean());
        }

        using var restarted = new DaemonFactory(_root.Path);
        using var again = Tray(restarted);
        var read = await ReadAsync(again);

        Assert.Equal("09:00", Setting(read, "StartOfDay").GetProperty("value").GetString());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("handEdits").ValueKind);
        var copy = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!;
        Assert.Equal("09:00", copy["StartOfDay"]!.GetValue<string>());
        Assert.Equal("a key that is not a setting", copy["Custom"]!.GetValue<string>());
    }

    [Fact]
    public async Task Reset_to_default_deletes_the_settings_row_so_that_its_default_applies_again()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        using (var saved = await PutAsync(tray, new() { ["QuickAdd:NoDate"] = "list", ["StartOfDay"] = "08:00" }))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        using var reset = await PutAsync(tray, new() { ["QuickAdd:NoDate"] = null, ["StartOfDay"] = null });

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Empty(Settings().Read());
        var answer = await reset.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var noDate = Setting(answer, "QuickAdd:NoDate");
        Assert.Equal(("digest", "default", false), (noDate.GetProperty("value").GetString(), noDate.GetProperty("source").GetString(), noDate.GetProperty("pending").GetBoolean()));
        Assert.False(noDate.GetProperty("resettable").GetBoolean());
        var copy = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!;
        Assert.Equal("digest", copy["QuickAdd"]!["NoDate"]!.GetValue<string>());
        Assert.Equal("09:00", copy["StartOfDay"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_environment_still_wins_over_the_store_shown_read_only()
    {
        Seed(new() { ["PollIntervalMinutes"] = "20" });
        using var daemon = new DaemonFactory(_root.Path, environment: new Dictionary<string, string?> { ["PollIntervalMinutes"] = "5" });
        using var tray = Tray(daemon);

        var poll = Setting(await ReadAsync(tray), "PollIntervalMinutes");

        Assert.Equal(("5", "environment", true), (poll.GetProperty("value").GetString(), poll.GetProperty("source").GetString(), poll.GetProperty("readOnly").GetBoolean()));
        Assert.Equal(TimeSpan.FromMinutes(5), daemon.Services.GetRequiredService<PollSchedule>().Interval);
        Assert.Equal(20, JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!["PollIntervalMinutes"]!.GetValue<int>());
    }

    [Fact]
    public async Task Settings_from_the_store_the_daemon_would_refuse_fall_back_to_loom_json_and_every_surface_says_why()
    {
        Seed(new() { ["StartOfDay"] = "\"9am\"" });
        const string original = """{ "StartOfDay": "10:00", "PollIntervalMinutes": 12 }""";
        await WriteUserFileAsync(original);
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);

        Assert.Equal("loom.json", answer.GetProperty("source").GetString());
        var reason = answer.GetProperty("sourceReason").GetString()!;
        Assert.Contains("9am", reason, StringComparison.Ordinal);
        Assert.Contains("StartOfDay", reason, StringComparison.Ordinal);
        Assert.StartsWith("Settings from the file: ", answer.GetProperty("sourceNotice").GetString(), StringComparison.Ordinal);
        Assert.Contains(reason, answer.GetProperty("sourceNotice").GetString(), StringComparison.Ordinal);

        // A hand edit counts on the fallback: the file is the source.
        Assert.Equal(("10:00", "loom.json"), (Setting(answer, "StartOfDay").GetProperty("value").GetString(), Setting(answer, "StartOfDay").GetProperty("source").GetString()));
        Assert.Equal(TimeSpan.FromMinutes(12), daemon.Services.GetRequiredService<PollSchedule>().Interval);
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("handEdits").ValueKind);

        await using var mcp = await daemon.ConnectAsync();
        var status = (await mcp.CallAsync("get_status")).GetProperty("settings");
        Assert.Equal(("loom.json", reason), (status.GetProperty("source").GetString(), status.GetProperty("reason").GetString()));

        var source = await TrayClient(daemon).GetSettingsSourceAsync(Ct);
        Assert.Equal(("loom.json", reason), (source.Source, source.Reason));
        Assert.Contains("loom.json", source.Line, StringComparison.Ordinal);

        // No copy on the fallback: the file stays the user's.
        Assert.Equal(original, await File.ReadAllTextAsync(UserFile, Ct));
        Assert.Equal("\"9am\"", Settings().Read()["StartOfDay"]);
    }

    [Fact]
    public async Task While_the_store_is_the_source_get_status_and_the_tray_say_so_and_the_tray_gains_no_line()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();

        var status = (await mcp.CallAsync("get_status")).GetProperty("settings");
        var source = await TrayClient(daemon).GetSettingsSourceAsync(Ct);

        Assert.Equal(("store", JsonValueKind.Null), (status.GetProperty("source").GetString(), status.GetProperty("reason").ValueKind));
        Assert.Equal(new SettingsSource("store", null, null), source);
    }

    [Fact]
    public async Task A_save_on_the_fallback_writes_loom_json_and_the_store_takes_every_setting_of_the_file_so_that_the_next_start_is_from_the_store()
    {
        Seed(new() { ["StartOfDay"] = "\"9am\"", ["QuickAdd:NoDate"] = "\"ask\"" });
        await WriteUserFileAsync("""{ "StartOfDay": "10:00", "Custom": "kept" }""");
        using (var daemon = new DaemonFactory(_root.Path))
        {
            using var tray = Tray(daemon);

            using var response = await PutAsync(tray, new() { ["PollIntervalMinutes"] = "30" });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var file = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, Ct))!.AsObject();
            Assert.Equal(["StartOfDay", "Custom", "PollIntervalMinutes"], file.Select(p => p.Key));
            var rows = Settings().Read();
            Assert.Equal(["PollIntervalMinutes", "StartOfDay"], rows.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(("\"10:00\"", "30"), (rows["StartOfDay"], rows["PollIntervalMinutes"]));
        }

        using var restarted = new DaemonFactory(_root.Path);
        using var again = Tray(restarted);
        var read = await ReadAsync(again);

        Assert.Equal("store", read.GetProperty("source").GetString());
        Assert.Equal("10:00", Setting(read, "StartOfDay").GetProperty("value").GetString());
        Assert.Equal("30", Setting(read, "PollIntervalMinutes").GetProperty("value").GetString());
    }

    [Fact]
    public async Task Settings_the_store_cannot_give_fall_back_to_loom_json_and_the_daemon_runs_on()
    {
        Seed(new() { ["StartOfDay"] = "\"08:00\"" });
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE setting";
            drop.ExecuteNonQuery();
        }

        await WriteUserFileAsync("""{ "PollIntervalMinutes": 12 }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);

        Assert.Equal("loom.json", answer.GetProperty("source").GetString());
        Assert.Contains("setting", answer.GetProperty("sourceReason").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("12", Setting(answer, "PollIntervalMinutes").GetProperty("value").GetString());
        await using var mcp = await daemon.ConnectAsync();
        Assert.Equal("loom.json", (await mcp.CallAsync("get_status")).GetProperty("settings").GetProperty("source").GetString());
    }

    [Theory]
    [InlineData("newer")]
    [InlineData("damaged")]
    public void A_store_the_daemon_cannot_open_stops_it_as_before_leaving_the_store_and_loom_json_as_they_were(string kind)
    {
        Directory.CreateDirectory(DataDir);
        if (kind == "newer")
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 999";
            command.ExecuteNonQuery();
        }
        else
        {
            File.WriteAllBytes(Database, [.. Enumerable.Range(0, 4096).Select(i => (byte)(i * 7))]);
        }

        const string original = """{ "StartOfDay": "10:00" }""";
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(UserFile, original, Utf8);
        var store = File.ReadAllBytes(Database);

        using var daemon = new DaemonFactory(_root.Path);

        Assert.ThrowsAny<Exception>(() => daemon.Services);
        Assert.Equal(store, File.ReadAllBytes(Database));
        Assert.Equal(original, File.ReadAllText(UserFile, Utf8));
        Assert.False(File.Exists(Backup));
    }

    [Fact]
    public void Loom_open_and_add_read_the_port_and_the_token_from_the_files_and_never_open_the_store()
    {
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(UserFile, """{ "Port": 47999, "StartOfDay": "10:00" }""", Utf8);
        File.WriteAllText(Path.Combine(ConfigDir, "secrets.json"), """{ "LocalApiToken": "token-of-the-test" }""", Utf8);
        File.WriteAllBytes(Database, [.. Enumerable.Range(0, 4096).Select(i => (byte)(i * 7))]);
        var store = File.ReadAllBytes(Database);

        var configuration = PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={ConfigDir}", $"--LOOM_DATA_DIR={DataDir}"]);

        Assert.Equal(47999, LoomConfiguration.Port(configuration));
        Assert.Equal("token-of-the-test", configuration[LocalApiToken.Key]);
        Assert.Equal(store, File.ReadAllBytes(Database));
        Assert.Equal(["loom.db"], Directory.GetFiles(DataDir).Select(Path.GetFileName));
    }

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SettingTable Settings() => SqliteStore.Open(Database).Settings(Dario);

    // Rows in the store before the daemon's first start, the import recorded as made, as a daemon of this version leaves them.
    private void Seed(Dictionary<string, string?> rows)
    {
        Directory.CreateDirectory(DataDir);
        var settings = Settings();
        settings.ImportOnce(new Dictionary<string, string>(), UserFile, T0);
        settings.Save(rows, T0);
    }

    private async Task WriteUserFileAsync(string text)
    {
        Directory.CreateDirectory(ConfigDir);
        await File.WriteAllTextAsync(UserFile, text, Utf8, Ct);
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/tray/settings", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, Dictionary<string, JsonNode?> values)
    {
        var body = new JsonObject { ["values"] = new JsonObject([.. values]) };
        return client.PutAsync(
            new Uri("/tray/settings", UriKind.Relative),
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            Ct);
    }

    private static JsonElement Setting(JsonElement answer, string key) =>
        answer.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("key").GetString() == key);

    private static HttpClient Tray(DaemonFactory daemon)
    {
        var client = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return client;
    }

    // The tray's own client, as TrayClientScenarios builds it against the daemon in memory.
    private static TrayClient TrayClient(DaemonFactory daemon)
    {
        var http = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        return new TrayClient(http, () => new DaemonAddress(http.BaseAddress!, daemon.Token));
    }
}
