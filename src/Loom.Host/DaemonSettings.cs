using System.Globalization;
using Loom.Core;
using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Images;
using Loom.Core.MeetingMemory;
using Loom.Core.Suggesting;

namespace Loom.Host;

/// <summary>
/// The per-user settings of the daemon, read from configuration (<c>appsettings.json</c>, then <c>loom.json</c>
/// in the configuration folder, then <c>LOOM_</c> environment variables).
/// </summary>
/// <param name="Owner">The owner the daemon serves; key <c>Owner</c>, by default the operating system's user name.</param>
/// <param name="Settings">The settings the core needs.</param>
public sealed record DaemonSettings(OwnerId Owner, LoomSettings Settings)
{
    internal LinearSettings Linear { get; init; } = new(LinearRoute.None, null, null, OperationModels.ReadLinear[0].Value);

    /// <summary>The key of what a line written down with no date and no trigger does: <c>digest</c>, <c>ask</c> or <c>list</c>.</summary>
    public const string NoDateKey = "QuickAdd:NoDate";

    /// <summary>
    /// The key of how many whole days the image of a step done or dropped is kept, 1 to 30, 2 by default. Checked at start like every setting; read live by the poll (<see cref="PanelSettings.ImageDaysKept"/>).
    /// </summary>
    public const string ImageDaysKeptKey = "Capture:ImageDaysKept";

    /// <summary>
    /// The key of how long the Outlook draft of a meeting to set up lasts when its line gives a time, in whole minutes, at
    /// least 1, 30 by default.
    /// </summary>
    public const string MeetingMinutesKey = "Calendar:MeetingMinutes";

    /// <summary>
    /// The key of how long after a meeting's end its Teams transcript is awaited before it is reported missing, in whole
    /// minutes, 60 by default.
    /// </summary>
    public const string TranscriptGraceKey = "Transcripts:GraceMinutes";

    /// <summary>
    /// The key of the source a transcript watch tries first: <c>teams</c> (the default) or <c>fireflies</c>. Read at start; a watch keeps the source it opened on.
    /// </summary>
    public const string TranscriptPrimaryKey = "Transcripts:Primary";

    /// <summary>
    /// The key of what loom does when the first source has no transcript after the grace period: <c>ask</c> (the default),
    /// <c>other</c> or <c>nothing</c>. Read at start, and applied to a watch
    /// as it goes missing.
    /// </summary>
    public const string TranscriptWhenMissingKey = "Transcripts:WhenMissing";

    /// <summary>
    /// The key of how many whole days after its meeting's end a missing transcript is listed before the poll skips it, 1 to
    /// 30, 7 by default. Checked at start like every setting; read live by the poll
    /// (<see cref="PanelSettings.MissingTranscriptDaysKept"/>).
    /// </summary>
    public const string TranscriptMissingDaysKeptKey = "Transcripts:MissingDaysKept";

    /// <summary>
    /// The key of how many suggestions of one type, ignored with none of that type acted on between them, hide the type from
    /// the panel's default view: a whole number of at least 1, 8 by default. Checked at
    /// start like every setting; read live at each listing (<see cref="PanelSettings.HideSuggestionsAfterIgnored"/>).
    /// </summary>
    public const string HideAfterIgnoredKey = "Suggestions:HideAfterIgnored";

    /// <exception cref="DaemonConfigurationException">A key is missing or holds a value loom cannot use.</exception>
    public static DaemonSettings Read(IConfiguration configuration, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(time);

        return new DaemonSettings(
            OwnerOf(configuration),
            new LoomSettings(UserName(configuration), Zone(configuration["TimeZone"], time), StartOfDay(configuration["StartOfDay"]))
            {
                // Presenting: the grouping window, the digest times, the stale age and the consecutive failures after which loom tells the user.
                GroupingWindow = TimeSpan.FromMinutes(Whole(configuration, "GroupingWindowMinutes", 60, "minutes")),
                DigestTimes = DigestTimes(configuration),
                StaleAfter = TimeSpan.FromDays(Whole(configuration, "StaleAfterDays", 7, "days")),
                NoticeAfterFailures = Whole(configuration, "NoticeAfterFailures", 3, "failures"),

                // What a line written down with no date does.
                NoDate = NoDateOf(configuration[NoDateKey]),

                // The days an image is kept as the daemon starts; the daemon asks its settings again at each poll.
                ImageDaysKept = Fixed(ImageDaysKept(configuration[ImageDaysKeptKey])),

                // The length of a meeting drafted from a line that gives a time.
                MeetingLength = MeetingLength(configuration[MeetingMinutesKey]),

                // How long a meeting's Teams transcript is awaited after its end.
                TranscriptGrace = TranscriptGrace(configuration[TranscriptGraceKey]),

                // The order of the transcript sources.
                TranscriptPrimary = TranscriptPrimary(configuration[TranscriptPrimaryKey]),
                WhenTranscriptMissing = WhenTranscriptMissing(configuration[TranscriptWhenMissingKey]),

                // The days a missing transcript is listed as the daemon starts; the daemon asks its settings again at each poll.
                MissingTranscriptDaysKept = Fixed(MissingTranscriptDaysKept(configuration[TranscriptMissingDaysKeptKey])),

                // The ignored suggestions that hide a type as the daemon starts; the daemon asks its settings again at each
                // listing.
                HideSuggestionsAfterIgnored = Fixed(HideAfterIgnored(configuration[HideAfterIgnoredKey])),
            })
        { Linear = LinearSettings.Read(configuration) };
    }

    /// <summary>
    /// The owner the daemon serves: key <c>Owner</c>, by default the operating system's user name. Not a setting of the
    /// panel: the store's settings are this owner's rows, so it is read before them.
    /// </summary>
    public static OwnerId OwnerOf(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var owner = configuration["Owner"];
        return new OwnerId(string.IsNullOrWhiteSpace(owner) ? Environment.UserName : owner);
    }

    // The parsers below are also the panel's checks of a value before it is written, so that a value
    // the panel accepts is one the daemon starts with.

    internal static string UserName(IConfiguration configuration)
    {
        var userName = configuration["UserName"];
        return string.IsNullOrWhiteSpace(userName)
            ? throw new DaemonConfigurationException(
                "Set UserName in loom.json: your name as it appears in the sources (for example \"Dario Conti\"). "
                + "The extraction turns this person's commitments into steps.")
            : userName.Trim();
    }

    private static Func<int> Fixed(int days) => () => days;

    // A whole number of days from 1 to 30; 2 without a value.
    internal static int ImageDaysKept(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return ImageRetention.DefaultDaysKept;
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var days)
            && days is >= ImageRetention.LeastDaysKept and <= ImageRetention.MostDaysKept
                ? days
                : throw new DaemonConfigurationException(
                    $"{ImageDaysKeptKey} \"{text}\" is not a whole number of days from 1 to 30; remove the key for 2.");
    }

    // A whole number of days from 1 to 30; 7 without a value.
    internal static int MissingTranscriptDaysKept(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return TranscriptWatches.DefaultMissingDaysKept;
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var days)
            && days is >= TranscriptWatches.LeastMissingDaysKept and <= TranscriptWatches.MostMissingDaysKept
                ? days
                : throw new DaemonConfigurationException(
                    $"{TranscriptMissingDaysKeptKey} \"{text}\" is not a whole number of days from 1 to 30; remove the key for 7.");
    }

    // A whole number of minutes, at least 1; 30 without a value.
    internal static TimeSpan MeetingLength(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return TimeSpan.FromMinutes(30);
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes >= 1
            ? TimeSpan.FromMinutes(minutes)
            : throw new DaemonConfigurationException(
                $"{MeetingMinutesKey} \"{text}\" is not a whole number of minutes of at least 1; remove the key for 30.");
    }

    // A whole number of minutes, 0 included (a meeting's transcript is then tried once after its end); 60 without a value.
    internal static TimeSpan TranscriptGrace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return TimeSpan.FromMinutes(60);
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            ? TimeSpan.FromMinutes(minutes)
            : throw new DaemonConfigurationException(
                $"{TranscriptGraceKey} \"{text}\" is not a whole number of minutes, for example 60; remove the key for 60.");
    }

    // A whole number of suggestions, at least 1; 8 without a value.
    internal static int HideAfterIgnored(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return SuggestionTypes.DefaultHideAfterIgnored;
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ignored) && ignored >= 1
            ? ignored
            : throw new DaemonConfigurationException(
                $"{HideAfterIgnoredKey} \"{text}\" is not a whole number of suggestions of at least 1; remove the key for 8.");
    }

    // teams (the default) or fireflies, in any case.
    internal static TranscriptService TranscriptPrimary(string? text) => text?.Trim().ToUpperInvariant() switch
    {
        null or "" or "TEAMS" => TranscriptService.Teams,
        "FIREFLIES" => TranscriptService.Fireflies,
        _ => throw new DaemonConfigurationException(
            $"{TranscriptPrimaryKey} \"{text}\" is not teams or fireflies; remove the key for teams, the transcripts tried first in Teams."),
    };

    // ask (the default), other or nothing, in any case.
    internal static TranscriptWhenMissing WhenTranscriptMissing(string? text) => text?.Trim().ToUpperInvariant() switch
    {
        null or "" or "ASK" => TranscriptWhenMissing.Ask,
        "OTHER" => TranscriptWhenMissing.Other,
        "NOTHING" => TranscriptWhenMissing.Nothing,
        _ => throw new DaemonConfigurationException(
            $"{TranscriptWhenMissingKey} \"{text}\" is not one of ask, other or nothing; remove the key for ask, the other source "
            + "offered when it has the meeting."),
    };

    // digest (the default), ask or list, in any case.
    internal static NoDate NoDateOf(string? text) => text?.Trim().ToUpperInvariant() switch
    {
        null or "" or "DIGEST" => NoDate.Digest,
        "ASK" => NoDate.Ask,
        "LIST" => NoDate.List,
        _ => throw new DaemonConfigurationException(
            $"{NoDateKey} \"{text}\" is not one of digest, ask or list; remove the key for digest, a line with no date in the next digest."),
    };

    // Without a key, the system's zone. With one, a zone id of this system: the process runs with
    // InvariantGlobalization, so .NET cannot translate between IANA and Windows ids.
    internal static TimeZoneInfo Zone(string? id, TimeProvider time)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return time.LocalTimeZone;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            var example = OperatingSystem.IsWindows() ? "a Windows id such as \"W. Europe Standard Time\"" : "an IANA id such as \"Europe/Rome\"";
            throw new DaemonConfigurationException(
                $"TimeZone \"{id}\" is not a time zone this system knows. Use {example}, or remove the key to use the system's zone.",
                ex);
        }
    }

    // A whole number, at least 1; the default when the key is absent.
    private static int Whole(IConfiguration configuration, string key, int fallback, string unit)
    {
        var text = configuration[key];
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 1
            ? value
            : throw new DaemonConfigurationException(
                $"{key} \"{text}\" is not a whole number of {unit}, at least 1, for example {fallback.ToString(CultureInfo.InvariantCulture)}.");
    }

    // DigestTimes, a list of HH:mm; else the single DigestTime of earlier versions, as a list of one; without either, null
    // for the core's default, the start of day and 14:00.
    internal static IReadOnlyList<TimeOnly>? DigestTimes(IConfiguration configuration)
    {
        IReadOnlyList<(string Key, string? Text)> given =
        [
            .. configuration.GetSection("DigestTimes").GetChildren().Select(c => (Key: "DigestTimes", Text: c.Value)),
        ];
        if (given.Count == 0 && !string.IsNullOrWhiteSpace(configuration["DigestTime"]))
        {
            given = [("DigestTime", configuration["DigestTime"])];
        }

        return given.Count == 0 ? null : [.. given.Select(g => DigestTime(g.Key, g.Text))];
    }

    private static TimeOnly DigestTime(string key, string? text) =>
        TimeOnly.TryParseExact(text?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value
            : throw new DaemonConfigurationException(
                $"{key} \"{text}\" is not a time as HH:mm, for example \"09:00\"; remove the key for the start of day and 14:00.");

    internal static TimeOnly StartOfDay(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new TimeOnly(9, 0);
        }

        return TimeOnly.TryParseExact(text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value
            : throw new DaemonConfigurationException($"StartOfDay \"{text}\" is not a time as HH:mm, for example \"09:00\".");
    }
}

/// <summary>The configuration does not let the daemon start; the message tells the user what to change.</summary>
public sealed class DaemonConfigurationException : Exception
{
    public DaemonConfigurationException()
    {
    }

    public DaemonConfigurationException(string message)
        : base(message)
    {
    }

    public DaemonConfigurationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
