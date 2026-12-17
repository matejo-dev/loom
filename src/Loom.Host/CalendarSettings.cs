using System.Globalization;
using Loom.Cli.ClaudeCode;
using Loom.Core.Calendar;
using Loom.Core.MeetingMemory;
using Loom.Sources.Fireflies;
using Loom.Sources.M365;

namespace Loom.Host;

/// <summary>
/// How the daemon reads the user's calendar: <c>Calendar:ReadEveryMinutes</c>, a whole number
/// of minutes, default 30, 0 for never; the model every read is pinned to, <c>Operations:ReadCalendar:Model</c>, shipped in
/// <c>appsettings.json</c>; and the model of the Fireflies reads of its meetings' transcripts.
/// </summary>
/// <param name="ReadEvery">How often the calendar is read, besides once at start; zero when it is never read.</param>
/// <param name="Model">The pinned model of every calendar read.</param>
public sealed record CalendarSettings(TimeSpan ReadEvery, string Model)
{
    /// <summary>
    /// The pinned model of every Fireflies read:
    /// <c>Operations:ReadFireflies:Model</c>, by default the calendar read's.
    /// </summary>
    public string? FirefliesModel { get; init; }

    /// <summary>The setting's key in <c>loom.json</c>.</summary>
    public const string ReadEveryKey = "Calendar:ReadEveryMinutes";

    /// <summary>The default interval between two reads.</summary>
    public static readonly TimeSpan DefaultReadEvery = TimeSpan.FromMinutes(30);

    /// <exception cref="DaemonConfigurationException">The interval is not a whole number of minutes, or the pin is missing.</exception>
    public static CalendarSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Haiku alone until another model is tested.
        var model = OperationModels.Read(configuration, OperationModels.ReadCalendarKey, OperationModels.ReadCalendar, fallback: null).Trim();

        // Its own operation, read as the calendar's is, through the calendar's settings, not a Settings tab row.
        var fireflies = OperationModels.Read(configuration, OperationModels.ReadFirefliesKey, OperationModels.ReadFireflies, fallback: model).Trim();

        var text = configuration[ReadEveryKey];
        if (string.IsNullOrWhiteSpace(text))
        {
            return new CalendarSettings(DefaultReadEvery, model) { FirefliesModel = fireflies };
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            ? new CalendarSettings(TimeSpan.FromMinutes(minutes), model) { FirefliesModel = fireflies }
            : throw new DaemonConfigurationException(
                $"Calendar:ReadEveryMinutes \"{text}\" is not a whole number of minutes, for example 30, or 0 to never read the calendar.");
    }

    /// <summary>
    /// The calendar these settings describe, through the shared Claude Code runner, the Teams transcripts of its meetings on
    /// the same model and their Fireflies transcripts on <see cref="FirefliesModel"/>, registered
    /// whenever the calendar is; none when it is never read, and then the meeting
    /// hold is inactive and no meeting is watched.
    /// </summary>
    /// <param name="runner">The one runner of every <c>claude -p</c> call.</param>
    /// <param name="projectsFolder">Claude Code's projects folder.</param>
    public CalendarPort CreatePort(ClaudeCodeRunner runner, string projectsFolder) =>
        ReadEvery > TimeSpan.Zero
            ? new(
                new M365Calendar(runner, new M365CalendarOptions(Model, projectsFolder)),
                new M365Transcripts(runner, new M365TranscriptsOptions(Model, projectsFolder)),
                new FirefliesTranscripts(runner, new FirefliesTranscriptsOptions(FirefliesModel ?? Model, projectsFolder)))
            : new(null);
}

/// <summary>
/// The calendar the daemon reads, or none, the Teams transcripts of its meetings and their
/// Fireflies transcripts.
/// </summary>
/// <param name="Source">The calendar; null when none is read.</param>
/// <param name="Transcripts">The Teams transcripts; null when none is read.</param>
/// <param name="Fireflies">The Fireflies transcripts; null when none is read.</param>
public sealed record CalendarPort(ICalendarSource? Source, ITranscriptSource? Transcripts = null, ITranscriptSource? Fireflies = null);
