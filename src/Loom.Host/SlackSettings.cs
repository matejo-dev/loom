using System.Globalization;
using Loom.Cli.ClaudeCode;
using Loom.Core;
using Loom.Core.Intake;
using Loom.Core.People;
using Loom.Sources.Slack;

namespace Loom.Host;

/// <summary>
/// The Slack channels the daemon reads through Claude Code's Slack connector, from configuration: the channels
/// (<c>Sources:Slack:Channels</c>, ids or names; none, the default, reads nothing), how often each is read
/// (<c>Sources:Slack:ReadEveryMinutes</c>, default 15) and the model of every read (<c>Operations:ReadSlack:Model</c>, by
/// default the calendar read's). Read at start; a change applies at restart.
/// </summary>
/// <param name="Channels">The channels listed, each an id or a name.</param>
/// <param name="ReadEvery">How often each channel is read.</param>
/// <param name="Model">The pinned model of every read.</param>
public sealed record SlackSettings(IReadOnlyList<string> Channels, TimeSpan ReadEvery, string Model)
{
    /// <summary>The channels' key in <c>loom.json</c>.</summary>
    public const string ChannelsKey = "Sources:Slack:Channels";

    /// <summary>The interval's key in <c>loom.json</c>.</summary>
    public const string ReadEveryKey = "Sources:Slack:ReadEveryMinutes";

    /// <summary>The default interval between two reads of a channel.</summary>
    public static readonly TimeSpan DefaultReadEvery = TimeSpan.FromMinutes(15);

    /// <summary>The feed's key, which the daemon names when Slack is switched off.</summary>
    public static SourceKey FeedKey => SlackFeed.FeedKey;

    /// <exception cref="DaemonConfigurationException">The interval is not a whole number of minutes of at least 1, or the model is not one measured.</exception>
    public static SlackSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var channels = configuration.GetSection(ChannelsKey).GetChildren().Select(c => c.Value?.Trim())
            .Concat((configuration[ChannelsKey] ?? "").Split(',').Select(c => c.Trim()))
            .Where(c => !string.IsNullOrEmpty(c))
            .Select(c => c!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var model = OperationModels.Read(configuration, OperationModels.ReadSlackKey, OperationModels.ReadSlack,
            fallback: OperationModels.ReadCalendar[0].Value);
        var text = configuration[ReadEveryKey];
        if (string.IsNullOrWhiteSpace(text))
        {
            return new SlackSettings(channels, DefaultReadEvery, model);
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes >= 1
            ? new SlackSettings(channels, TimeSpan.FromMinutes(minutes), model)
            : throw new DaemonConfigurationException(
                $"{ReadEveryKey} \"{text}\" is not a whole number of minutes of at least 1, for example 15.");
    }

    /// <summary>The Slack feed these settings describe, through the shared Claude Code runner; null when no channel is listed.</summary>
    /// <param name="runner">The one runner of every <c>claude -p</c> call.</param>
    /// <param name="projectsFolder">Claude Code's projects folder.</param>
    /// <param name="userZone">The user's zone.</param>
    /// <param name="time">The clock of the reads.</param>
    /// <param name="people">The user's people, by which authors are named when their address matches.</param>
    public ISourceFeed? CreateFeed(
        ClaudeCodeRunner runner, string projectsFolder, TimeZoneInfo userZone, TimeProvider time,
        Func<CancellationToken, Task<IReadOnlyList<Person>>> people) =>
        Channels.Count == 0
            ? null
            : new SlackFeed(
                new SlackConnector(runner, new SlackConnectorOptions(Model, projectsFolder)),
                new SlackFeedOptions(Channels, ReadEvery, userZone), time, people);
}
