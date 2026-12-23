using System.Net;
using System.Net.Http.Headers;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>The daemon keeps a daily copy of its database: at start when the day has none, then once a day.</summary>
public sealed class DailyCopyScenarios : IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_daemon_copies_its_database_at_start_and_again_the_next_day()
    {
        using var daemon = new DaemonFactory(_root.Path);
        _ = daemon.Token;
        await CopiedAsync(daemon, "loom-2026-11-04.db");

        daemon.Time.Advance(TimeSpan.FromDays(1));

        await CopiedAsync(daemon, "loom-2026-11-05.db");
    }

    // 23:30 UTC on 4 November is already the 5th in Rome: the day is the user's.
    [Fact]
    public async Task The_day_of_a_copy_is_the_users()
    {
        var rome = OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Rome";
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["TimeZone"] = rome });
        daemon.Time.Advance(TimeSpan.FromHours(14));
        _ = daemon.Token;

        await CopiedAsync(daemon, "loom-2026-11-05.db");
        Assert.False(File.Exists(Path.Combine(Copies(daemon), "loom-2026-11-04.db")), "a copy was named after the UTC day");
    }

    // The folder's name is taken by a file, so no copy can be made until it goes: the daemon answers all the same, and the
    // copy is made at a later check of the same day.
    [Fact]
    public async Task A_copy_that_fails_does_not_stop_the_daemon_and_is_tried_again()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["LogToFile"] = "true" });
        Directory.CreateDirectory(daemon.DataDir);
        var inTheWay = Copies(daemon);
        await File.WriteAllBytesAsync(inTheWay, [1], TestContext.Current.CancellationToken);
        using var tray = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        await Eventually.HoldsAsync(async () => (await LogAsync(daemon)).Contains("daily copy", StringComparison.Ordinal), "the failed copy was logged");

        using var flyout = await tray.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, flyout.StatusCode);

        File.Delete(inTheWay);
        daemon.Time.Advance(TimeSpan.FromHours(1));
        await CopiedAsync(daemon, "loom-2026-11-04.db");
    }

    private static string Copies(DaemonFactory daemon) => Path.Combine(daemon.DataDir, "daily-copies");

    private static Task CopiedAsync(DaemonFactory daemon, string name) =>
        Eventually.HoldsAsync(() => Task.FromResult(File.Exists(Path.Combine(Copies(daemon), name))), $"{name} was written");

    private static async Task<string> LogAsync(DaemonFactory daemon)
    {
        var path = Path.Combine(daemon.DataDir, "loom.log");
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }
}
