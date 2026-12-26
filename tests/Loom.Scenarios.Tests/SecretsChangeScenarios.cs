using System.Text;
using System.Text.Json.Nodes;
using Loom.Shell.Windows.TrayApi;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Loom.Scenarios.Tests;

/// <summary>
/// A <c>secrets.json</c> changed while the daemon runs: the daemon reads
/// it once, as it starts, so the tray's read of where the settings come from says that the file changed, and offers a
/// restart only when the next start would take the file. Read through the tray's own client, as the tray reads it.
/// </summary>
public sealed class SecretsChangeScenarios : IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_secrets_json_unchanged_since_the_start_gives_the_tray_nothing_to_say()
    {
        using var daemon = new DaemonFactory(_root.Path);

        var source = await TrayClient(daemon).GetSettingsSourceAsync(Ct);

        Assert.Null(source.Secrets);
    }

    [Fact]
    public async Task A_key_renewed_while_loom_runs_offers_a_restart_from_the_tray_menu_in_a_line_that_fits_the_tooltip()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        Assert.Null((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        await EditSecretsAsync(daemon, secrets => secrets["AdoPat"] = "renewed-not-a-real-pat");
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.True(change.Restart);
        Assert.Null(change.Reason);
        Assert.Contains("secrets.json", change.Line, StringComparison.Ordinal);
        Assert.Contains("Restart loom", change.Line, StringComparison.Ordinal);
        // The tooltip holds 127 characters, "loom" and a line break first.
        Assert.True(change.Line.Length <= 120, $"the line is {change.Line.Length} characters long");
    }

    [Fact]
    public async Task A_file_saved_back_to_the_bytes_it_had_at_the_start_is_unchanged()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);
        var original = await File.ReadAllBytesAsync(SecretsFile(daemon), Ct);

        await EditSecretsAsync(daemon, secrets => secrets["AdoPat"] = "renewed-not-a-real-pat");
        Assert.NotNull((await tray.GetSettingsSourceAsync(Ct)).Secrets);
        await File.WriteAllBytesAsync(SecretsFile(daemon), original, Ct);

        Assert.Null((await tray.GetSettingsSourceAsync(Ct)).Secrets);
    }

    [Fact]
    public async Task A_file_that_is_not_json_is_not_offered_a_restart_and_the_tray_is_told_why()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);

        await File.WriteAllTextAsync(SecretsFile(daemon), """{ "AdoPat": "half-saved""", new UTF8Encoding(false), Ct);
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.False(change.Restart);
        Assert.Contains("would not start", change.Line, StringComparison.Ordinal);
        Assert.Contains("JSON", change.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_value_the_next_start_would_stop_on_is_not_offered_a_restart_and_the_reason_names_its_key()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);

        await EditSecretsAsync(daemon, secrets => secrets["PollIntervalMinutes"] = "often");
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.False(change.Restart);
        Assert.Contains("PollIntervalMinutes", change.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_without_the_local_api_token_in_use_is_not_offered_a_restart_since_the_tray_and_claude_code_would_lose_loom()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);

        await EditSecretsAsync(daemon, secrets => secrets.Remove("LocalApiToken"));
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.False(change.Restart);
        Assert.Contains("LocalApiToken", change.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("another-token-000000000000000000000000000000000")]
    [InlineData(null)]
    public async Task A_tray_refused_because_the_file_lost_the_token_in_use_says_so_in_a_line_that_fits_the_tooltip(string? inFile)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = daemon.CreateDefaultClient();
        // The tray reads the token from the file at every request.
        var tray = new TrayClient(http, () => new DaemonAddress(http.BaseAddress!, inFile));

        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => tray.GetSettingsSourceAsync(Ct));
        var line = TrayFailure.Line(refused);

        Assert.Contains("secrets.json does not hold the LocalApiToken in use", line, StringComparison.Ordinal);
        Assert.True(line.Length <= 127, $"the line is {line.Length} characters long");
    }

    [Fact]
    public async Task A_file_removed_is_a_change_not_offered_a_restart_since_the_next_start_would_write_a_new_token()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);

        File.Delete(SecretsFile(daemon));
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.False(change.Restart);
        Assert.Contains("LocalApiToken", change.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restart_from_the_tray_menu_stops_the_daemon_leaving_the_mark_the_tray_starts_it_again_on()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);
        var lifetime = daemon.Services.GetRequiredService<IHostApplicationLifetime>();

        await tray.RestartAsync(Ct);

        await Eventually.HoldsAsync(() => Task.FromResult(lifetime.ApplicationStopped.IsCancellationRequested), "the daemon stopped");
        Assert.True(RestartMarker.Take(daemon.DataDir), "the tray found no restart asked");
    }

    // The next start finds the token under its key in any case, as the configuration
    // reads it, so a file holding it so is offered the restart.
    [Fact]
    public async Task A_file_holding_the_token_in_use_under_its_key_in_another_case_is_offered_a_restart()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);

        await EditSecretsAsync(daemon, secrets =>
        {
            var token = secrets["LocalApiToken"]!.GetValue<string>();
            secrets.Remove("LocalApiToken");
            secrets["localApiToken"] = token;
        });
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.True(change.Restart, change.Reason);
        Assert.Null(change.Reason);
    }

    // The session feeds' two settings stop a start too, so a value the next start would
    // stop on is not offered a restart, and the reason names its key.
    [Theory]
    [InlineData("ProjectsFolders")]
    [InlineData("Enabled")]
    public async Task A_session_setting_the_next_start_would_stop_on_is_not_offered_a_restart_and_the_reason_names_its_key(string key)
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);

        await EditSecretsAsync(daemon, secrets => secrets["Sources"] = new JsonObject
        {
            ["ClaudeCode"] = key == "Enabled"
                ? new JsonObject { ["Enabled"] = "maybe" }
                : new JsonObject { ["ProjectsFolders"] = new JsonArray("projects") },
        });
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.False(change.Restart);
        Assert.Contains("Sources:ClaudeCode:" + key, change.Reason, StringComparison.Ordinal);
    }

    // The Codex sessions' two settings stop a start as Claude Code's do.
    [Theory]
    [InlineData("SessionsFolders")]
    [InlineData("Enabled")]
    public async Task A_codex_session_setting_the_next_start_would_stop_on_is_not_offered_a_restart_and_the_reason_names_its_key(string key)
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);

        await EditSecretsAsync(daemon, secrets => secrets["Sources"] = new JsonObject
        {
            ["Codex"] = key == "Enabled"
                ? new JsonObject { ["Enabled"] = "maybe" }
                : new JsonObject { ["SessionsFolders"] = new JsonArray("sessions") },
        });
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.False(change.Restart);
        Assert.Contains("Sources:Codex:" + key, change.Reason, StringComparison.Ordinal);
    }

    // Guard: a folder written whole is offered the restart.
    [Fact]
    public async Task A_session_folder_written_as_a_full_path_is_offered_a_restart()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var tray = TrayClient(daemon);
        _ = await tray.GetSettingsSourceAsync(Ct);

        await EditSecretsAsync(daemon, secrets => secrets["Sources"] = new JsonObject
        {
            ["ClaudeCode"] = new JsonObject { ["ProjectsFolders"] = new JsonArray(Path.Combine(_root.Path, "projects")) },
        });
        var change = Assert.IsType<SecretsChange>((await tray.GetSettingsSourceAsync(Ct)).Secrets);

        Assert.True(change.Restart, change.Reason);
    }

    private static string SecretsFile(DaemonFactory daemon) => Path.Combine(daemon.ConfigDir, "secrets.json");

    // As a user edits the file by hand: read, change, written whole.
    private static async Task EditSecretsAsync(DaemonFactory daemon, Action<JsonObject> edit)
    {
        var secrets = JsonNode.Parse(await File.ReadAllTextAsync(SecretsFile(daemon), Ct))!.AsObject();
        edit(secrets);
        await File.WriteAllTextAsync(SecretsFile(daemon), secrets.ToJsonString(), new UTF8Encoding(false), Ct);
    }

    private static TrayClient TrayClient(DaemonFactory daemon)
    {
        var http = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        return new TrayClient(http, () => new DaemonAddress(http.BaseAddress!, daemon.Token));
    }
}
