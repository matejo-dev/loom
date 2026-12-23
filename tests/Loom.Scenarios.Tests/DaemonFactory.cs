using System.Net.Http.Headers;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Core.Mentions;
using Loom.Host;
using Loom.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The daemon in memory, with its own configuration and data folders, its own Claude Code projects and Codex sessions folders, a fake
/// Azure DevOps, a fake clock and the stubbed extraction. Passing the root of an earlier instance starts the daemon again on the same
/// files: that is a restart.
/// </summary>
public sealed class DaemonFactory : WebApplicationFactory<Program>
{
    private readonly bool _ownsRoot;
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly bool _stubExtraction;
    private readonly IReadOnlyDictionary<string, string?> _environment;

    /// <param name="root">The folder holding config and data; null for a new temporary one, deleted on dispose.</param>
    /// <param name="owner">The owner the daemon serves.</param>
    /// <param name="settings">More configuration keys, set over the shipped ones.</param>
    /// <param name="stubExtraction">False keeps the extraction the daemon builds from its configuration.</param>
    /// <param name="environment">
    /// Keys set over <c>loom.json</c>, as <c>LOOM_</c> environment variables set them: a layer the daemon reads
    /// after its user files, unlike <paramref name="settings"/>, which <c>loom.json</c> overrides.
    /// </param>
    /// <param name="calendar">
    /// The user's calendar as the test scripts it; null for none, so that no test ever starts Claude Code for a real read.
    /// </param>
    public DaemonFactory(
        string? root = null,
        string owner = "dario",
        IReadOnlyDictionary<string, string?>? settings = null,
        bool stubExtraction = true,
        IReadOnlyDictionary<string, string?>? environment = null,
        FakeCalendar? calendar = null,
        FakeTranscripts? transcripts = null,
        FakeChats? chats = null,
        FakeTranscripts? fireflies = null)
    {
        Fireflies = fireflies;
        Chats = chats;
        Calendar = calendar;
        Transcripts = transcripts;
        _ownsRoot = root is null;
        Root = root ?? Path.Combine(Path.GetTempPath(), "loom-tests-" + Guid.NewGuid().ToString("N"));
        Owner = owner;
        _settings = settings ?? new Dictionary<string, string?>();
        _stubExtraction = stubExtraction;
        _environment = environment ?? new Dictionary<string, string?>();

        // An empty projects folder, so that the session feed reads nothing rather than failing at every poll: a feed failing
        // at three polls in a row raises a notice, a decision that tests not about it do not expect.
        Directory.CreateDirectory(ProjectsDir);

        // The same for the Codex sessions (test infrastructure): no scenario reads the developer's own
        // ~/.codex, and every scenario not about Codex sees no Codex session.
        Directory.CreateDirectory(CodexSessionsDir);
    }

    public string Root { get; }

    public string Owner { get; }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));

    /// <summary>The calendar the daemon reads on its calendar schedule, or null for none.</summary>
    public FakeCalendar? Calendar { get; }

    /// <summary>The Teams transcripts of the calendar's meetings, or null for none.</summary>
    public FakeTranscripts? Transcripts { get; }

    /// <summary>The Fireflies transcripts of the calendar's meetings, or null for none.</summary>
    public FakeTranscripts? Fireflies { get; }

    /// <summary>
    /// The user's Teams chats, read on their own schedule; null for none, so that no test ever starts
    /// Claude Code for a real read.
    /// </summary>
    public FakeChats? Chats { get; }

    public StubExtraction Extraction { get; } = new();

    /// <summary>The match operation, stubbed at the level of its meaning when the extraction is stubbed.</summary>
    public StubMentionMatch MentionMatch { get; } = new();

    /// <summary>The Answer recall operation, stubbed at the level of its meaning when the extraction is stubbed.</summary>
    public StubAnswerRecall Recall { get; } = new();

    /// <summary>
    /// The Rewrite question operation, stubbed at the level of its meaning when the extraction is stubbed; with no
    /// terms declared it adds none.
    /// </summary>
    public StubRewriteQuestion Rewrite { get; } = new();

    /// <summary>
    /// Azure DevOps as the daemon sees it: every call of the PR feed goes to this fake, never to the network. The feed
    /// reads it only when a test sets <c>Sources:Ado:Organization</c> (to <see cref="FakeAdo.Organization"/>) and
    /// <c>AdoPat</c>.
    /// </summary>
    public FakeAdo Ado { get; } = new();

    /// <summary>
    /// GitHub as the daemon sees it: every GitHub call goes to this fake, never to the network. Read only when a test sets
    /// <c>Sources:GitHub:Organizations</c> and the owner's token.
    /// </summary>
    public FakeGitHub GitHub { get; } = new();

    /// <summary>
    /// Linear's GraphQL API as the daemon sees it: every call of the key route goes to this fake, never to
    /// the network. Read only when a test sets <c>Sources:Linear:Route</c> to <c>key</c>.
    /// </summary>
    public FakeLinearApi LinearApi { get; } = new();

    public string ConfigDir => Path.Combine(Root, "config");

    public string DataDir => Path.Combine(Root, "data");

    /// <summary>
    /// The Claude Code projects folder the daemon reads sessions from: always one of the test's own, so that no test
    /// reads the sessions of whoever runs it. It exists, empty, from the start.
    /// </summary>
    public string ProjectsDir => Path.Combine(Root, "claude", "projects");

    /// <summary>
    /// The Codex sessions folder the daemon reads: always one of the test's own, the first of
    /// <c>Sources:Codex:SessionsFolders</c>, so that no test reads the Codex sessions of whoever runs it. It exists, empty,
    /// from the start.
    /// </summary>
    public string CodexSessionsDir => Path.Combine(Root, "codex", "sessions");

    /// <summary>The local API token, as written to the secrets file when the daemon starts.</summary>
    public string Token => Services.GetRequiredService<LocalApiTokenHolder>().Value;

    /// <summary>An MCP client authenticated with the daemon's token.</summary>
    public Task<LoomMcp> ConnectAsync() => ConnectAsync(Token);

    public async Task<LoomMcp> ConnectAsync(string token)
    {
        var http = CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Relative to the client's base address: the in-memory server's, or the real loopback port of a daemon on Kestrel.
        var endpoint = new Uri(http.BaseAddress!, "/mcp");
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp },
            http,
            ownsHttpClient: true);

        // The client's first request has five seconds by default. On a busy machine the in-memory server can take longer, and it
        // answers the cancelled request with 499, which fails the connection. The 60 seconds of the whole handshake still hold.
        var options = new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan };
        return new LoomMcp(await McpClient.CreateAsync(transport, options, cancellationToken: TestContext.Current.CancellationToken));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("LOOM_CONFIG_DIR", ConfigDir);
        builder.UseSetting("LOOM_DATA_DIR", DataDir);
        builder.UseSetting("Owner", Owner);
        builder.UseSetting("UserName", "Dario Conti");
        builder.UseSetting("TimeZone", "UTC");
        builder.UseSetting("StartOfDay", "09:00");
        builder.UseSetting("Sources:ClaudeCode:ProjectsFolder", ProjectsDir);
        builder.UseSetting("Sources:Codex:SessionsFolders:0", CodexSessionsDir);
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        if (_environment.Count > 0)
        {
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(_environment));
        }

        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, InMemoryLocalPort>();
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Time));
            services.Replace(ServiceDescriptor.Singleton(new CalendarPort(Calendar, Transcripts, Fireflies)));
            services.Replace(ServiceDescriptor.Singleton(new ChatPort(Chats)));
            services.AddHttpClient(AdoFeedSettings.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Ado);
            services.AddHttpClient(GitHubSettings.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => GitHub);
            services.AddHttpClient(LinearSettings.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => LinearApi);
            if (_stubExtraction)
            {
                services.Replace(ServiceDescriptor.Singleton<IExtractOperation>(Extraction));
                services.Replace(ServiceDescriptor.Singleton<IMatchMentionsOperation>(MentionMatch));
                services.Replace(ServiceDescriptor.Singleton<IAnswerRecallOperation>(Recall));
                services.Replace(ServiceDescriptor.Singleton<IRewriteQuestionOperation>(Rewrite));
            }
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing)
        {
            WaitUntilTheDaemonIsGone();
        }

        if (disposing && _ownsRoot && Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }

    // The factory's dispose can return while the program's own Run() is still stopping the daemon on another
    // thread. The daemon releases its database and then its instance lock when it stops, so a free lock means
    // the files are closed: only then may a test delete the folder or start the daemon again on it.
    private void WaitUntilTheDaemonIsGone()
    {
        var lockFile = new LoomPaths(ConfigDir, DataDir).LockFile;
        if (!Directory.Exists(DataDir))
        {
            return;
        }

        var gone = SpinWait.SpinUntil(
            () =>
            {
                using var probe = SingleInstanceLock.TryAcquire(lockFile);
                return probe is not null;
            },
            TimeSpan.FromSeconds(10));
        if (!gone)
        {
            throw new TimeoutException($"The daemon still holds {lockFile} 10 seconds after it was disposed.");
        }
    }
}

/// <summary>
/// The in-memory server has no socket, so a request reaches the daemon with no local port (0). The daemon refuses a
/// <c>Host</c> or an <c>Origin</c> that is not on its own port, the port the connection came in on; this gives
/// each in-memory request the port of the client's base address (<c>http://localhost</c>, 80), as Kestrel gives the port
/// it listens on. A daemon on Kestrel keeps its real port.
/// </summary>
internal sealed class InMemoryLocalPort : IStartupFilter
{
    public const int Port = 80;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, following) =>
        {
            if (context.Connection.LocalPort == 0)
            {
                context.Connection.LocalPort = Port;
            }

            return following(context);
        });
        next(app);
    };
}

/// <summary>An MCP client that calls loom's tools and reads their JSON answers.</summary>
public sealed class LoomMcp(McpClient client) : IAsyncDisposable
{
    public McpClient Client { get; } = client;

    public async Task<IReadOnlyList<string>> ToolNamesAsync() =>
        [.. (await Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name)];

    /// <summary>Calls a tool that must succeed and returns its JSON answer.</summary>
    public async Task<JsonElement> CallAsync(string tool, object? arguments = null)
    {
        var result = await InvokeAsync(tool, arguments);
        var text = Text(result);
        Assert.False(result.IsError == true, $"{tool} failed: {text}");
        using var json = JsonDocument.Parse(text);
        return json.RootElement.Clone();
    }

    /// <summary>Calls a tool that must fail and returns the message it gave.</summary>
    public async Task<string> CallFailingAsync(string tool, object? arguments = null)
    {
        var result = await InvokeAsync(tool, arguments);
        Assert.True(result.IsError == true, $"{tool} was expected to fail but answered: {Text(result)}");
        return Text(result);
    }

    public ValueTask DisposeAsync() => Client.DisposeAsync();

    private async Task<CallToolResult> InvokeAsync(string tool, object? arguments)
    {
        var args = arguments is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments));
        return await Client.CallToolAsync(tool, args, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
}
