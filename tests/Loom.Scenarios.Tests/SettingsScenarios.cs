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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The settings of the panel's Settings tab, on the in-memory daemon: <c>GET /tray/settings</c>
/// lists each setting with its value in use, where it comes from and when a change applies; <c>PUT /tray/settings</c>
/// checks every value as the daemon does at start and saves it in loom's store, then writes <c>loom.json</c> as a copy,
/// atomically, or refuses the whole change;
/// <c>POST /tray/restart</c> stops the daemon after answering, leaving the mark the Windows tray starts it again on.
/// </summary>
public sealed class SettingsScenarios : IDisposable
{
    // The keys of the list, in the order the daemon gives them: the days an
    // image is kept, after what a line with no date does; meeting length after the calendar's interval, and its
    // model per operation after the provider; the panel's folder view last; grace period
    // of the Teams transcripts after the calendar's two; recall model after the
    // mentions'; rewrite model after recall's; the
    // ignored suggestions that hide a type after the days an image is kept; Teams chats
    // read interval right after the calendar's settings; first transcript source and
    // what loom does when it has none right after the grace period, then the days a missing
    // transcript is listed; Linear route and
    // workspace right after the GitHub owners; Codex sessions folders and switch
    // right after the Claude Code sessions' two.
    private static readonly string[] Keys =
    [
        "UserName",
        "TimeZone",
        "StartOfDay",
        "DigestTimes",
        "PollIntervalMinutes",
        "Calendar:ReadEveryMinutes",
        "Calendar:MeetingMinutes",
        "Chats:ReadEveryMinutes",
        "Transcripts:GraceMinutes",
        "Transcripts:Primary",
        "Transcripts:WhenMissing",
        "Transcripts:MissingDaysKept",
        "Extraction:Provider",
        "Operations:Extract:Model",
        "Operations:MatchMentions:Model",
        "Operations:AnswerRecall:Model",
        "Operations:RewriteQuestion:Model",
        "Operations:ReadCalendar:Model",
        "Sources:Ado:Organization",
        "Sources:GitHub:Organizations",
        "Sources:Slack:Channels",
        "Sources:Slack:ReadEveryMinutes",
        "Sources:Linear:Route",
        "Sources:Linear:Workspace",
        "Sources:ClaudeCode:ProjectsFolders",
        "Sources:ClaudeCode:Enabled",
        "Sources:Codex:SessionsFolders",
        "Sources:Codex:Enabled",
        "QuickAddHotkey",
        "QuickAdd:NoDate",
        "Capture:ImageDaysKept",
        "Suggestions:HideAfterIgnored",
        "Panel:FolderView",
    ];

    private static readonly string[] Applies = ["now", "restart"];

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private string ConfigDir => Path.Combine(_root.Path, "config");

    private string UserFile => Path.Combine(ConfigDir, "loom.json");

    private string Backup => Path.Combine(ConfigDir, "loom.json.bak");

    [Fact]
    public async Task Reading_gives_each_setting_its_value_in_use_where_it_comes_from_when_it_applies_and_the_daemons_words()
    {
        await WriteUserFileAsync("""{ "PollIntervalMinutes": 10, "Sources": { "GitHub": { "Organizations": ["example-org", "example-user"] } } }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);
        var settings = answer.GetProperty("settings").EnumerateArray().ToList();

        Assert.Equal(Keys, settings.Select(s => s.GetProperty("key").GetString()));
        Assert.All(settings, s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("label").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("help").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("sourceLabel").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("appliesLabel").GetString()));
            Assert.Contains(s.GetProperty("applies").GetString(), Applies);
            Assert.False(s.GetProperty("pending").GetBoolean());
        });
        Assert.False(answer.GetProperty("restartNeeded").GetBoolean());

        var poll = Setting(answer, "PollIntervalMinutes");
        Assert.Equal("10", poll.GetProperty("value").GetString());
        Assert.Equal("store", poll.GetProperty("source").GetString());
        Assert.Equal("number", poll.GetProperty("kind").GetString());
        Assert.False(poll.GetProperty("readOnly").GetBoolean());

        var owners = Setting(answer, "Sources:GitHub:Organizations");
        Assert.Equal("list", owners.GetProperty("kind").GetString());
        Assert.Equal(["example-org", "example-user"], owners.GetProperty("value").EnumerateArray().Select(v => v.GetString()));

        // Unset: the value the daemon uses all the same, from its default.
        var digests = Setting(answer, "DigestTimes");
        Assert.Equal("default", digests.GetProperty("source").GetString());
        Assert.Equal(["09:00", "14:00"], digests.GetProperty("value").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("Ctrl+Alt+L", Setting(answer, "QuickAddHotkey").GetProperty("value").GetString());
        Assert.Equal(JsonValueKind.Null, Setting(answer, "Sources:Ado:Organization").GetProperty("value").ValueKind);

        // Every setting is read once, at start, but the days an image is kept and the days a missing transcript is listed,
        // which apply at the next poll, the ignored suggestions that hide a type, read at each listing, and the folder view,
        // which the page reads when it opens.
        string[] now = ["Transcripts:MissingDaysKept", "Capture:ImageDaysKept", "Suggestions:HideAfterIgnored", "Panel:FolderView"];
        Assert.All(
            settings,
            s => Assert.Equal(now.Contains(s.GetProperty("key").GetString()) ? "now" : "restart", s.GetProperty("applies").GetString()));
    }

    // Its help says that loom reads the user's own messages with their chat's context and that what it
    // finds becomes suggestions.
    [Fact]
    public async Task The_teams_chats_read_interval_is_a_number_of_minutes_30_by_default_applied_at_restart_and_its_help_says_what_is_read()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var chats = Setting(await ReadAsync(tray), "Chats:ReadEveryMinutes");

        Assert.Equal(
            ("Teams chats read interval (minutes)", "number", "30", "default", "restart"),
            (chats.GetProperty("label").GetString(), chats.GetProperty("kind").GetString(), chats.GetProperty("value").GetString(),
                chats.GetProperty("source").GetString(), chats.GetProperty("applies").GetString()));
        var help = chats.GetProperty("help").GetString()!;
        Assert.Contains("own messages", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("suggestion", help, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_grace_period_of_the_teams_transcripts_is_a_number_of_minutes_60_by_default_applied_at_restart()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var grace = Setting(await ReadAsync(tray), "Transcripts:GraceMinutes");

        Assert.Equal(("number", "60", "default", "restart"), (grace.GetProperty("kind").GetString(), grace.GetProperty("value").GetString(), grace.GetProperty("source").GetString(), grace.GetProperty("applies").GetString()));

        using var refused = await tray.PutAsJsonAsync("/tray/settings", new { values = new Dictionary<string, object> { ["Transcripts:GraceMinutes"] = "an hour" } }, TestContext.Current.CancellationToken);
        Assert.NotEqual(HttpStatusCode.OK, refused.StatusCode);
        using var saved = await tray.PutAsJsonAsync("/tray/settings", new { values = new Dictionary<string, object> { ["Transcripts:GraceMinutes"] = "45" } }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        // Applied at restart: the value saved shows as "saved", while "value" stays the one in use until then.
        Assert.Equal("45", Setting(await ReadAsync(tray), "Transcripts:GraceMinutes").GetProperty("saved").GetString());
    }

    // Two choices, applied at restart, inactive with no calendar; the
    // first source's help says what Fireflies first costs.
    [Fact]
    public async Task The_first_transcript_source_and_what_loom_does_when_it_has_none_are_choices_teams_and_ask_by_default_applied_at_restart()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);
        var primary = Setting(answer, "Transcripts:Primary");
        var whenMissing = Setting(answer, "Transcripts:WhenMissing");

        Assert.Equal(("choice", "teams", "default", "restart"), (primary.GetProperty("kind").GetString(), primary.GetProperty("value").GetString(), primary.GetProperty("source").GetString(), primary.GetProperty("applies").GetString()));
        Assert.Equal(("choice", "ask", "default", "restart"), (whenMissing.GetProperty("kind").GetString(), whenMissing.GetProperty("value").GetString(), whenMissing.GetProperty("source").GetString(), whenMissing.GetProperty("applies").GetString()));
        Assert.Equal(["teams", "fireflies"], primary.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("value").GetString()));
        Assert.Equal(["ask", "other", "nothing"], whenMissing.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("value").GetString()));
        Assert.All(
            primary.GetProperty("choices").EnumerateArray().Concat(whenMissing.GetProperty("choices").EnumerateArray()),
            c => Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("label").GetString())));
        Assert.False(primary.GetProperty("inactive").GetBoolean());
        Assert.Contains("poll", primary.GetProperty("help").GetString(), StringComparison.OrdinalIgnoreCase);

        using (var refused = await PutAsync(tray, new() { ["Transcripts:Primary"] = "zoom", ["Transcripts:WhenMissing"] = "later" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var reasons = await ReasonsAsync(refused);
            Assert.Contains("teams or fireflies", reasons["Transcripts:Primary"], StringComparison.Ordinal);
            Assert.Contains("ask, other or nothing", reasons["Transcripts:WhenMissing"], StringComparison.Ordinal);
        }

        using var taken = await PutAsync(tray, new() { ["Transcripts:Primary"] = "Fireflies", ["Transcripts:WhenMissing"] = "OTHER" });

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        Assert.Equal(("fireflies", "other"), (json["Transcripts"]!["Primary"]!.GetValue<string>(), json["Transcripts"]!["WhenMissing"]!.GetValue<string>()));
        Assert.Equal("fireflies", Setting(await ReadAsync(tray), "Transcripts:Primary").GetProperty("saved").GetString());
    }

    // The route is a choice applied at restart, none by default; its help
    // says to create the key with the Read permission alone; a route saved with no workspace is refused, naming the workspace.
    [Fact]
    public async Task The_linear_route_is_a_choice_none_by_default_applied_at_restart_and_a_route_with_no_workspace_is_refused()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);
        var route = Setting(answer, "Sources:Linear:Route");
        var workspace = Setting(answer, "Sources:Linear:Workspace");

        Assert.Equal(("choice", "none", "default", "restart"), (route.GetProperty("kind").GetString(), route.GetProperty("value").GetString(), route.GetProperty("source").GetString(), route.GetProperty("applies").GetString()));
        Assert.Equal(["none", "key", "connector"], route.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("value").GetString()));
        Assert.Contains("LinearApiKey", route.GetProperty("help").GetString(), StringComparison.Ordinal);
        Assert.Contains("Read", route.GetProperty("help").GetString(), StringComparison.Ordinal);
        Assert.Equal(("text", JsonValueKind.Null, "restart"), (workspace.GetProperty("kind").GetString(), workspace.GetProperty("value").ValueKind, workspace.GetProperty("applies").GetString()));

        using (var unknown = await PutAsync(tray, new() { ["Sources:Linear:Route"] = "jira" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
            Assert.Contains("none, key or connector", (await ReasonsAsync(unknown))["Sources:Linear:Route"], StringComparison.Ordinal);
        }

        using (var noWorkspace = await PutAsync(tray, new() { ["Sources:Linear:Route"] = "key" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noWorkspace.StatusCode);
            Assert.Contains("Sources:Linear:Workspace", (await ReasonsAsync(noWorkspace))["Sources:Linear:Route"], StringComparison.Ordinal);
        }

        using var taken = await PutAsync(tray, new() { ["Sources:Linear:Route"] = "Connector", ["Sources:Linear:Workspace"] = "example" });

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        Assert.Equal(("connector", "example"), (json["Sources"]!["Linear"]!["Route"]!.GetValue<string>(), json["Sources"]!["Linear"]!["Workspace"]!.GetValue<string>()));
    }

    [Fact]
    public async Task With_the_calendar_never_read_the_transcript_source_choices_are_inactive_and_the_days_a_missing_one_is_listed_still_apply()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["Calendar:ReadEveryMinutes"] = "0" });
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);

        Assert.True(Setting(answer, "Transcripts:Primary").GetProperty("inactive").GetBoolean());
        Assert.True(Setting(answer, "Transcripts:WhenMissing").GetProperty("inactive").GetBoolean());
        // No meeting is watched without the calendar, but the poll still skips the missing ones kept from before.
        Assert.False(Setting(answer, "Transcripts:MissingDaysKept").GetProperty("inactive").GetBoolean());
    }

    [Fact]
    public async Task The_ignored_suggestions_that_hide_a_type_are_a_whole_number_of_at_least_1_8_by_default_applied_at_once()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var hide = Setting(await ReadAsync(tray), "Suggestions:HideAfterIgnored");

        Assert.Equal(("number", "8", "default", "now"), (hide.GetProperty("kind").GetString(), hide.GetProperty("value").GetString(), hide.GetProperty("source").GetString(), hide.GetProperty("applies").GetString()));

        foreach (var wrong in new[] { "0", "eight", "-3" })
        {
            using var refused = await tray.PutAsJsonAsync("/tray/settings", new { values = new Dictionary<string, object> { ["Suggestions:HideAfterIgnored"] = wrong } }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using var saved = await tray.PutAsJsonAsync("/tray/settings", new { values = new Dictionary<string, object> { ["Suggestions:HideAfterIgnored"] = "3" } }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        // Applied at once: the value in use is the one saved, with nothing pending for a restart.
        var after = Setting(await ReadAsync(tray), "Suggestions:HideAfterIgnored");
        Assert.Equal(("3", "store", false), (after.GetProperty("value").GetString(), after.GetProperty("source").GetString(), after.GetProperty("pending").GetBoolean()));
    }

    [Fact]
    public async Task The_folder_view_is_a_choice_off_by_default_that_applies_at_once_and_a_value_saved_is_read_back()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var view = Setting(await ReadAsync(tray), "Panel:FolderView");

        Assert.Equal("choice", view.GetProperty("kind").GetString());
        Assert.Equal("false", view.GetProperty("value").GetString());
        Assert.Equal("default", view.GetProperty("source").GetString());
        Assert.Equal("now", view.GetProperty("applies").GetString());
        Assert.Equal(["false", "true"], view.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("value").GetString()));

        using var saved = await tray.PutAsJsonAsync("/tray/settings", new { values = new Dictionary<string, object> { ["Panel:FolderView"] = "TRUE" } }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("true", Setting(await ReadAsync(tray), "Panel:FolderView").GetProperty("value").GetString());
    }

    [Fact]
    public async Task The_provider_is_chosen_among_the_measured_providers_each_with_its_pinned_model_and_its_last_measurement()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var provider = Setting(await ReadAsync(tray), "Extraction:Provider");

        Assert.Equal("choice", provider.GetProperty("kind").GetString());
        Assert.Equal("Foundry", provider.GetProperty("value").GetString());
        var choices = provider.GetProperty("choices").EnumerateArray().ToList();
        Assert.Equal(["Foundry", "Anthropic", "ClaudeSubscription", "Cursor"], choices.Select(c => c.GetProperty("value").GetString()));
        Assert.DoesNotContain(choices, c => c.GetProperty("value").GetString() == "File");
        Assert.Contains("gpt-6.1-terra", Detail(choices, "Foundry"), StringComparison.Ordinal);
        Assert.Contains("claude-sonnet-5-5", Detail(choices, "Anthropic"), StringComparison.Ordinal);
        Assert.Contains("claude-sonnet-5-5", Detail(choices, "ClaudeSubscription"), StringComparison.Ordinal);
        Assert.Contains("grok-4.7-high", Detail(choices, "Cursor"), StringComparison.Ordinal);
        Assert.Contains("through Microsoft Foundry", Detail(choices, "Foundry"), StringComparison.Ordinal);
        Assert.Contains("through the Anthropic API", Detail(choices, "Anthropic"), StringComparison.Ordinal);
        Assert.Contains("through Claude Code", Detail(choices, "ClaudeSubscription"), StringComparison.Ordinal);
        Assert.Contains("through the Cursor CLI", Detail(choices, "Cursor"), StringComparison.Ordinal);
        Assert.All(choices, c => Assert.Contains("measured by the evaluation", c.GetProperty("detail").GetString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Writing_replaces_the_copy_in_loom_json_keeping_unknown_keys_and_their_order_and_the_previous_file_as_bak()
    {
        const string original = """
            {
              "Zeta": 1,
              "StartOfDay": "09:00",
              "Custom": { "Nested": true, "List": [3, 2, 1] },
              "Sources": { "Ado": { "Unknown": "kept" } },
              "Alpha": "Città"
            }
            """;
        await WriteUserFileAsync(original);
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        _ = await ReadAsync(tray);
        var copyAtStart = await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken);

        using var response = await PutAsync(tray, new()
        {
            ["StartOfDay"] = "08:30",
            ["DigestTimes"] = new JsonArray("08:30", "13:00"),
            ["Sources:Ado:Organization"] = "example-org",
            ["QuickAddHotkey"] = "Ctrl+Shift+K",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var written = await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken);
        var json = JsonNode.Parse(written)!.AsObject();
        Assert.Equal(["Zeta", "StartOfDay", "Custom", "Sources", "Alpha"], json.Select(p => p.Key).Take(5));
        Assert.Equal("08:30", json["StartOfDay"]!.GetValue<string>());
        Assert.Equal(["08:30", "13:00"], json["DigestTimes"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["Unknown", "Organization"], json["Sources"]!["Ado"]!.AsObject().Select(p => p.Key));
        Assert.Equal("Ctrl+Shift+K", json["QuickAddHotkey"]!.GetValue<string>());
        Assert.Equal("example-org", json["Sources"]!["Ado"]!["Organization"]!.GetValue<string>());
        Assert.Equal("""{"Nested":true,"List":[3,2,1]}""", json["Custom"]!.ToJsonString());
        Assert.Equal(1, json["Zeta"]!.GetValue<int>());
        Assert.Contains("\"Città\"", written, StringComparison.Ordinal);
        Assert.Contains("\"Ctrl+Shift+K\"", written, StringComparison.Ordinal);
        Assert.Equal(copyAtStart, await File.ReadAllTextAsync(Backup, TestContext.Current.CancellationToken));

        // Atomic: the temporary file went to its place; nothing else is left in the folder.
        Assert.Equal(
            ["loom.json", "loom.json.bak", "secrets.json"],
            Directory.GetFiles(ConfigDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_change_saved_shows_for_the_next_start_until_a_restart_puts_it_in_use()
    {
        using (var daemon = new DaemonFactory(_root.Path))
        {
            using var tray = Tray(daemon);

            using var response = await PutAsync(tray, new() { ["PollIntervalMinutes"] = "20", ["StartOfDay"] = "07:45" });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
            Assert.True(answer.GetProperty("restartNeeded").GetBoolean());
            var poll = Setting(answer, "PollIntervalMinutes");
            Assert.Equal("15", poll.GetProperty("value").GetString());
            Assert.True(poll.GetProperty("pending").GetBoolean());
            Assert.Equal("20", poll.GetProperty("saved").GetString());
            Assert.False(Setting(answer, "TimeZone").GetProperty("pending").GetBoolean());

            // Read again, the page finds the same: what is saved is told apart from what is in use.
            var again = await ReadAsync(tray);
            Assert.True(again.GetProperty("restartNeeded").GetBoolean());
            Assert.Equal("07:45", Setting(again, "StartOfDay").GetProperty("saved").GetString());
        }

        using var restarted = new DaemonFactory(_root.Path);
        using var after = Tray(restarted);
        var read = await ReadAsync(after);

        Assert.False(read.GetProperty("restartNeeded").GetBoolean());
        var started = Setting(read, "PollIntervalMinutes");
        Assert.Equal("20", started.GetProperty("value").GetString());
        Assert.Equal("store", started.GetProperty("source").GetString());
        Assert.False(started.GetProperty("pending").GetBoolean());
        Assert.Equal("07:45", Setting(read, "StartOfDay").GetProperty("value").GetString());
        Assert.Equal(TimeSpan.FromMinutes(20), restarted.Services.GetRequiredService<PollSchedule>().Interval);
    }

    [Fact]
    public async Task One_bad_value_refuses_the_whole_change_with_each_reason_and_writes_nothing()
    {
        await WriteUserFileAsync("""{ "UserName": "Dario Conti", "StartOfDay": "09:00" }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        var before = await FilesAsync();

        using var response = await PutAsync(tray, new()
        {
            ["StartOfDay"] = "9am",
            ["PollIntervalMinutes"] = "5",
            ["DigestTimes"] = new JsonArray("09:00", "two"),
            ["QuickAddHotkey"] = "Ctrl+Alt",
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var reasons = await ReasonsAsync(response);
        Assert.Equal(["DigestTimes", "QuickAddHotkey", "StartOfDay"], reasons.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("9am", reasons["StartOfDay"], StringComparison.Ordinal);
        Assert.Contains("HH:mm", reasons["StartOfDay"], StringComparison.Ordinal);
        Assert.Contains("two", reasons["DigestTimes"], StringComparison.Ordinal);
        Assert.Contains("Ctrl+Alt", reasons["QuickAddHotkey"], StringComparison.Ordinal);
        Assert.Equal(before, await FilesAsync());
        Assert.Equal("15", Setting(await ReadAsync(tray), "PollIntervalMinutes").GetProperty("value").GetString());
    }

    [Fact]
    public async Task The_sessions_folders_are_one_list_that_starts_from_the_single_folder_of_earlier_versions_and_takes_only_full_paths()
    {
        // The daemon is given the single Sources:ClaudeCode:ProjectsFolder of earlier versions (DaemonFactory).
        await WriteUserFileAsync("""{ "UserName": "Dario Conti" }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        var folders = Setting(await ReadAsync(tray), "Sources:ClaudeCode:ProjectsFolders");
        Assert.Equal("list", folders.GetProperty("kind").GetString());
        Assert.Equal([daemon.ProjectsDir], folders.GetProperty("value").EnumerateArray().Select(v => v.GetString()));
        var before = await FilesAsync();

        using (var refused = await PutAsync(tray, new() { ["Sources:ClaudeCode:ProjectsFolders"] = new JsonArray(daemon.ProjectsDir, "wsl/projects") }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var reasons = await ReasonsAsync(refused);
            Assert.Contains("wsl/projects", reasons["Sources:ClaudeCode:ProjectsFolders"], StringComparison.Ordinal);
            Assert.Equal(before, await FilesAsync());
        }

        var wsl = Path.Combine(_root.Path, "wsl-projects");
        using var taken = await PutAsync(tray, new() { ["Sources:ClaudeCode:ProjectsFolders"] = new JsonArray(daemon.ProjectsDir, wsl) });
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        Assert.Equal([daemon.ProjectsDir, wsl], json["Sources"]!["ClaudeCode"]!["ProjectsFolders"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task A_single_folder_an_earlier_version_saved_becomes_the_list_and_its_key_is_retired_from_the_store_and_the_copy()
    {
        var former = Path.Combine(_root.Path, "elsewhere", "projects");
        await WriteUserFileAsync($$"""{ "UserName": "Dario Conti", "Sources": { "ClaudeCode": { "ProjectsFolder": {{JsonSerializer.Serialize(former)}} } } }""");
        using var daemon = new DaemonFactory(_root.Path);
        var db = new LoomPaths(daemon.ConfigDir, daemon.DataDir).DatabaseFile;
        Directory.CreateDirectory(daemon.DataDir);
        var settings = SqliteStore.Open(db).Settings(new OwnerId(daemon.Owner));
        settings.Save(
            new Dictionary<string, string?> { ["Sources:ClaudeCode:ProjectsFolder"] = JsonSerializer.Serialize(former) }, daemon.Time.GetUtcNow());

        using var tray = Tray(daemon);
        var folders = Setting(await ReadAsync(tray), "Sources:ClaudeCode:ProjectsFolders");
        Assert.Equal("store", folders.GetProperty("source").GetString());
        Assert.Equal([former], folders.GetProperty("value").EnumerateArray().Select(v => v.GetString()));
        Assert.False(settings.Read().ContainsKey("Sources:ClaudeCode:ProjectsFolder"));

        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        var claudeCode = json["Sources"]!["ClaudeCode"]!.AsObject();
        Assert.False(claudeCode.ContainsKey("ProjectsFolder"));
        Assert.Equal([former], claudeCode["ProjectsFolders"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    // A list of full paths and a switch apart from Claude Code's, applied at
    // restart, each checked as the daemon checks it at start.
    [Fact]
    public async Task The_codex_sessions_folders_and_switch_are_a_list_of_full_paths_and_a_choice_read_them_by_default_applied_at_restart()
    {
        await WriteUserFileAsync("""{ "UserName": "Dario Conti" }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);
        var folders = Setting(answer, "Sources:Codex:SessionsFolders");
        var codex = Setting(answer, "Sources:Codex:Enabled");

        Assert.Equal(("list", "Codex sessions folders", "restart"), (folders.GetProperty("kind").GetString(), folders.GetProperty("label").GetString(), folders.GetProperty("applies").GetString()));
        Assert.Equal([daemon.CodexSessionsDir], folders.GetProperty("value").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(("choice", "Codex sessions", "true", "restart"), (codex.GetProperty("kind").GetString(), codex.GetProperty("label").GetString(), codex.GetProperty("value").GetString(), codex.GetProperty("applies").GetString()));
        Assert.Equal(
            [("true", "Read them"), ("false", "Do not read them")],
            codex.GetProperty("choices").EnumerateArray().Select(c => (c.GetProperty("value").GetString(), c.GetProperty("label").GetString())));
        var before = await FilesAsync();

        using (var refused = await PutAsync(tray, new()
        {
            ["Sources:Codex:SessionsFolders"] = new JsonArray(daemon.CodexSessionsDir, "wsl/sessions"),
            ["Sources:Codex:Enabled"] = "maybe",
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var reasons = await ReasonsAsync(refused);
            Assert.Contains("wsl/sessions", reasons["Sources:Codex:SessionsFolders"], StringComparison.Ordinal);
            Assert.Contains("true or false", reasons["Sources:Codex:Enabled"], StringComparison.Ordinal);
            Assert.Equal(before, await FilesAsync());
        }

        var wsl = Path.Combine(_root.Path, "wsl-codex", "sessions");
        using var taken = await PutAsync(tray, new()
        {
            ["Sources:Codex:SessionsFolders"] = new JsonArray(daemon.CodexSessionsDir, wsl),
            ["Sources:Codex:Enabled"] = "False",
        });

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        Assert.Equal([daemon.CodexSessionsDir, wsl], json["Sources"]!["Codex"]!["SessionsFolders"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("false", json["Sources"]!["Codex"]!["Enabled"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("TimeZone", "Nowhere/Atlantis")]
    [InlineData("PollIntervalMinutes", "0")]
    [InlineData("PollIntervalMinutes", "a quarter")]
    [InlineData("Extraction:Provider", "Gemini")]
    public async Task A_value_the_daemon_would_refuse_at_start_is_refused_with_the_daemons_own_reason(string key, string value)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        var before = await FilesAsync();

        using var response = await PutAsync(tray, new() { [key] = value });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var reason = Assert.Single(await ReasonsAsync(response));
        Assert.Equal(key, reason.Key);
        Assert.Contains(key, reason.Value, StringComparison.Ordinal);
        Assert.Equal(before, await FilesAsync());
    }

    [Theory]
    [InlineData("Ctrl+Alt+L", "Ctrl+Alt+L")]
    [InlineData("ctrl+alt+l", "Ctrl+Alt+L")]
    [InlineData(" Alt + Shift + F7 ", "Alt+Shift+F7")]
    [InlineData("Win+Ctrl+0", "Ctrl+Win+0")]
    [InlineData("Ctrl+F24", "Ctrl+F24")]
    [InlineData("none", "none")]
    [InlineData(" NONE ", "none")]
    public async Task A_quick_add_shortcut_is_written_in_one_form(string typed, string written)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        using var response = await PutAsync(tray, new() { ["QuickAddHotkey"] = typed });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(written, JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!["QuickAddHotkey"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_switch_for_sessions_and_what_a_line_with_no_date_does_are_choices_the_daemon_checks_as_at_start()
    {
        await WriteUserFileAsync("""{ "Sources": { "ClaudeCode": { "Enabled": true } } }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        var answer = await ReadAsync(tray);
        var sessions = Setting(answer, "Sources:ClaudeCode:Enabled");
        var noDate = Setting(answer, "QuickAdd:NoDate");
        Assert.Equal("choice", sessions.GetProperty("kind").GetString());
        Assert.Equal("true", sessions.GetProperty("value").GetString());
        Assert.Equal("store", sessions.GetProperty("source").GetString());
        Assert.Equal(["true", "false"], sessions.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("value").GetString()));
        Assert.Equal("choice", noDate.GetProperty("kind").GetString());
        Assert.Equal("digest", noDate.GetProperty("value").GetString());
        Assert.Equal(["digest", "ask", "list"], noDate.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("value").GetString()));
        Assert.All(
            noDate.GetProperty("choices").EnumerateArray().Concat(sessions.GetProperty("choices").EnumerateArray()),
            c => Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("label").GetString())));

        using (var refused = await PutAsync(tray, new() { ["QuickAdd:NoDate"] = "sometimes", ["Sources:ClaudeCode:Enabled"] = "maybe" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var reasons = await ReasonsAsync(refused);
            Assert.Contains("digest, ask or list", reasons["QuickAdd:NoDate"], StringComparison.Ordinal);
            Assert.Contains("true or false", reasons["Sources:ClaudeCode:Enabled"], StringComparison.Ordinal);
        }

        using var taken = await PutAsync(tray, new() { ["QuickAdd:NoDate"] = "LIST", ["Sources:ClaudeCode:Enabled"] = "False" });

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!;
        Assert.Equal("list", json["QuickAdd"]!["NoDate"]!.GetValue<string>());
        Assert.Equal("false", json["Sources"]!["ClaudeCode"]!["Enabled"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("L")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Shift+L")]
    [InlineData("Ctrl+Ctrl+L")]
    [InlineData("Ctrl+Alt+Space")]
    [InlineData("Ctrl+F25")]
    [InlineData("Ctrl+Alt+LL")]
    [InlineData("Ctrl-Alt-L")]
    public async Task A_quick_add_shortcut_that_is_not_modifiers_then_one_key_is_refused(string typed)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        using var response = await PutAsync(tray, new() { ["QuickAddHotkey"] = typed });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Ctrl+Alt+L", Assert.Single(await ReasonsAsync(response)).Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_setting_the_environment_sets_is_shown_read_only_and_a_change_to_it_is_refused()
    {
        await WriteUserFileAsync("""{ "PollIntervalMinutes": 30 }""");
        using var daemon = new DaemonFactory(_root.Path, environment: new Dictionary<string, string?> { ["PollIntervalMinutes"] = "5" });
        using var tray = Tray(daemon);
        var before = await FilesAsync();

        var poll = Setting(await ReadAsync(tray), "PollIntervalMinutes");
        Assert.Equal("5", poll.GetProperty("value").GetString());
        Assert.Equal("environment", poll.GetProperty("source").GetString());
        Assert.True(poll.GetProperty("readOnly").GetBoolean());

        using var response = await PutAsync(tray, new() { ["PollIntervalMinutes"] = "10", ["StartOfDay"] = "08:00" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var reason = Assert.Single(await ReasonsAsync(response));
        Assert.Equal("PollIntervalMinutes", reason.Key);
        Assert.Contains("environment", reason.Value, StringComparison.Ordinal);
        Assert.Equal(before, await FilesAsync());
        Assert.Equal(30, JsonNode.Parse(before.File!)!["PollIntervalMinutes"]!.GetValue<int>());
    }

    [Fact]
    public async Task Secrets_pins_and_keys_that_are_not_settings_are_never_written_and_secrets_json_is_left_as_it_was()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        var secretsFile = Path.Combine(ConfigDir, "secrets.json");
        var secrets = JsonNode.Parse(await File.ReadAllTextAsync(secretsFile, TestContext.Current.CancellationToken))!.AsObject();
        secrets["AnthropicApiKey"] = "sk-example-not-a-key";
        await File.WriteAllTextAsync(secretsFile, secrets.ToJsonString(), TestContext.Current.CancellationToken);
        var secretsBefore = await File.ReadAllBytesAsync(secretsFile, TestContext.Current.CancellationToken);
        var before = await FilesAsync();

        foreach (var key in new[] { "AdoPat", "LocalApiToken", "Extraction:Anthropic:Model", "GroupingWindowMinutes", "Port" })
        {
            using var refused = await PutAsync(tray, new() { [key] = "1" });

            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal(key, Assert.Single(await ReasonsAsync(refused)).Key);
        }

        Assert.Equal(before, await FilesAsync());

        using var taken = await PutAsync(tray, new() { ["Extraction:Provider"] = "Anthropic" });

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        var written = await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken);
        var json = JsonNode.Parse(written)!.AsObject();
        Assert.Equal("""{"Provider":"Anthropic"}""", json["Extraction"]!.ToJsonString());
        Assert.All(["AdoPat", "LocalApiToken", "AnthropicApiKey", "GroupingWindowMinutes", "Port"], key => Assert.Null(json[key]));
        Assert.DoesNotContain(daemon.Token, written, StringComparison.Ordinal);
        Assert.Equal(secretsBefore, await File.ReadAllBytesAsync(secretsFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Clearing_a_setting_removes_it_from_the_store_so_that_its_default_applies_again()
    {
        await WriteUserFileAsync("""{ "UserName": "Dario Conti", "Sources": { "Ado": { "Organization": "example-org" } }, "DigestTimes": ["10:00"] }""");
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        using var response = await PutAsync(tray, new() { ["Sources:Ado:Organization"] = null, ["DigestTimes"] = new JsonArray() });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = SqliteStore.Open(Path.Combine(daemon.DataDir, "loom.db")).Settings(new OwnerId("dario")).Read();
        Assert.Equal(["UserName"], rows.Keys);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!.AsObject();
        Assert.Null(json["Sources"]!["Ado"]);
        Assert.Equal(["09:00", "14:00"], json["DigestTimes"]!.AsArray().Select(n => n!.GetValue<string>()));
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(["09:00", "14:00"], Setting(answer, "DigestTimes").GetProperty("saved").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(JsonValueKind.Null, Setting(answer, "Sources:Ado:Organization").GetProperty("saved").ValueKind);
        Assert.True(Setting(answer, "Sources:Ado:Organization").GetProperty("pending").GetBoolean());
    }

    [Fact]
    public async Task A_loom_json_that_is_not_json_is_left_untouched_and_the_change_refused_naming_it()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        _ = await ReadAsync(tray);
        await WriteUserFileAsync("""{ "StartOfDay": "09:00", """);

        using var response = await PutAsync(tray, new() { ["StartOfDay"] = "08:00" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var reason = Assert.Single(await ReasonsAsync(response));
        Assert.Equal(string.Empty, reason.Key);
        Assert.Contains("loom.json", reason.Value, StringComparison.Ordinal);
        Assert.Equal("""{ "StartOfDay": "09:00", """, await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_change_that_would_stop_the_daemon_at_its_next_start_is_refused_even_when_the_bad_value_is_not_the_one_changed()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);
        _ = await ReadAsync(tray);

        // Written by hand while the daemon runs: the daemon would not start on it.
        await WriteUserFileAsync("""{ "StaleAfterDays": "a week" }""");

        using var response = await PutAsync(tray, new() { ["StartOfDay"] = "08:00" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("StaleAfterDays", Assert.Single(await ReasonsAsync(response)).Value, StringComparison.Ordinal);
        Assert.Equal("""{ "StaleAfterDays": "a week" }""", await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task On_linux_the_written_loom_json_keeps_the_owner_only_mode_of_the_file_it_replaces()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes do not exist on Windows; the gate runs this on Linux.");
            return;
        }

        await WriteUserFileAsync("""{ "StartOfDay": "09:00" }""");
        File.SetUnixFileMode(UserFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Tray(daemon);

        using var response = await PutAsync(tray, new() { ["StartOfDay"] = "08:00" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(UserFile));
    }

    [Fact]
    public async Task The_panels_cookie_reads_and_writes_the_settings_and_another_origin_is_refused()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var panel = await SignedInAsync(daemon);

        using var read = await panel.GetAsync(new Uri("/tray/settings", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        using var written = await PutAsync(panel, new() { ["StartOfDay"] = "08:15" });
        Assert.Equal(HttpStatusCode.OK, written.StatusCode);

        panel.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var foreign = await PutAsync(panel, new() { ["StartOfDay"] = "06:00" });
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal("08:15", JsonNode.Parse(await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken))!["StartOfDay"]!.GetValue<string>());
    }

    [Fact]
    public async Task Restart_answers_then_stops_the_daemon_leaving_the_mark_the_tray_takes_once()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var panel = await SignedInAsync(daemon);
        var lifetime = daemon.Services.GetRequiredService<IHostApplicationLifetime>();

        using var response = await panel.PostAsync(new Uri("/tray/restart", UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await Eventually.HoldsAsync(() => Task.FromResult(lifetime.ApplicationStopped.IsCancellationRequested), "the daemon stopped");
        Assert.True(RestartMarker.Take(daemon.DataDir), "the tray found no restart asked");
        Assert.False(RestartMarker.Take(daemon.DataDir), "the tray would start the daemon twice");
    }

    [Fact]
    public async Task A_daemon_that_starts_clears_a_restart_mark_left_behind_so_that_the_tray_never_restarts_it_on_an_old_one()
    {
        using (var first = new DaemonFactory(_root.Path))
        {
            using var panel = await SignedInAsync(first);
            // Taken before the restart: once the daemon has stopped, its services are disposed and can no longer be asked.
            var lifetime = first.Services.GetRequiredService<IHostApplicationLifetime>();
            using var response = await panel.PostAsync(new Uri("/tray/restart", UriKind.Relative), null, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            await Eventually.HoldsAsync(() => Task.FromResult(lifetime.ApplicationStopped.IsCancellationRequested), "the daemon stopped");
        }

        // Started by hand (no tray took the mark): the mark is the old restart's, not a new one.
        using var second = new DaemonFactory(_root.Path);
        _ = second.Token;

        Assert.False(RestartMarker.Take(second.DataDir));
    }

    [Fact]
    public async Task Restart_is_refused_from_another_origin_and_without_a_credential_and_the_daemon_runs_on()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var anonymous = Plain(daemon);
        using var foreign = Tray(daemon);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        var lifetime = daemon.Services.GetRequiredService<IHostApplicationLifetime>();

        using var refused = await anonymous.PostAsync(new Uri("/tray/restart", UriKind.Relative), null, TestContext.Current.CancellationToken);
        using var forbidden = await foreign.PostAsync(new Uri("/tray/restart", UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested, "the daemon is stopping");
        Assert.False(RestartMarker.Take(daemon.DataDir));
    }

    // loom.json and loom.json.bak as they are (null: no file), to show that a refused change wrote neither.
    private async Task<(string? File, string? Backup)> FilesAsync() =>
        (File.Exists(UserFile) ? await File.ReadAllTextAsync(UserFile, TestContext.Current.CancellationToken) : null,
         File.Exists(Backup) ? await File.ReadAllTextAsync(Backup, TestContext.Current.CancellationToken) : null);

    private async Task WriteUserFileAsync(string text)
    {
        Directory.CreateDirectory(ConfigDir);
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

    // The refusal's reasons by setting key; a reason about loom.json as a whole has the empty key.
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

    private static string Detail(IEnumerable<JsonElement> choices, string value) =>
        choices.Single(c => c.GetProperty("value").GetString() == value).GetProperty("detail").GetString()!;

    private static HttpClient Plain(DaemonFactory daemon) =>
        daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    private static HttpClient Tray(DaemonFactory daemon)
    {
        var client = Plain(daemon);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return client;
    }

    private static async Task<HttpClient> SignedInAsync(DaemonFactory daemon)
    {
        using var http = Plain(daemon);
        using var opened = await http.PostAsync(
            new Uri("/panel/session", UriKind.Relative), JsonContent.Create(new { token = daemon.Token }), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        var panel = Plain(daemon);
        panel.DefaultRequestHeaders.Add("Cookie", Assert.Single(opened.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return panel;
    }
}
