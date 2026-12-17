using System.Text.Json;
using Loom.Host;
using Loom.Testing;
using Microsoft.Extensions.Configuration;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end: the daemon reads fake Teams chats on their own schedule, at
/// start and every <c>Chats:ReadEveryMinutes</c>; a read that fails shows on <c>get_status</c> as the record
/// <c>m365-chats</c>, and three in a row raise one notice naming "Teams chats". The daemon's clock starts on
/// Wednesday 2026-11-04 at 09:30.
/// </summary>
public sealed class ChatScenarios : IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_chats_are_read_at_start_and_every_30_minutes()
    {
        var chats = new FakeChats();
        using var daemon = new DaemonFactory(_root.Path, chats: chats);
        await using var mcp = await daemon.ConnectAsync();

        await SearchesAsync(chats, 1);
        Assert.Equal(1, chats.MeReads);

        daemon.Time.Advance(TimeSpan.FromMinutes(30));
        await SearchesAsync(chats, 2);
    }

    [Fact]
    public async Task Chats_ReadEveryMinutes_sets_how_often_the_chats_are_read()
    {
        var chats = new FakeChats();
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["Chats:ReadEveryMinutes"] = "10" }, chats: chats);
        await using var mcp = await daemon.ConnectAsync();
        await SearchesAsync(chats, 1);

        daemon.Time.Advance(TimeSpan.FromMinutes(10));

        await SearchesAsync(chats, 2);
    }

    [Fact]
    public async Task A_failing_read_shows_on_get_status_and_three_in_a_row_raise_one_notice_naming_teams_chats()
    {
        var chats = new FakeChats { SearchFailure = FakeChats.Unreachable };
        using var daemon = new DaemonFactory(_root.Path, chats: chats);
        await using var mcp = await daemon.ConnectAsync();

        await SearchesAsync(chats, 1);
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray()
                .Any(s => s.GetProperty("source").GetString() == "m365-chats"),
            "the chats' failure on get_status");
        var failing = (await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray()
            .Single(s => s.GetProperty("source").GetString() == "m365-chats");
        Assert.Equal("unreachable", failing.GetProperty("kind").GetString());

        daemon.Time.Advance(TimeSpan.FromMinutes(30));
        await SearchesAsync(chats, 2);
        daemon.Time.Advance(TimeSpan.FromMinutes(30));
        await SearchesAsync(chats, 3);

        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("list_decisions")).EnumerateArray().Any(d => d.GetProperty("source").GetString() == "m365-chats"),
            "the notice about the chats");
        var notice = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal("source_unreachable", notice.GetProperty("kind").GetString());
        // The source's words are the flyout's, not the decision's (as TrayScenarios reads the PR feed's notice).
        using var tray = TrayScenarios.Tray.Of(daemon);
        var flyout = Assert.IsType<JsonElement>(await tray.FlyoutAsync());
        var shown = Assert.Single(flyout.GetProperty("decisions").EnumerateArray());
        Assert.StartsWith("Teams chats cannot be read since ", shown.GetProperty("title").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_chats_are_read_every_30_minutes_unless_configured_0_never_on_the_calendar_reads_model()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), Settings(null).ReadEvery);
        Assert.Equal(TimeSpan.FromMinutes(45), Settings("45").ReadEvery);
        Assert.Equal(TimeSpan.Zero, Settings("0").ReadEvery);
        Assert.Equal("claude-haiku-5-5", Settings(null).Model);
        Assert.Null(Settings("0").CreatePort(null!, "unused").Source);
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("half an hour")]
    public void A_chats_read_interval_that_is_not_a_whole_number_of_minutes_stops_the_daemon(string value)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Settings(value));

        Assert.Contains("Chats:ReadEveryMinutes", ex.Message, StringComparison.Ordinal);
    }

    // The settings as the daemon reads them: the shipped appsettings.json, then the value under test.
    private static ChatsSettings Settings(string? readEveryMinutes) =>
        ChatsSettings.Read(new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Chats:ReadEveryMinutes"] = readEveryMinutes })
            .Build());

    // A read's first search asks offset 0: one per read.
    private static Task SearchesAsync(FakeChats chats, int reads) =>
        Eventually.HoldsAsync(() => Task.FromResult(chats.Searches.Count(s => s.Offset == 0) >= reads), $"{reads} read(s) of the chats");
}
