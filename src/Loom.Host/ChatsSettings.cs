using System.Globalization;
using Loom.Cli.ClaudeCode;
using Loom.Core.Chats;
using Loom.Sources.M365;

namespace Loom.Host;

/// <summary>
/// How the daemon reads the user's Teams chats: <c>Chats:ReadEveryMinutes</c>, a whole number
/// of minutes, default 30, 0 for never, applied at restart; every call on the calendar read's model,
/// <c>Operations:ReadCalendar:Model</c>.
/// </summary>
/// <param name="ReadEvery">How often the chats are read, besides once at start; zero when they are never read.</param>
/// <param name="Model">The pinned model of every chat read.</param>
public sealed record ChatsSettings(TimeSpan ReadEvery, string Model)
{
    /// <summary>The setting's key in <c>loom.json</c>.</summary>
    public const string ReadEveryKey = "Chats:ReadEveryMinutes";

    /// <summary>The default interval between two reads.</summary>
    public static readonly TimeSpan DefaultReadEvery = TimeSpan.FromMinutes(30);

    /// <exception cref="DaemonConfigurationException">The interval is not a whole number of minutes, or the pin is missing.</exception>
    public static ChatsSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // The calendar read's model, as for the transcripts.
        var model = OperationModels.Read(configuration, OperationModels.ReadCalendarKey, OperationModels.ReadCalendar, fallback: null).Trim();

        var text = configuration[ReadEveryKey];
        if (string.IsNullOrWhiteSpace(text))
        {
            return new ChatsSettings(DefaultReadEvery, model);
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            ? new ChatsSettings(TimeSpan.FromMinutes(minutes), model)
            : throw new DaemonConfigurationException(
                $"{ReadEveryKey} \"{text}\" is not a whole number of minutes, for example 30, or 0 to never read the Teams chats.");
    }

    /// <summary>The chats these settings describe, through the shared Claude Code runner; none when they are never read.</summary>
    /// <param name="runner">The one runner of every <c>claude -p</c> call.</param>
    /// <param name="projectsFolder">Claude Code's projects folder.</param>
    public ChatPort CreatePort(ClaudeCodeRunner runner, string projectsFolder) =>
        ReadEvery > TimeSpan.Zero ? new(new M365Chats(runner, new M365ChatsOptions(Model, projectsFolder))) : new(null);
}

/// <summary>The Teams chats the daemon reads, or none.</summary>
/// <param name="Source">The chats; null when they are never read.</param>
public sealed record ChatPort(IChatSource? Source);
