using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Loom.Host;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The daemon's side of the tray owning it: the tray's "Quit loom" asks
/// <c>POST /tray/shutdown</c>, with the token only, and the daemon stops once it has answered; a daemon the tray started
/// has no console, so it writes its log to <c>loom.log</c> in its data folder, rolled over by size.
/// </summary>
public sealed class DaemonLifecycleTests : IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task Shutdown_with_the_token_answers_then_stops_the_daemon_which_releases_its_files()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Client(daemon);
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        var lifetime = daemon.Services.GetRequiredService<IHostApplicationLifetime>();

        using var response = await tray.PostAsync(new Uri("/tray/shutdown", UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await Eventually.HoldsAsync(() => Task.FromResult(lifetime.ApplicationStopped.IsCancellationRequested), "the daemon stopped");
        await Eventually.HoldsAsync(() => Task.FromResult(LockIsFree(daemon)), "the daemon released its instance lock");
    }

    [Fact]
    public async Task Shutdown_is_refused_with_the_panels_cookie_a_wrong_token_or_nothing_and_the_daemon_runs_on()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var anonymous = Client(daemon);
        using var wrongToken = Client(daemon);
        wrongToken.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token");
        using var panel = await SignedInAsync(daemon);
        var lifetime = daemon.Services.GetRequiredService<IHostApplicationLifetime>();

        foreach (var client in new[] { anonymous, wrongToken, panel })
        {
            using var response = await client.PostAsync(new Uri("/tray/shutdown", UriKind.Relative), null, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested, "the daemon is stopping");
        using var flyout = await panel.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, flyout.StatusCode);
    }

    [Theory]
    [InlineData("/tray/shutdown/")]
    [InlineData("/TRAY/SHUTDOWN")]
    [InlineData("/Tray/Panel-Code")]
    public async Task The_token_only_routes_take_no_cookie_however_their_path_is_spelled(string path)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var panel = await SignedInAsync(daemon);
        var lifetime = daemon.Services.GetRequiredService<IHostApplicationLifetime>();

        using var response = await panel.PostAsync(new Uri(path, UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested, "the daemon is stopping");
    }

    [Theory]
    [InlineData("/TRAY/FLYOUT")]
    [InlineData("/Tray/Panel")]
    [InlineData("/MCP")]
    public async Task The_local_surfaces_ask_for_a_credential_however_their_path_is_spelled(string path)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var anonymous = Client(daemon);

        using var response = await anonymous.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Shutdown_from_another_origin_is_refused_even_with_the_token()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Client(daemon);
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        tray.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        var lifetime = daemon.Services.GetRequiredService<IHostApplicationLifetime>();

        using var response = await tray.PostAsync(new Uri("/tray/shutdown", UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested, "the daemon is stopping");
    }

    [Fact]
    public async Task A_daemon_told_to_log_to_a_file_writes_loom_log_in_its_data_folder_on_its_own_clock()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["LogToFile"] = "true" });
        _ = daemon.Token;
        var log = Path.Combine(daemon.DataDir, "loom.log");

        await Eventually.HoldsAsync(() => Task.FromResult(File.Exists(log)), "loom.log was written");
        var text = await ReadSharedAsync(log);

        Assert.Contains("loom started", text, StringComparison.Ordinal);
        Assert.StartsWith("2026-11-04", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_daemon_not_told_to_log_to_a_file_writes_none()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Client(daemon);
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var flyout = await tray.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(Path.Combine(daemon.DataDir, "loom.log")));
    }

    // The host adds the Windows event log as a logging provider by itself. loom keeps its own log, and a write the event log
    // refuses (a user without the right to write there) throws inside the logging call, which then replaces the answer of the
    // command that logged: an MCP client got a protocol error instead of the reason its command was refused.
    [Fact]
    public void The_daemon_writes_nothing_to_the_windows_event_log()
    {
        using var daemon = new DaemonFactory(_root.Path);

        var rules = daemon.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<LoggerFilterOptions>>().Value.Rules;

        Assert.Contains(rules, r => r.ProviderName == "EventLog" && r.CategoryName is null && r.LogLevel == LogLevel.None);
    }

    [Fact]
    public async Task The_log_file_rolls_over_at_its_size_and_keeps_one_previous_file()
    {
        var log = _root.File("loom.log");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));
        using (var provider = new FileLoggerProvider(log, time, maxBytes: 400))
        {
            var logger = provider.CreateLogger("Loom.Host.PollLoop");
            for (var i = 0; i < 40; i++)
            {
                logger.Log(LogLevel.Information, default, i, null, (number, _) => $"Entry {number:00} of the poll");
            }
        }

        var current = await ReadSharedAsync(log);
        var previous = await ReadSharedAsync(_root.File("loom.1.log"));

        Assert.Equal(["loom.1.log", "loom.log"], Directory.GetFiles(_root.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains("Entry 39 of the poll", current, StringComparison.Ordinal);
        Assert.DoesNotContain("Entry 39", previous, StringComparison.Ordinal);
        Assert.Contains("Entry", previous, StringComparison.Ordinal);
        Assert.DoesNotContain("Entry 00", current + previous, StringComparison.Ordinal);
        Assert.True(new FileInfo(log).Length <= 400, $"loom.log is {new FileInfo(log).Length} bytes");
        Assert.True(new FileInfo(_root.File("loom.1.log")).Length <= 400);
        Assert.All(current.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.StartsWith("2026-11-04T09:30:00", line, StringComparison.Ordinal));
        Assert.DoesNotContain("\r", current, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_entry_with_an_exception_writes_the_exception_under_it()
    {
        var log = _root.File("loom.log");
        var failure = new InvalidOperationException("The store is closed.");
        using (var provider = new FileLoggerProvider(log, TimeProvider.System))
        {
            provider.CreateLogger("Loom.Host.PollLoop").Log(LogLevel.Error, default, "The poll failed", failure, (state, _) => state);
        }

        var text = await ReadSharedAsync(log);

        Assert.Contains("fail", text, StringComparison.Ordinal);
        Assert.Contains("Loom.Host.PollLoop", text, StringComparison.Ordinal);
        Assert.Contains("The poll failed", text, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException: The store is closed.", text, StringComparison.Ordinal);
    }

    private static HttpClient Client(DaemonFactory daemon) =>
        daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    private static async Task<HttpClient> SignedInAsync(DaemonFactory daemon)
    {
        using var http = Client(daemon);
        using var opened = await http.PostAsync(
            new Uri("/panel/session", UriKind.Relative), JsonContent.Create(new { token = daemon.Token }), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        var panel = Client(daemon);
        panel.DefaultRequestHeaders.Add("Cookie", Assert.Single(opened.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return panel;
    }

    private static bool LockIsFree(DaemonFactory daemon)
    {
        using var probe = SingleInstanceLock.TryAcquire(new LoomPaths(daemon.ConfigDir, daemon.DataDir).LockFile);
        return probe is not null;
    }

    // Read as a user's editor would, while the daemon may still have it open.
    private static async Task<string> ReadSharedAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }
}
