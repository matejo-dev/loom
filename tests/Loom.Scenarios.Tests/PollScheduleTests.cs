using Loom.Host;
using Microsoft.Extensions.Configuration;

namespace Loom.Scenarios.Tests;

/// <summary>The "is a poll due" rule the daemon's one-minute tick asks (Lifecycle).</summary>
public sealed class PollScheduleTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private static readonly PollSchedule Every15 = new(TimeSpan.FromMinutes(15));

    [Fact]
    public void The_interval_is_15_minutes_unless_configured()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), Read(null).Interval);
        Assert.Equal(TimeSpan.FromMinutes(5), Read("5").Interval);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("quarter")]
    public void An_interval_that_is_not_a_whole_number_of_minutes_stops_the_daemon(string value)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(value));

        Assert.Contains("PollIntervalMinutes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_poll_is_due_at_start()
    {
        Assert.True(Every15.IsDue(null, Start));
    }

    [Fact]
    public void A_poll_is_due_once_the_interval_has_elapsed_since_the_last_one_started()
    {
        Assert.False(Every15.IsDue(Start, Start.AddMinutes(14).AddSeconds(59)));
        Assert.True(Every15.IsDue(Start, Start.AddMinutes(15)));
    }

    [Fact]
    public void After_waking_from_sleep_one_poll_is_due_at_once()
    {
        Assert.True(Every15.IsDue(Start, Start.AddHours(9)));
    }

    [Fact]
    public void A_clock_set_back_does_not_stop_the_polls()
    {
        Assert.True(Every15.IsDue(Start, Start.AddHours(-1)));
    }

    private static PollSchedule Read(string? minutes) =>
        PollSchedule.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PollIntervalMinutes"] = minutes })
            .Build());
}
