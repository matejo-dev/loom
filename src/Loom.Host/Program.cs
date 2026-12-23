using System.Globalization;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Core;
using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Core.Mentions;
using Loom.Host;
using Loom.Sources.ClaudeCode;
using Loom.Sources.Codex;
using Loom.Sources.Files;
using Loom.Sources.Linear;
using Loom.Sources.M365;
using Loom.Store.Sqlite;

// A verb first: the executable is also the panel's opener and the terminal's way to
// write something down, on every system, and starts no daemon then. Without a verb its arguments are the daemon's
// configuration.
if (LoomVerbs.Of(args) is { } verb)
{
    return verb switch
    {
        LoomVerbs.Open => await PanelOpener.RunAsync(args[1..]),
        LoomVerbs.Add => await TerminalCapture.RunAsync(args[1..]),
        LoomVerbs.Setup => await LoomSetup.RunAsync(args[1..]),
        _ => LoomVerbs.Unknown(verb, Console.Error),
    };
}

// The shipped appsettings.json is beside the executable, whatever folder the daemon is started from: the default is the
// current folder, which also has every folder under it watched.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
var paths = LoomConfiguration.AddUserSources(builder.Configuration);

// A daemon the tray starts has no console: it writes its log to loom.log in the data folder too.
var logToFile = builder.Configuration.GetValue<bool>("LogToFile");

var instanceLock = SingleInstanceLock.TryAcquire(paths.LockFile);
if (instanceLock is null)
{
    var reason = $"loom is already running (lock held on {paths.LockFile}); this instance exits.";
    await Console.Error.WriteLineAsync(reason);
    LogCannotStart(reason, paths, logToFile);
    return 1;
}

// A restart mark is the last stop's: this start is the one it asked for, or it was not followed.
SettingsApi.ForgetRestart(paths);

// The store first, since it holds the settings: a store loom refuses (written by a newer loom, or
// failing quick_check) stops the daemon here, as before, leaving the store and loom.json as they are. Then the store
// becomes the source of the settings, or loom.json stays it and the daemon says why. The owner is not a setting: it is
// read before, from loom.json, the environment or the command line.
SqliteStore store;
try
{
    store = SqliteStore.Open(paths.DatabaseFile);
}
catch (StoreOpenException ex)
{
    await Console.Error.WriteLineAsync($"loom cannot start: {ex.Message}");
    LogCannotStart(ex.Message, paths, logToFile);
    instanceLock.Dispose();
    return 1;
}

var (owner, settingsTable, settingsOrigin) = StoredSettings.Start(builder.Configuration, paths, store, TimeProvider.System);
var port = LoomConfiguration.Port(builder.Configuration);
builder.WebHost.UseUrls(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}"));

if (logToFile)
{
    builder.Services.AddSingleton<ILoggerProvider>(sp => new FileLoggerProvider(paths.LogFile, sp.GetRequiredService<TimeProvider>()));
}

builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(TimeProvider.System);
var localApiToken = LocalApiToken.LoadOrCreate(paths.SecretsFile);
builder.Services.AddSingleton(new LocalApiTokenHolder(localApiToken));
// secrets.json as this start leaves it, its token written: a later change is offered a restart.
var secretsAtStart = SecretsFileChange.HashOf(paths.SecretsFile);
builder.Services.AddSingleton(sp => new SecretsFileChange(paths.SecretsFile, secretsAtStart, localApiToken, sp.GetRequiredService<PanelSettings>()));
builder.Services.AddSingleton<PanelSession>();
builder.Services.AddSingleton<PanelCodes>();
builder.Services.AddSingleton<PanelSettings>();
builder.Services.AddSingleton(sp => new DaemonInfo(
    typeof(DaemonInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
    sp.GetRequiredService<TimeProvider>().GetUtcNow()));
// The one Claude Code runner of the daemon, shared by the subscription extraction and the calendar: one call at a time,
// since both draw on the same plan limits.
builder.Services.AddSingleton(sp => new ClaudeCodeRunner(
    new CliProcess(), ClaudeCodeCli.FromSetting(sp.GetRequiredService<IConfiguration>()["ClaudeCode:Cli"]), ClaudeSubscriptionExtractionSettings.CallTimeout));
builder.Services.AddSingleton(sp => ExtractionSettings.Read(sp.GetRequiredService<IConfiguration>()) switch
{
    ClaudeSubscriptionExtractionSettings subscription => subscription with { Runner = sp.GetRequiredService<ClaudeCodeRunner>() },
    var other => other,
});
builder.Services.AddSingleton(sp => sp.GetRequiredService<ExtractionSettings>().CreateOperations());
builder.Services.AddSingleton(sp => sp.GetRequiredService<SemanticOperations>().Extract);
builder.Services.AddSingleton(sp => sp.GetRequiredService<SemanticOperations>().MatchMentions);
builder.Services.AddSingleton(sp => sp.GetRequiredService<SemanticOperations>().AnswerRecall);
builder.Services.AddSingleton(sp => sp.GetRequiredService<SemanticOperations>().RewriteQuestion);
builder.Services.AddSingleton(sp => PollSchedule.Read(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => DaemonSettings.Read(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(store);
builder.Services.AddSingleton(settingsTable);
builder.Services.AddSingleton(settingsOrigin);
builder.Services.AddSingleton(sp => CalendarSettings.Read(sp.GetRequiredService<IConfiguration>()));
// Claude Code saves a large tool result under its own projects folder: the one in the home folder, since the runner
// removes every CLAUDE* variable, CLAUDE_CONFIG_DIR included, whatever folder the session feed is set to read.
builder.Services.AddSingleton(sp => sp.GetRequiredService<CalendarSettings>().CreatePort(
    sp.GetRequiredService<ClaudeCodeRunner>(),
    ClaudeCodeSessionOptions.DefaultProjectsFolder(null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))));
builder.Services.AddSingleton(sp => ChatsSettings.Read(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => sp.GetRequiredService<ChatsSettings>().CreatePort(
    sp.GetRequiredService<ClaudeCodeRunner>(),
    ClaudeCodeSessionOptions.DefaultProjectsFolder(null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))));
builder.Services.AddHttpClient(AdoFeedSettings.HttpClientName);
builder.Services.AddHttpClient(GitHubSettings.HttpClientName);
builder.Services.AddHttpClient(LinearSettings.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RedactLoggedHeaders(["Authorization"]);
builder.Services.AddSingleton(sp =>
{
    var settings = sp.GetRequiredService<DaemonSettings>();
    var time = sp.GetRequiredService<TimeProvider>();

    // The session feeds, one per projects folder, are registered only while they are switched on; switched off,
    // their records are marked so, and on again they start from their baseline.
    ClaudeCodeSessionFeed[] sessions =
    [
        .. SessionFeedSettings.Read(sp.GetRequiredService<IConfiguration>(), paths, settings.Settings.TimeZone)
            .Select(options => new ClaudeCodeSessionFeed(options, time)),
    ];
    var sessionsOn = SessionFeedSettings.Enabled(sp.GetRequiredService<IConfiguration>());
    List<ISourceFeed> feeds = sessionsOn ? [.. sessions] : [];
    var codexSessions = CodexSessionSettings.Read(sp.GetRequiredService<IConfiguration>(), settings.Settings.TimeZone);
    var codexOn = CodexSessionSettings.Enabled(sp.GetRequiredService<IConfiguration>());
    if (codexOn)
    {
        feeds.AddRange(codexSessions.Select(options => new CodexSessionFeed(options, time)));
    }
    feeds.AddRange(AdoFeedSettings.CreateFeeds(
        sp.GetRequiredService<IConfiguration>(), settings.Settings.TimeZone, sp.GetRequiredService<IHttpClientFactory>(), time));

    feeds.AddRange(GitHubSettings.CreatePullRequestFeeds(
        sp.GetRequiredService<IConfiguration>(), settings.Settings.TimeZone, sp.GetRequiredService<IHttpClientFactory>(), time));
    feeds.AddRange(GitHubSettings.CreateIssueFeeds(
        sp.GetRequiredService<IConfiguration>(), settings.Settings.TimeZone, sp.GetRequiredService<IHttpClientFactory>(), time));
    // The Slack channels, through Claude Code's Slack connector; none listed, Slack is switched off, and listed again it
    // starts from then.
    var slack = SlackSettings.Read(sp.GetRequiredService<IConfiguration>()).CreateFeed(
        sp.GetRequiredService<ClaudeCodeRunner>(),
        ClaudeCodeSessionOptions.DefaultProjectsFolder(null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
        settings.Settings.TimeZone, time, cancellationToken => sp.GetRequiredService<LoomApp>().ListPeopleAsync(null, cancellationToken));
    if (slack is not null)
    {
        feeds.Add(slack);
    }

    var trackers = WorkTrackers(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHttpClientFactory>(),
        settings.Linear, sp.GetRequiredService<ClaudeCodeRunner>(), time);
    feeds.AddRange(trackers.OfType<LinearWorkTracker>()
        .Select(tracker => tracker.CreateIssueFeed(settings.Settings.TimeZone, time)));

    // The Teams chats, read on their own schedule; switched off (0), their record is marked so, and on again their first
    // read starts from then, reading nothing written before.
    var chats = sp.GetRequiredService<ChatPort>().Source;
    List<SourceKey> switchedOff = sessionsOn ? [] : [.. sessions.Select(feed => feed.Name)];
    if (!codexOn)
    {
        switchedOff.AddRange(codexSessions.Select(options => CodexSessionFeed.NameOf(options.SessionsFolder)));
    }

    if (chats is null)
    {
        switchedOff.Add(M365Chats.FeedKey);
    }

    if (slack is null)
    {
        switchedOff.Add(SlackSettings.FeedKey);
    }

    return LoomApp.Open(
        settings.Owner,
        new LoomPorts(
            sp.GetRequiredService<SqliteStore>(),
            sp.GetRequiredService<IExtractOperation>(),
            time,
            feeds,
            trackers,
            sp.GetRequiredService<IMatchMentionsOperation>(),
            switchedOff,
            sp.GetRequiredService<CalendarPort>().Source,
            sp.GetRequiredService<CalendarPort>().Transcripts,
            sp.GetRequiredService<IAnswerRecallOperation>(),
            sp.GetRequiredService<IRewriteQuestionOperation>(),
            new TranscriptFileReader(),
            chats,
            sp.GetRequiredService<CalendarPort>().Fireflies),
        // A step is late when the poll that made it due started more than one poll interval after its time.
        // The calendar's interval is the core's to apply, which knows when the day's last meeting ends.
        // The days an image is kept and the days a missing transcript is listed are asked of the settings at each poll, so that a change applies at once, and so are the ignored suggestions that hide a type, at each listing.
        settings.Settings with
        {
            PollInterval = sp.GetRequiredService<PollSchedule>().Interval,
            CalendarReadEvery = sp.GetRequiredService<CalendarSettings>().ReadEvery,
            ImageDaysKept = sp.GetRequiredService<PanelSettings>().ImageDaysKept,
            MissingTranscriptDaysKept = sp.GetRequiredService<PanelSettings>().MissingTranscriptDaysKept,
            HideSuggestionsAfterIgnored = sp.GetRequiredService<PanelSettings>().HideSuggestionsAfterIgnored,
        });
});
builder.Services.AddHostedService<PollLoop>();
builder.Services.AddHostedService<CalendarLoop>();
builder.Services.AddHostedService<ChatsLoop>();
builder.Services.AddHostedService<DailyCopyLoop>();
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<LoomTools>(LoomJson.Options);

var app = builder.Build();

try
{
    // Resolved now: the start time is the start of the daemon, and a bad setting or a database loom
    // refuses stops the daemon here with a message, not at the first call of a tool.
    app.Services.GetRequiredService<DaemonInfo>();
    app.Services.GetRequiredService<LoomApp>();
    app.Services.GetRequiredService<PollSchedule>();
}
catch (DaemonConfigurationException ex)
{
    await Console.Error.WriteLineAsync($"loom cannot start: {ex.Message}");
    DaemonLog.CannotStart(app.Logger, ex.Message);
    instanceLock.Dispose();
    return 1;
}

// Started from the store: loom.json becomes its complete copy again, a hand edit since the last copy included. On the
// fallback the file is the source and stays as it is.
if (settingsOrigin.IsStore)
{
    app.Services.GetRequiredService<PanelSettings>().WriteCopy();
}
else
{
    DaemonLog.SettingsFromFile(app.Logger, settingsOrigin.Reason!);
}

// The daemon's files (database, lock) are released when it stops, not when the container is disposed later.
var loom = app.Services.GetRequiredService<LoomApp>();
app.Lifetime.ApplicationStopped.Register(() =>
{
    loom.Dispose();
    instanceLock.Dispose();
});
app.Lifetime.ApplicationStarted.Register(() =>
{
    var version = app.Services.GetRequiredService<DaemonInfo>().Version;
    var address = string.Join(' ', app.Urls);
    DaemonLog.Started(app.Logger, version, address);
});

// Every request first: its Host and Origin, then the credential its surface asks for.
app.UseLocalAccess();
app.MapMcp("/mcp");
app.MapTray();
app.MapPanel();
app.MapSettings();

app.Run();
return 0;

// Why the daemon does not start, in loom.log when it writes one, before the daemon has a log of its own.
static void LogCannotStart(string reason, LoomPaths paths, bool logToFile)
{
    if (logToFile)
    {
        using var file = new FileLoggerProvider(paths.LogFile, TimeProvider.System);
        var logger = file.CreateLogger(typeof(Program).FullName!);
        DaemonLog.CannotStart(logger, reason);
    }
}

// One work tracker per configured credential: Azure DevOps first, then each GitHub
// owner, then Linear.
static List<IWorkTracker> WorkTrackers(
    IConfiguration configuration, IHttpClientFactory http, LinearSettings linear, ClaudeCodeRunner runner, TimeProvider time)
{
    List<IWorkTracker> trackers = [];
    if (AdoFeedSettings.CreateWorkTracker(configuration, http, time) is { } ado)
    {
        trackers.Add(ado);
    }

    trackers.AddRange(GitHubSettings.CreateWorkTrackers(configuration, http, time));
    if (linear.CreateWorkTracker(http, runner,
        ClaudeCodeSessionOptions.DefaultProjectsFolder(null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), time) is { } tracker)
    {
        trackers.Add(tracker);
    }

    return trackers;
}

/// <summary>Entry point type, public so that the scenario tests can start the daemon in memory.</summary>
public partial class Program;
