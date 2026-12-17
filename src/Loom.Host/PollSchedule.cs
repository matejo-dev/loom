using System.Globalization;

namespace Loom.Host;

/// <summary>
/// When the daemon runs a poll (Lifecycle): a one-minute tick asks <see cref="IsDue"/>, so a poll
/// runs at start and whenever the interval has elapsed, waking from sleep included.
/// </summary>
/// <param name="Interval">The poll interval; key <c>PollIntervalMinutes</c>, a whole number of minutes, default 15.</param>
public sealed record PollSchedule(TimeSpan Interval)
{
    /// <summary>How often the daemon asks whether a poll is due.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    /// <exception cref="DaemonConfigurationException">The interval is not a whole number of minutes, at least 1.</exception>
    public static PollSchedule Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var text = configuration["PollIntervalMinutes"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return new PollSchedule(TimeSpan.FromMinutes(15));
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes >= 1
            ? new PollSchedule(TimeSpan.FromMinutes(minutes))
            : throw new DaemonConfigurationException(
                $"PollIntervalMinutes \"{text}\" is not a whole number of minutes, at least 1, for example 15.");
    }

    /// <summary>Whether a poll is due at <paramref name="now"/>, given when the last one started (null: none yet).</summary>
    /// <remarks>A clock set back makes the last start lie in the future: a poll is due, or polls would stop until the clock caught up.</remarks>
    public bool IsDue(DateTimeOffset? lastStarted, DateTimeOffset now) =>
        lastStarted is not { } last || now < last || now - last >= Interval;
}
