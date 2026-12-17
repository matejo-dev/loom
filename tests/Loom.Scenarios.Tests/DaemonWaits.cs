using System.Text.Json;

namespace Loom.Scenarios.Tests;

/// <summary>Drives the daemon's own polls on the fake clock and waits, in real time, for each to end.</summary>
internal static class Polls
{
    /// <summary>Waits for the poll the daemon runs at start to end.</summary>
    public static Task StartedAsync(LoomMcp mcp) => Eventually.HoldsAsync(
        async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt").ValueKind != JsonValueKind.Null,
        "the poll at start ended");

    /// <summary>
    /// Moves the clock to <paramref name="at"/>, at least one poll interval after the last poll started, so that the
    /// daemon's tick runs one poll then, and waits for it to end.
    /// </summary>
    public static async Task AtAsync(DaemonFactory daemon, LoomMcp mcp, DateTimeOffset at)
    {
        await StartedAsync(mcp);
        daemon.Time.Advance(at - daemon.Time.GetUtcNow());
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt") is { ValueKind: JsonValueKind.String } last && last.GetDateTimeOffset() == at,
            $"a poll ran at {at:O}");
    }
}

/// <summary>Waits, in real time and with a bound, for something the daemon does on its own thread.</summary>
internal static class Eventually
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    public static async Task HoldsAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = TimeProvider.System.GetTimestamp() + (long)(Bound.TotalSeconds * TimeProvider.System.TimestampFrequency);
        while (!await condition())
        {
            if (TimeProvider.System.GetTimestamp() > deadline)
            {
                Assert.Fail($"Not within {Bound.TotalSeconds} s: {what}.");
            }

            await Task.Delay(Pause, TimeProvider.System, TestContext.Current.CancellationToken);
        }
    }
}
