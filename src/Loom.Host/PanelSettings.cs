using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Sources.ClaudeCode;
using Loom.Store.Sqlite;

namespace Loom.Host;

/// <summary>
/// The settings of the panel's Settings tab: what varies with the user, read as the daemon reads it
/// and saved only after the daemon's own checks at start accept it: in loom's store, with <c>loom.json</c> written after
/// as their copy, or in <c>loom.json</c> when the daemon fell back to the file. The list is
/// <see cref="Definitions"/>, one entry per setting; everything else (the token and the keys in <c>secrets.json</c>, the
/// pins in <c>appsettings.json</c>, the product's rules, the folders and the port) is not a setting and is never saved.
/// </summary>
public sealed class PanelSettings : IDisposable
{
    /// <summary>
    /// The settings, in the order the tab shows them. A setting joins the tab with one entry: its configuration key, its
    /// kind, its words (the page lays them out), when a change applies, its value when no layer
    /// sets it, its fixed choices if any, and the daemon's own check of it at start.
    /// </summary>
    /// <remarks>
    /// Every setting below but four is read once, when the daemon starts (a singleton built from the configuration, which
    /// does not reload <c>loom.json</c>), so each applies at the next start. The days an image is kept and the days a missing
    /// transcript is listed are read live, at each poll (<see cref="ImageDaysKept"/>, <see cref="MissingTranscriptDaysKept"/>),
    /// the ignored suggestions that hide a type at each listing
    /// (<see cref="HideSuggestionsAfterIgnored"/>), and the folder view when the page opens; they say
    /// <see cref="SettingApplies.Now"/>. The postpone box's start (2 hours) is the
    /// core's constant, not a setting.
    /// </remarks>
    /// <summary>
    /// Keys of earlier versions whose value moved into a setting of the list: never read while the store is the
    /// source, and removed from the copy in <c>loom.json</c>.
    /// </summary>
    internal static readonly IReadOnlyList<string> RetiredKeys = [SessionFeedSettings.SingleFolderKey];

    internal static readonly IReadOnlyList<SettingDefinition> Definitions =
    [
        new("UserName", SettingKind.Text, "Your name",
            "Your name as it appears in the sources, for example \"Dario Conti\". The extraction turns this person's commitments into steps.",
            Check: (configuration, _) => DaemonSettings.UserName(configuration)),
        new("TimeZone", SettingKind.Choice, "Time zone",
            "The zone in which a date becomes a due time; the system's zone when none is chosen.",
            Default: (_, context) => context.Time.LocalTimeZone.Id,
            DefaultInCopy: false,
            Choices: (_, context) => TimeZones(context.Time),
            Check: (configuration, context) => DaemonSettings.Zone(configuration["TimeZone"], context.Time)),
        new("StartOfDay", SettingKind.Text, "Start of day",
            "The local time at which a step due on a date becomes due, as HH:mm.",
            Placeholder: "HH:mm",
            Default: (_, _) => "09:00",
            Check: (configuration, _) => DaemonSettings.StartOfDay(configuration["StartOfDay"])),
        new("DigestTimes", SettingKind.List, "Digest times",
            "The local times of the digests, as HH:mm, separated by commas; each digest lists what came since the one before. "
            + "Empty: the start of day and 14:00.",
            Placeholder: "09:00, 14:00",
            Default: (configuration, _) => DefaultDigestTimes(configuration),
            Check: (configuration, _) => DaemonSettings.DigestTimes(configuration)),
        new("PollIntervalMinutes", SettingKind.Number, "Poll interval (minutes)",
            "How often loom reads its sources, in whole minutes, at least 1. A poll also runs at start and after the computer wakes.",
            Default: (_, _) => "15",
            Check: (configuration, _) => PollSchedule.Read(configuration)),
        new(CalendarSettings.ReadEveryKey, SettingKind.Number, "Calendar read interval (minutes)",
            "How often loom reads today's Outlook calendar through Claude Code's Microsoft 365 connector, in whole minutes, while a "
            + "meeting of today is still to end, besides once at start; after the day's last meeting it reads again at the next "
            + "start of day. It holds flyouts during your meetings. 0: the calendar is never read, and flyouts may come during "
            + "meetings.",
            Default: (_, _) => "30",
            Check: (configuration, _) => CalendarSettings.Read(configuration)),
        new(DaemonSettings.MeetingMinutesKey, SettingKind.Number, "Meeting length (minutes)",
            "How long the Outlook draft of a meeting you write down to set up lasts, when the line gives a time, in whole minutes, "
            + "at least 1. A line that gives a day alone, or no day, leaves the time to Outlook.",
            Default: (_, _) => "30",
            Check: (configuration, _) => DaemonSettings.MeetingLength(configuration[DaemonSettings.MeetingMinutesKey])),
        new(ChatsSettings.ReadEveryKey, SettingKind.Number, "Teams chats read interval (minutes)",
            "How often loom reads your Teams chats through Claude Code's Microsoft 365 connector, in whole minutes, besides once "
            + "at start. It reads only the chats where you wrote since the last read: your own messages are read for steps, the "
            + "others' around them only as context, and what you seem to have agreed to there comes as a suggestion, never as "
            + "a step on its own. 0: the chats are never read.",
            Default: (_, _) => "30",
            Check: (configuration, _) => ChatsSettings.Read(configuration)),
        new(DaemonSettings.TranscriptGraceKey, SettingKind.Number, "Transcript wait (minutes)",
            "How long after a meeting's end loom keeps looking for its Teams transcript, in whole minutes; after that the meeting "
            + "is listed in the Meetings tab as missing its transcript, to paste it or skip it. Read at every poll until then.",
            Default: (_, _) => "60",
            Check: (configuration, _) => DaemonSettings.TranscriptGrace(configuration[DaemonSettings.TranscriptGraceKey]),

            // Left out of the copy in loom.json until the user sets it, so that a default loom changes (it was 30 once)
            // reaches a user who never chose one.
            DefaultInCopy: false),

        // The order of the transcript sources: choices as
        // QuickAdd:NoDate's, applied at restart, inactive with no calendar, since then no meeting is watched; left out of the
        // copy in loom.json until the user sets them, as the transcript wait is.
        new(DaemonSettings.TranscriptPrimaryKey, SettingKind.Choice, "Transcripts tried first",
            "Where loom looks first for a meeting's transcript, through Claude Code's connectors. Fireflies first costs a run pair "
            + "per poll for each meeting until its transcript wait has passed, about 8 runs for a meeting Fireflies does not hold. "
            + "A meeting already watched keeps the source it started on.",
            Default: (_, _) => "teams",
            Choices: (_, _) =>
            [
                new("teams", "Teams"),
                new("fireflies", "Fireflies"),
            ],
            Check: (configuration, _) => DaemonSettings.TranscriptPrimary(configuration[DaemonSettings.TranscriptPrimaryKey]),
            Normalize: text => text.ToLowerInvariant(),
            DefaultInCopy: false,
            Inactive: WithoutCalendar),
        new(DaemonSettings.TranscriptWhenMissingKey, SettingKind.Choice, "When the first source has no transcript",
            "What loom does when the source tried first still has no transcript once the transcript wait has passed.",
            Default: (_, _) => "ask",
            Choices: (_, _) =>
            [
                new("ask", "Listed as missing, with the other source offered when it has the meeting"),
                new("other", "Looked for once in the other source, with no question"),
                new("nothing", "Listed as missing, to paste it, give its file or skip it"),
            ],
            Check: (configuration, _) => DaemonSettings.WhenTranscriptMissing(configuration[DaemonSettings.TranscriptWhenMissingKey]),
            Normalize: text => text.ToLowerInvariant(),
            DefaultInCopy: false,
            Inactive: WithoutCalendar),

        // Read at each poll, as the days an image is kept, and left out of the copy in loom.json until the user sets it, as the
        // transcript sources' order is. Active without the calendar too: no meeting is watched then, but the poll still skips
        // the missing transcripts kept from before.
        new(DaemonSettings.TranscriptMissingDaysKeptKey, SettingKind.Number, "Days a missing transcript is listed",
            "How many whole days after a meeting's end loom lists it in the Meetings tab as missing its transcript, from 1 to 30; "
            + "then it is skipped, as \"Skip\" does, and loom does not look for it again.",
            Applies: SettingApplies.Now,
            Default: (_, _) => "7",
            Check: (configuration, _) => DaemonSettings.MissingTranscriptDaysKept(configuration[DaemonSettings.TranscriptMissingDaysKeptKey]),
            DefaultInCopy: false),
        new("Extraction:Provider", SettingKind.Choice, "Extraction provider",
            "Where the texts loom reads are analysed: one of the providers loom's evaluation measured, each on the model pinned "
            + "with loom. Its key, if it needs one, goes in secrets.json.",
            Choices: (configuration, _) => ExtractionChoices.Of(configuration),
            Check: (configuration, _) => ExtractionSettings.Read(configuration)),
        new(OperationModels.ExtractKey, SettingKind.Choice, "Extraction model",
            "The model the texts loom reads are analysed on, with the Claude subscription: one measured for the extraction.",
            Default: (configuration, _) => configuration["Extraction:ClaudeSubscription:Model"]?.Trim(),
            Choices: (_, _) => OperationModels.Extract,
            Check: (configuration, _) => ExtractionSettings.Read(configuration),
            DefaultInCopy: false,
            Inactive: ExtractionChoices.OffTheSubscription),
        new(OperationModels.MatchMentionsKey, SettingKind.Choice, "Mention matching model",
            "The model that matches new mentions to the conditions you wait on, with the Claude subscription: one measured for "
            + "mention matching. With another provider, mentions run on that provider's pin, as the extraction does.",
            Default: (configuration, _) => configuration["Extraction:ClaudeSubscription:Model"]?.Trim(),
            Choices: (_, _) => OperationModels.MatchMentions,
            Check: (configuration, _) => ExtractionSettings.Read(configuration),
            DefaultInCopy: false,
            Inactive: ExtractionChoices.OffTheSubscription),
        new(OperationModels.AnswerRecallKey, SettingKind.Choice, "Recall model",
            "The model that answers a Claude session's questions about past meetings (recall) from the passages loom's search "
            + "finds, with the Claude subscription. With another provider, recall runs on that provider's pin, as the extraction does.",
            Default: (configuration, _) => configuration["Extraction:ClaudeSubscription:Model"]?.Trim(),
            Choices: (_, _) => OperationModels.AnswerRecall,
            Check: (configuration, _) => ExtractionSettings.Read(configuration),
            DefaultInCopy: false,
            Inactive: ExtractionChoices.OffTheSubscription),
        new(OperationModels.RewriteQuestionKey, SettingKind.Choice, "Recall search terms model",
            "The model that turns a question asked of recall into search terms, in English and Italian, before loom searches its "
            + "meetings, with the Claude subscription. With another provider, it runs on that provider's pin, as the extraction does.",
            Default: (configuration, _) => configuration["Extraction:ClaudeSubscription:Model"]?.Trim(),
            Choices: (_, _) => OperationModels.RewriteQuestion,
            Check: (configuration, _) => ExtractionSettings.Read(configuration),
            DefaultInCopy: false,
            Inactive: ExtractionChoices.OffTheSubscription),
        new(OperationModels.ReadCalendarKey, SettingKind.Choice, "Calendar read model",
            "The model of the Claude Code call that reads your Outlook calendar: one tested for that read.",
            Choices: (_, _) => OperationModels.ReadCalendar,
            Check: (configuration, _) => CalendarSettings.Read(configuration),
            DefaultInCopy: false),
        new("Sources:Ado:Organization", SettingKind.Text, "Azure DevOps organisation",
            "The organisation whose pull requests and work items loom reads, as in dev.azure.com/<organisation>. Empty: nothing on "
            + "Azure DevOps is read. Its token is AdoPat in secrets.json."),
        new("Sources:GitHub:Organizations", SettingKind.List, "GitHub owners",
            "The organisations or user accounts whose pull requests loom reads, separated by commas; each needs its token in "
            + "secrets.json. Empty: nothing on GitHub is read."),
        new(SlackSettings.ChannelsKey, SettingKind.List, "Slack channels",
            "The Slack channels loom reads through Claude Code's Slack connector, by name (#foo) or id (C0123ABCD), separated by "
            + "commas; nothing else on Slack is read, and a channel is read from when it is added, never its older messages. "
            + "Connect Slack on claude.ai first, and be a member of each channel. Empty: nothing on Slack is read."),
        new(SlackSettings.ReadEveryKey, SettingKind.Number, "Slack read interval (minutes)",
            "How often loom reads each Slack channel, in whole minutes, at least 1. Each read is a Claude Code run on your plan, "
            + "costing more the more was written.",
            Default: (_, _) => "15",
            Check: (configuration, _) => SlackSettings.Read(configuration)),
        new(LinearSettings.RouteKey, SettingKind.Choice, "Linear route",
            "Read Linear with its Claude Code connector or with a personal API key. For the key route, create a key with only "
            + "the Read permission and put it in secrets.json as LinearApiKey.",
            Default: (_, _) => "none",
            Choices: (_, _) => [new("none", "None"), new("key", "API key"), new("connector", "Claude Code connector")],
            Check: (configuration, _) => LinearSettings.ReadRoute(configuration),
            Normalize: text => text.ToLowerInvariant(),
            DefaultInCopy: false),
        new(LinearSettings.WorkspaceKey, SettingKind.Text, "Linear workspace",
            "The workspace's URL key in https://linear.app/<workspace>. Required when a Linear route is selected."),
        new(SessionFeedSettings.FoldersKey, SettingKind.List, "Claude Code sessions folders",
            "The folders where Claude Code keeps its sessions, which loom reads, as full paths separated by commas: Claude Code "
            + "on Windows keeps them in .claude\\projects in your home folder, Claude Code in WSL in "
            + "\\\\wsl.localhost\\<distribution>\\home\\<user>\\.claude\\projects. A folder added is read from then on, never its "
            + "older sessions; one that cannot be reached is reported and the others are read. Empty: Claude Code's own folder.",
            Default: (configuration, _) => new JsonArray(JsonValue.Create(SessionFeedSettings.SingleFolder(configuration))),
            Check: (configuration, _) => SessionFeedSettings.Folders(configuration)),
        new(SessionFeedSettings.EnabledKey, SettingKind.Choice, "Claude Code sessions",
            "Whether loom reads your Claude Code sessions. Switched on again after being off, loom does not read what the sessions "
            + "got meanwhile: it starts from what is written after.",
            Default: (_, _) => "true",
            Choices: (_, _) => [new("true", "Read them"), new("false", "Do not read them")],
            Check: (configuration, _) => SessionFeedSettings.Enabled(configuration),
            Normalize: text => text.ToLowerInvariant()),
        new(CodexSessionSettings.FoldersKey, SettingKind.List, "Codex sessions folders",
            "The folders where Codex keeps its sessions, as full paths separated by commas. A folder added is read from "
            + "then on, never its older sessions; one that cannot be reached is reported and the others are read. Empty: Codex's own sessions folder.",
            Default: (_, _) => new JsonArray(JsonValue.Create(CodexSessionSettings.DefaultFolder())),
            Check: (configuration, _) => CodexSessionSettings.ListedFolders(configuration),
            DefaultInCopy: false),
        new(CodexSessionSettings.EnabledKey, SettingKind.Choice, "Codex sessions",
            "Whether loom reads your Codex sessions. Switched on again after being off, loom reads what is written from then on.",
            Default: (_, _) => "true",
            Choices: (_, _) => [new("true", "Read them"), new("false", "Do not read them")],
            Check: (configuration, _) => CodexSessionSettings.Enabled(configuration),
            Normalize: text => text.ToLowerInvariant(),
            DefaultInCopy: false),
        new(QuickAddHotkey.Key, SettingKind.Text, "Quick-add shortcut",
            "The keys that open the box to write something down, from any window: modifiers among Ctrl, Alt, Shift and Win, then a "
            + "letter, a digit or F1 to F24, for example Ctrl+Alt+L; \"none\" for no shortcut. The Windows tray registers it when "
            + "it starts loom.",
            Placeholder: QuickAddHotkey.Default,
            Default: (_, _) => QuickAddHotkey.Default,
            Check: (configuration, _) => QuickAddHotkey.Check(configuration),
            Normalize: text => QuickAddHotkey.Normalize(text) ?? text),
        new(DaemonSettings.NoDateKey, SettingKind.Choice, "A line with no date",
            "What happens to something you write down with no date and nothing to wait for.",
            Default: (_, _) => "digest",
            Choices: (_, _) =>
            [
                new("digest", "It comes in the next digest"),
                new("ask", "The box asks for a time before saving"),
                new("list", "It goes on Your list, with no reminder"),
            ],
            Check: (configuration, _) => DaemonSettings.NoDateOf(configuration[DaemonSettings.NoDateKey]),
            Normalize: text => text.ToLowerInvariant()),
        new(DaemonSettings.ImageDaysKeptKey, SettingKind.Number, "Days an image is kept",
            "How many whole days loom keeps an image pasted with a line once its step is done or dropped, from 1 to 30; then its "
            + "file is deleted, and the step stays.",
            Applies: SettingApplies.Now,
            Default: (_, _) => "2",
            Check: (configuration, _) => DaemonSettings.ImageDaysKept(configuration[DaemonSettings.ImageDaysKeptKey])),
        new(DaemonSettings.HideAfterIgnoredKey, SettingKind.Number, "Ignored suggestions that hide a kind",
            "How many suggestions of one kind you ignore, with none of that kind acted on in between, before that kind leaves the "
            + "Suggestions tab, in whole numbers, at least 1. The tab names each kind hidden, with how many were ignored and "
            + "\"Show again\".",
            Applies: SettingApplies.Now,
            Default: (_, _) => "8",
            Check: (configuration, _) => DaemonSettings.HideAfterIgnored(configuration[DaemonSettings.HideAfterIgnoredKey])),
        new(FolderViewKey, SettingKind.Choice, "Folder view",
            "Whether Now, Your list, Waiting, Deferred and Answered open with their cards grouped by folder, the project or "
            + "repository each comes from, with how many cards each folder holds. Each tab's check box still turns it on or off.",
            Applies: SettingApplies.Now,
            Default: (_, _) => "false",
            Choices: (_, _) => [new("false", "Off when the panel opens"), new("true", "On when the panel opens")],
            Check: (configuration, _) => FolderView(configuration[FolderViewKey]),
            Normalize: text => text.ToLowerInvariant()),
    ];

    /// <summary>
    /// The key of whether the panel's tabs of cards open in the folder view: <c>true</c> or <c>false</c> in
    /// any case, by default <c>false</c>. The page reads it from <c>GET /tray/settings</c> when it opens.
    /// </summary>
    public const string FolderViewKey = "Panel:FolderView";

    /// <summary>Whether the panel's tabs open in the folder view (<see cref="FolderViewKey"/>).</summary>
    /// <exception cref="DaemonConfigurationException">The key holds something other than true or false.</exception>
    internal static bool FolderView(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return bool.TryParse(text.Trim(), out var on)
            ? on
            : throw new DaemonConfigurationException($"{FolderViewKey} \"{text}\" is not true or false; remove the key for false.");
    }

    private readonly IConfiguration _configuration;
    private readonly ConfigurationLayers _layers;
    private readonly SettingsFile _file;
    private readonly SettingsContext _context;
    private readonly SettingsOrigin _origin;
    private readonly SettingTable _table;
    private readonly ILogger<PanelSettings> _logger;

    // This run of the daemon: the page tells a restarted daemon by it (a fake clock can give two runs one start time).
    private readonly string _instance = Guid.NewGuid().ToString("N");

    // One change at a time: each reads the settings, checks and writes them.
    private readonly SemaphoreSlim _oneChange = new(1, 1);

    public PanelSettings(
        IConfiguration configuration, LoomPaths paths, TimeProvider time, SettingsOrigin origin, SettingTable table, ILogger<PanelSettings> logger)
    {
        _configuration = configuration;
        _layers = new ConfigurationLayers(configuration, paths);
        _file = new SettingsFile(paths);
        _context = new SettingsContext(time);
        _origin = origin;
        _table = table;
        _logger = logger;
    }

    public void Dispose() => _oneChange.Dispose();

    /// <summary>
    /// Every setting with its value in use, where it comes from and, when the user's settings now say otherwise (the store's
    /// rows, or <c>loom.json</c> on the fallback), the value it will have at the next start; where the settings come from,
    /// and the settings of <c>loom.json</c> edited by hand while the store is the source.
    /// </summary>
    public SettingsPage Read()
    {
        JsonObject? file = null;
        JsonObject? user = null;
        IConfiguration? next = null;
        string? problem = null;
        try
        {
            file = _file.Read().Json;
            user = _origin.IsStore ? StoredSettings.Over(file, _table.Read()) : file;
            next = _layers.WithUserFile(user);
            StartsWith(next, _context.Time);
        }
        catch (Exception ex) when (ex is SettingsFileException or StoreOpenException or JsonException)
        {
            problem = ex.Message;
        }
        catch (DaemonConfigurationException ex)
        {
            problem = _origin.IsStore
                ? $"loom would not start with the settings in its store as they are: {ex.Message}"
                : $"loom would not start with loom.json as it is: {ex.Message}";
        }

        List<SettingView> views = [];
        foreach (var definition in Definitions)
        {
            // A setting read live is in use as the user's settings now say: never pending, set by them or by its default,
            // unless a layer over them sets it.
            var live = definition.Applies == SettingApplies.Now && next is not null;
            var value = definition.Read(live ? next! : _configuration, _context);
            var saved = next is null ? value : definition.Read(next, _context);
            var pending = !JsonNode.DeepEquals(value, saved);
            var (source, where) = _layers.SourceOf(definition.Key);
            if (live && source != SettingSource.Environment)
            {
                source = SettingsFile.Get(user!, definition.Key) is not null ? SettingSource.User : SettingSource.Default;
            }

            var choices = definition.Choices?.Invoke(_configuration, _context);
            var readOnly = source == SettingSource.Environment;
            var inactive = definition.Inactive?.Invoke(_configuration);
            views.Add(new SettingView(
                definition.Key,
                definition.Label,
                definition.Help,
                definition.Kind,
                definition.Placeholder,
                value,
                source switch
                {
                    SettingSource.User => _origin.Source,
                    SettingSource.Environment => "environment",
                    _ => "default",
                },
                source switch
                {
                    SettingSource.User when _origin.IsStore => "Saved in loom's store",
                    SettingSource.User => "Set in loom.json",
                    SettingSource.Environment => $"Set by {where}, which wins over what is saved here: read-only here",
                    _ => "Default",
                },
                readOnly,
                definition.Applies,
                definition.Applies == SettingApplies.Now ? "Applies at once" : "Applies when loom restarts",
                pending,
                pending ? saved : null,
                pending ? $"Saved: {Shown(saved)}. In use until loom restarts: {Shown(value)}." : null,
                choices is null ? null : WithValues(choices, value, saved),
                !readOnly && user is not null && SettingsFile.Get(user, definition.Key) is not null)
            {
                Inactive = inactive is not null,
                InactiveLabel = inactive,
            });
        }

        return new SettingsPage(
            _instance, views.Exists(v => v.Pending), problem, _origin.Source, _origin.Reason, _origin.Notice, HandEdits(file, next), views);
    }

    /// <summary>
    /// Saves the values given (null or empty clears a setting, so that its default applies: "Reset to default") in loom's
    /// store, then writes <c>loom.json</c> as their copy; on the fallback, writes them to <c>loom.json</c>, then makes the
    /// store's settings those of the file. Or refuses them all, with a reason per value refused, and writes nothing.
    /// </summary>
    public async Task<SettingsChange> ChangeAsync(IReadOnlyDictionary<string, JsonNode?> values, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        List<SettingReason> reasons = [];
        List<(SettingDefinition Definition, JsonNode? Value)> changes = [];
        foreach (var (key, given) in values)
        {
            var definition = Definitions.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));
            if (definition is null)
            {
                reasons.Add(new SettingReason(key, $"{key} is not a setting of the panel; nothing was written."));
                continue;
            }

            var (source, where) = _layers.SourceOf(definition.Key);
            if (source == SettingSource.Environment)
            {
                reasons.Add(new SettingReason(definition.Key, $"{definition.Key} is set by {where}, which wins over what is saved here: change it there."));
                continue;
            }

            if (definition.ToWrite(given) is { } written)
            {
                changes.Add((definition, written.Value));
            }
            else
            {
                var kind = definition.Kind == SettingKind.List ? "a list of texts" : "a text";
                reasons.Add(new SettingReason(definition.Key, $"{definition.Key} takes {kind}."));
            }
        }

        if (reasons.Count > 0)
        {
            return SettingsChange.Refused(reasons);
        }

        await _oneChange.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            JsonObject file;
            string? text;
            JsonObject user;
            try
            {
                (file, text) = _file.Read();
                user = _origin.IsStore ? StoredSettings.Over(file, _table.Read()) : file;
            }
            catch (Exception ex) when (ex is SettingsFileException or StoreOpenException or JsonException)
            {
                return SettingsChange.Refused([new SettingReason(null, ex.Message)]);
            }

            foreach (var (definition, value) in changes)
            {
                SettingsFile.Set(user, definition.Key, value?.DeepClone());
            }

            var next = _layers.WithUserFile(user);
            foreach (var (definition, value) in changes)
            {
                if (Refusal(definition, value, next) is { } reason)
                {
                    reasons.Add(new SettingReason(definition.Key, reason));
                }
            }

            if (reasons.Count == 0)
            {
                try
                {
                    StartsWith(next, _context.Time);
                }
                catch (DaemonConfigurationException ex)
                {
                    reasons.Add(new SettingReason(null, $"loom would not start with this change: {ex.Message}"));
                }
            }

            if (reasons.Count > 0)
            {
                return SettingsChange.Refused(reasons);
            }

            if (_origin.IsStore)
            {
                try
                {
                    _table.Save(changes.ToDictionary(c => c.Definition.Key, c => c.Value?.ToJsonString()), _context.Time.GetUtcNow());
                }
                catch (StoreOpenException ex)
                {
                    return SettingsChange.Refused([new SettingReason(null, ex.Message)]);
                }

                Copy(file, text, user);
            }
            else
            {
                _file.Write(file, text);

                // The fallback's save reaches the store too, whole: the next start reads from the store what the file holds.
                try
                {
                    _table.ReplaceAll(StoredSettings.Of(file), _context.Time.GetUtcNow());
                }
                catch (StoreOpenException ex)
                {
                    DaemonLog.StoreNotUpdated(_logger, ex.Message);
                }
            }
        }
        finally
        {
            _oneChange.Release();
        }

        return SettingsChange.Written(Read());
    }

    /// <summary>
    /// Writes <c>loom.json</c> as the copy of the settings in loom's store, as the daemon does at start:
    /// does nothing on the fallback, where the file is the source. A copy that cannot be written is logged; loom runs on.
    /// </summary>
    public void WriteCopy()
    {
        if (!_origin.IsStore)
        {
            return;
        }

        _oneChange.Wait();
        try
        {
            var (file, text) = _file.Read();
            Copy(file, text, StoredSettings.Over(file, _table.Read()));
        }
        catch (Exception ex) when (ex is SettingsFileException or StoreOpenException or JsonException)
        {
            DaemonLog.CopyNotWritten(_logger, ex.Message);
        }
        finally
        {
            _oneChange.Release();
        }
    }

    /// <summary>
    /// <c>Capture:ImageDaysKept</c> as the user's settings say now, asked by the poll so that a change applies at the next
    /// poll without a restart: from loom's store, or <c>loom.json</c> on the fallback, under
    /// the layers that win over them. When they cannot be read, or hold a value the daemon cannot use (only a hand edit of
    /// <c>loom.json</c> on the fallback can), the value the daemon started with.
    /// </summary>
    public int ImageDaysKept()
    {
        try
        {
            var user = _origin.IsStore ? StoredSettings.Over([], _table.Read()) : _file.Read().Json;
            return DaemonSettings.ImageDaysKept(_layers.WithUserFile(user)[DaemonSettings.ImageDaysKeptKey]);
        }
        catch (Exception ex) when (ex is SettingsFileException or StoreOpenException or JsonException or DaemonConfigurationException)
        {
            return DaemonSettings.ImageDaysKept(_configuration[DaemonSettings.ImageDaysKeptKey]);
        }
    }

    /// <summary>
    /// <c>Transcripts:MissingDaysKept</c> as the user's settings say now, asked by the poll so that a change applies at the
    /// next poll without a restart, read as <see cref="ImageDaysKept"/> is: from loom's store, or <c>loom.json</c> on the
    /// fallback, under the layers that win over them; the value the daemon started with when they cannot be read or hold a
    /// value the daemon cannot use.
    /// </summary>
    public int MissingTranscriptDaysKept()
    {
        try
        {
            var user = _origin.IsStore ? StoredSettings.Over([], _table.Read()) : _file.Read().Json;
            return DaemonSettings.MissingTranscriptDaysKept(_layers.WithUserFile(user)[DaemonSettings.TranscriptMissingDaysKeptKey]);
        }
        catch (Exception ex) when (ex is SettingsFileException or StoreOpenException or JsonException or DaemonConfigurationException)
        {
            return DaemonSettings.MissingTranscriptDaysKept(_configuration[DaemonSettings.TranscriptMissingDaysKeptKey]);
        }
    }

    /// <summary>
    /// <c>Suggestions:HideAfterIgnored</c> as the user's settings say now, asked at each listing of the suggestions so that a
    /// change applies at once, read as <see cref="ImageDaysKept"/> is: from loom's store, or
    /// <c>loom.json</c> on the fallback, under the layers that win over them; the value the daemon started with when they
    /// cannot be read or hold a value the daemon cannot use.
    /// </summary>
    public int HideSuggestionsAfterIgnored()
    {
        try
        {
            var user = _origin.IsStore ? StoredSettings.Over([], _table.Read()) : _file.Read().Json;
            return DaemonSettings.HideAfterIgnored(_layers.WithUserFile(user)[DaemonSettings.HideAfterIgnoredKey]);
        }
        catch (Exception ex) when (ex is SettingsFileException or StoreOpenException or JsonException or DaemonConfigurationException)
        {
            return DaemonSettings.HideAfterIgnored(_configuration[DaemonSettings.HideAfterIgnoredKey]);
        }
    }

    /// <summary>
    /// Why the next start would stop with <c>secrets.json</c> as it is saved now, the user's settings as saved and every
    /// other layer as it is; null when it would start.
    /// </summary>
    internal string? NextStartRefusalWithSecretsAsSaved()
    {
        JsonObject user;
        try
        {
            var (file, _) = _file.Read();
            user = _origin.IsStore ? StoredSettings.Over(file, _table.Read()) : file;
        }
        catch (Exception ex) when (ex is SettingsFileException or StoreOpenException or JsonException)
        {
            return ex.Message;
        }

        try
        {
            StartsWith(_layers.WithUserFileAndSecretsAsSaved(user), _context.Time);
            return null;
        }
        catch (DaemonConfigurationException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // The configuration's own reader, as a start uses it: its message names the file, the inner one where it fails.
            return ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message;
        }
    }

    /// <summary>
    /// What the daemon reads at start and stops on when it cannot use it (Program.cs): the per-user settings, the poll
    /// interval, the extraction provider with the models of its operations, the calendar's model, the chats' interval, and
    /// the session folders and switches. Also the check of
    /// the settings from the store before the daemon takes them.
    /// </summary>
    /// <exception cref="DaemonConfigurationException">The daemon would not start with <paramref name="configuration"/>.</exception>
    internal static void StartsWith(IConfiguration configuration, TimeProvider time)
    {
        _ = DaemonSettings.Read(configuration, time);
        _ = PollSchedule.Read(configuration);
        _ = ExtractionSettings.Read(configuration);
        _ = CalendarSettings.Read(configuration);
        _ = ChatsSettings.Read(configuration);
        _ = SlackSettings.Read(configuration);
        _ = SessionFeedSettings.Folders(configuration);
        _ = SessionFeedSettings.Enabled(configuration);
        _ = CodexSessionSettings.ListedFolders(configuration);
        _ = CodexSessionSettings.Enabled(configuration);
    }

    // loom.json written from the user's settings: every setting with the value they give or its default, never the
    // environment's; every other key of the file kept as it is, in its order. A time zone not chosen is left out, so that
    // the file follows the system's zone as the daemon does; so is a model per operation not chosen, so that the file never
    // freezes a pin or a default shipped with loom.
    private void Copy(JsonObject file, string? text, JsonObject user)
    {
        var values = _layers.UpToUser(user);
        // A setting whose default is left out reads no shipped file either: the calendar's pin sits in appsettings.json
        // under its own key, and the copy would otherwise freeze it. The command line and the environment still count.
        var notShipped = _layers.UpToUserWithoutShipped(user);
        foreach (var definition in Definitions)
        {
            var value = definition.Read(definition.DefaultInCopy ? values : notShipped, _context, defaults: definition.DefaultInCopy);
            SettingsFile.Set(file, definition.Key, definition.ToWrite(value)?.Value);
        }

        // A retired key's value lives on in the setting that replaced it; left in the file, it would read as one in use.
        foreach (var key in RetiredKeys)
        {
            SettingsFile.Set(file, key, null);
        }

        try
        {
            _file.Write(file, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DaemonLog.CopyNotWritten(_logger, ex.Message);
        }
    }

    // The settings whose value in loom.json differs from the store's, by hand since the last copy: said while the store is
    // the source, since the next copy overwrites them.
    private string? HandEdits(JsonObject? file, IConfiguration? next)
    {
        if (!_origin.IsStore || file is null || next is null)
        {
            return null;
        }

        var fromFile = _layers.WithUserFile(file);
        List<string> edited =
        [
            .. Definitions
                .Where(d => !JsonNode.DeepEquals(d.Read(fromFile, _context), d.Read(next, _context)))
                .Select(d => d.Key),
        ];
        return edited.Count == 0
            ? null
            : $"Hand edits to loom.json are not used: the store is the source. Change {string.Join(", ", edited)} here; loom.json is written again from the store.";
    }

    // The daemon's check of one value at start, then, for a setting with fixed choices, that the value written is one of
    // them; a value cleared goes back to the default, which is not a choice to check.
    private string? Refusal(SettingDefinition definition, JsonNode? written, IConfiguration next)
    {
        try
        {
            definition.Check?.Invoke(next, _context);
        }
        catch (DaemonConfigurationException ex)
        {
            return ex.Message;
        }

        if (definition.Choices is null || written is not JsonValue chosen)
        {
            return null;
        }

        var choices = definition.Choices(next, _context);
        var value = chosen.GetValue<string>();
        return choices.Any(c => string.Equals(c.Value, value, StringComparison.Ordinal))
            ? null
            : $"{definition.Key} \"{value}\" is not one of its choices: {string.Join(", ", choices.Select(c => c.Value).Where(v => v.Length > 0))}.";
    }

    // Why the transcript sources' order does not apply now: with the calendar never read no meeting is watched; null while the calendar is read, or while its interval is one the daemon refuses, which
    // its own row reports.
    private static string? WithoutCalendar(IConfiguration configuration) =>
        int.TryParse(configuration[CalendarSettings.ReadEveryKey]?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes == 0
            ? "Applies only while loom reads your calendar: the calendar read interval is 0, so no meeting's transcript is watched."
            : null;

    // A value in use or saved that is not among the choices (one written by hand) is shown as a choice of its own, so that
    // the tab shows it; it is not offered as a change.
    private static List<SettingChoice> WithValues(IReadOnlyList<SettingChoice> choices, params JsonNode?[] values)
    {
        List<SettingChoice> all = [.. choices];
        foreach (var value in values.OfType<JsonValue>().Select(v => v.GetValue<string>()).Distinct(StringComparer.Ordinal))
        {
            if (!all.Exists(c => string.Equals(c.Value, value, StringComparison.Ordinal)))
            {
                all.Add(new SettingChoice(value, value, "not offered by the panel"));
            }
        }

        return all;
    }

    private static string Shown(JsonNode? value) => value switch
    {
        null => "not set",
        JsonArray list when list.Count == 0 => "none",
        JsonArray list => string.Join(", ", list.Select(v => v!.GetValue<string>())),
        _ => value.GetValue<string>(),
    };

    // The system's zones, its own first: an empty value is the system's zone (docs/configuration.md, TimeZone).
    private static List<SettingChoice> TimeZones(TimeProvider time) =>
    [
        new(string.Empty, $"The system's zone ({time.LocalTimeZone.Id})"),
        .. TimeZoneInfo.GetSystemTimeZones()
            .Select(zone => zone.Id)
            .Order(StringComparer.Ordinal)
            .Select(id => new SettingChoice(id, id)),
    ];

    // As the daemon reads DigestTimes: the single DigestTime of earlier versions, else the start of day and 14:00.
    private static JsonArray DefaultDigestTimes(IConfiguration configuration)
    {
        if (configuration["DigestTime"] is { Length: > 0 } single && !string.IsNullOrWhiteSpace(single))
        {
            return new JsonArray(single.Trim());
        }

        var start = DaemonSettings.StartOfDay(configuration["StartOfDay"]);
        return new JsonArray(start.ToString("HH:mm", CultureInfo.InvariantCulture), "14:00");
    }
}

/// <summary>What a setting's words and checks may depend on beyond the configuration.</summary>
internal sealed record SettingsContext(TimeProvider Time);

/// <summary>
/// One setting of the Settings tab. <paramref name="Default"/> gives the value in use when no layer sets the
/// key; <paramref name="Check"/> is the daemon's own reading of it at start, which throws
/// <see cref="DaemonConfigurationException"/> on a value it cannot use; <paramref name="Normalize"/> gives the form a text
/// value is written and shown in. <paramref name="DefaultInCopy"/> false leaves the default out of the copy in
/// <c>loom.json</c> when no layer sets the key: a default that follows the system (its time zone) would be frozen there.
/// <paramref name="Inactive"/> says, from the settings in use, why the setting does not apply now (the tab greys it), or
/// null when it does.
/// </summary>
internal sealed record SettingDefinition(
    string Key,
    SettingKind Kind,
    string Label,
    string Help,
    SettingApplies Applies = SettingApplies.Restart,
    string? Placeholder = null,
    Func<IConfiguration, SettingsContext, JsonNode?>? Default = null,
    Func<IConfiguration, SettingsContext, IReadOnlyList<SettingChoice>>? Choices = null,
    Action<IConfiguration, SettingsContext>? Check = null,
    Func<string, string>? Normalize = null,
    bool DefaultInCopy = true,
    Func<IConfiguration, string?>? Inactive = null)
{
    /// <summary>
    /// The value <paramref name="configuration"/> gives the setting: a text, a list of texts, or null when unset; with
    /// <paramref name="defaults"/> false, a setting no layer sets is unset whatever its default.
    /// </summary>
    public JsonNode? Read(IConfiguration configuration, SettingsContext context, bool defaults = true)
    {
        if (Kind == SettingKind.List)
        {
            List<string> items =
            [
                .. configuration.GetSection(Key).GetChildren()
                    .Select(c => c.Value?.Trim())
                    .Where(v => !string.IsNullOrEmpty(v))
                    .Select(v => v!),
            ];
            if (items.Count > 0)
            {
                return new JsonArray([.. items.Select(i => JsonValue.Create(i))]);
            }
        }
        else if (configuration[Key] is { } text && !string.IsNullOrWhiteSpace(text))
        {
            // In the form the tab writes it: a JSON true written by hand reads "True", shown "true".
            return JsonValue.Create(Normalize?.Invoke(text.Trim()) ?? text.Trim());
        }

        if (!defaults)
        {
            return Kind == SettingKind.List ? new JsonArray() : null;
        }

        try
        {
            return Default?.Invoke(configuration, context) switch
            {
                null => Kind == SettingKind.List ? new JsonArray() : null,
                var value => value.DeepClone(),
            };
        }
        catch (DaemonConfigurationException)
        {
            // A default that depends on another setting the daemon cannot use (a digest time from a bad start of day).
            return null;
        }
    }

    /// <summary>
    /// The JSON written to <c>loom.json</c> for a value the page sent: null (wrapped) to remove the key, for null, an empty
    /// text or an empty list; a whole number as a number; null (not wrapped) when the value is not of the setting's kind.
    /// </summary>
    public Written? ToWrite(JsonNode? given)
    {
        if (given is null)
        {
            return new Written(null);
        }

        if (Kind == SettingKind.List)
        {
            if (given is not JsonArray list || list.Any(item => Text(item) is null))
            {
                return null;
            }

            List<string> items = [.. list.Select(item => Text(item)!.Trim()).Where(item => item.Length > 0)];
            return new Written(items.Count == 0 ? null : new JsonArray([.. items.Select(i => JsonValue.Create(i))]));
        }

        if (Text(given)?.Trim() is not { } text)
        {
            return null;
        }

        if (text.Length == 0)
        {
            return new Written(null);
        }

        if (Kind == SettingKind.Number && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            return new Written(JsonValue.Create(number));
        }

        // A text the daemon cannot use is written as typed, so that its own check refuses it with its own words.
        return new Written(JsonValue.Create(Normalize?.Invoke(text) ?? text));
    }

    // A text, or a number or a true/false as the configuration reads them; null for anything else.
    private static string? Text(JsonNode? node) => node is JsonValue value
        ? value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToJsonString(),
            _ => null,
        }
        : null;

    /// <summary>The value to write; <see cref="Value"/> null removes the key.</summary>
    internal sealed record Written(JsonNode? Value);
}

/// <summary>How the Settings tab shows a setting's value: the page lays it out, holding no rule.</summary>
public enum SettingKind
{
    /// <summary>One line of text.</summary>
    Text,

    /// <summary>A whole number, written to <c>loom.json</c> as a number.</summary>
    Number,

    /// <summary>A list of texts, shown as one line separated by commas.</summary>
    List,

    /// <summary>One of the setting's fixed choices.</summary>
    Choice,
}

/// <summary>When a change of a setting is in use.</summary>
public enum SettingApplies
{
    /// <summary>At the next poll and the next tray read: the daemon reads it live.</summary>
    Now,

    /// <summary>At the daemon's next start: the daemon reads it once, as it starts.</summary>
    Restart,
}

/// <summary>One choice of a setting with a fixed set, with the daemon's words for it.</summary>
/// <param name="Detail">More about the choice, for a provider its pinned model and last measurement.</param>
public sealed record SettingChoice(string Value, string Label, string? Detail = null);

/// <summary>What <c>GET /tray/settings</c> answers.</summary>
/// <param name="Instance">An id of this run of the daemon: the page tells a restarted daemon by it.</param>
/// <param name="RestartNeeded">True when a value saved is not yet in use.</param>
/// <param name="Problem">Why loom would not start with the settings as they are now saved (a hand edit), or null.</param>
/// <param name="Source">Where the settings come from: <c>store</c>, or <c>loom.json</c> on the fallback.</param>
/// <param name="SourceReason">Why the daemon fell back to <c>loom.json</c>; null while the store is the source.</param>
/// <param name="SourceNotice">The line the tab heads with on the fallback, "Settings from the file: &lt;reason&gt;"; else null.</param>
/// <param name="HandEdits">While the store is the source, the settings edited by hand in <c>loom.json</c>, not used; else null.</param>
public sealed record SettingsPage(
    string Instance,
    bool RestartNeeded,
    string? Problem,
    string Source,
    string? SourceReason,
    string? SourceNotice,
    string? HandEdits,
    IReadOnlyList<SettingView> Settings);

/// <summary>One setting as the tab shows it.</summary>
/// <param name="Value">The value in use: a text, a list of texts, or null when unset and without a default.</param>
/// <param name="Source"><c>default</c>, <c>store</c>, <c>loom.json</c> (on the fallback) or <c>environment</c>.</param>
/// <param name="ReadOnly">True when a layer over the user's settings sets it: the tab shows it and does not change it.</param>
/// <param name="Pending">True when the user's settings hold a value not yet in use.</param>
/// <param name="Saved">The value at the next start, when <see cref="Pending"/>; else null.</param>
/// <param name="Resettable">True when the user's settings hold a value for it, which "Reset to default" removes.</param>
public sealed record SettingView(
    string Key,
    string Label,
    string Help,
    SettingKind Kind,
    string? Placeholder,
    JsonNode? Value,
    string Source,
    string SourceLabel,
    bool ReadOnly,
    SettingApplies Applies,
    string AppliesLabel,
    bool Pending,
    JsonNode? Saved,
    string? PendingLabel,
    IReadOnlyList<SettingChoice>? Choices,
    bool Resettable)
{
    /// <summary>
    /// True when the setting does not apply with the other settings in use, so the tab shows it greyed and does not offer
    /// it: the models of extraction and of mention matching apply on the Claude
    /// subscription only, and with any other provider in use they are greyed.
    /// </summary>
    public bool Inactive { get; init; }

    /// <summary>
    /// While <see cref="Inactive"/>, why, in the daemon's words, naming what applies instead: the provider in use and its
    /// pinned model, as the provider's choice shows it ("gpt-6.1-terra (…)"); null otherwise.
    /// </summary>
    public string? InactiveLabel { get; init; }
}

/// <summary>Why one value, or <c>loom.json</c> as a whole (<see cref="Key"/> null), was refused.</summary>
public sealed record SettingReason(string? Key, string Reason);

/// <summary>The outcome of <see cref="PanelSettings.ChangeAsync"/>: the settings after writing, or the reasons, nothing written.</summary>
public sealed record SettingsChange(SettingsPage? Page, IReadOnlyList<SettingReason> Reasons)
{
    public static SettingsChange Written(SettingsPage page) => new(page, []);

    public static SettingsChange Refused(IReadOnlyList<SettingReason> reasons) => new(null, reasons);
}
