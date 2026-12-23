using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;

namespace Loom.Panel.Tests;

/// <summary>
/// Chromium, launched once per test class: each test opens its own browser context (its own cookies and permissions) on
/// its own daemon. The full Chromium in its headless mode (channel <c>chromium</c>), not the headless shell, which answers
/// every page that notifications are denied, whatever was granted.
/// </summary>
public sealed class Chromium : IAsyncLifetime
{
    private IPlaywright? _playwright;

    public IBrowser Browser { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true, Channel = "chromium" });
    }

    public async ValueTask DisposeAsync()
    {
        await Browser.DisposeAsync();
        _playwright?.Dispose();
    }
}

/// <summary>
/// The daemon of the scenarios (its fake clock, its stubbed extraction) on Kestrel, on a free loopback port chosen when it
/// starts, so that a browser reaches it as it reaches the real one.
/// </summary>
internal static class LoopbackDaemon
{
    /// <param name="root">The folder holding the daemon's configuration and data.</param>
    /// <param name="settings">More configuration keys, as the scenarios' daemon takes them.</param>
    /// <param name="port">The port, 0 for a free one; a fixed one lets a test start the daemon again where the page expects it.</param>
    /// <param name="environment">Keys set over <c>loom.json</c>, as <c>LOOM_</c> environment variables set them.</param>
    /// <param name="calendar">The user's calendar the daemon reads, or none.</param>
    /// <param name="transcripts">The Teams transcripts of its meetings, or none.</param>
    public static DaemonFactory Start(
        string root,
        IReadOnlyDictionary<string, string?>? settings = null,
        int port = 0,
        IReadOnlyDictionary<string, string?>? environment = null,
        FakeCalendar? calendar = null,
        FakeTranscripts? transcripts = null,
        FakeTranscripts? fireflies = null)
    {
        var all = new Dictionary<string, string?>(settings ?? new Dictionary<string, string?>())
        {
            ["Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var daemon = new DaemonFactory(root, settings: all, environment: environment, calendar: calendar, transcripts: transcripts, fireflies: fireflies);
        daemon.UseKestrel();
        daemon.StartServer();
        return daemon;
    }

    /// <summary>The daemon's address, <c>http://127.0.0.1:&lt;port&gt;/</c>.</summary>
    public static Uri Address(this DaemonFactory daemon) => daemon.ClientOptions.BaseAddress;
}

/// <summary>The panel page in a browser context, with the browser's clock under the test's control.</summary>
internal sealed class PanelPage : IAsyncDisposable
{
    // Records every notification the page raises, then lets the browser's own permission answer as usual: the page sees
    // the browser's Notification, and the test reads what was asked of it.
    private const string NotificationRecorder = """
        (() => {
          const real = window.Notification;
          const raised = [];
          function Recorded(title, options) {
            raised.push({ title, keys: options ? Object.keys(options) : [], body: options ? options.body : undefined, self: this });
            this.onclick = null;
          }
          Recorded.prototype.close = function () {};
          Object.defineProperty(Recorded, 'permission', { get: () => (real ? real.permission : 'denied') });
          Recorded.requestPermission = (...args) => real.requestPermission(...args);
          window.Notification = Recorded;
          window.__raised = raised;
        })();
        """;

    private PanelPage(IBrowserContext context, IPage page)
    {
        Context = context;
        Page = page;
    }

    public IBrowserContext Context { get; }

    public IPage Page { get; }

    public ILocator Now => Page.Locator("#now");

    public ILocator Waiting => Page.Locator("#waiting");

    public ILocator Deferred => Page.Locator("#deferred");

    public ILocator YourList => Page.Locator("#list");

    public ILocator Answered => Page.Locator("#answered");

    /// <summary>
    /// The tab of a panel by the panel's id: <c>#tab-now</c>, <c>#tab-list</c>, <c>#tab-suggestions</c>, <c>#tab-waiting</c>,
    /// <c>#tab-deferred</c>, <c>#tab-answered</c>, <c>#tab-people</c>, <c>#tab-meetings</c>, and the Meetings tab's own two,
    /// <c>#tab-meetings-memory</c> and <c>#tab-meetings-missing</c>. By id, since a tab's name carries its count
    /// ("Waiting 4").
    /// </summary>
    public ILocator Tab(string panel) => Page.Locator($"#tab-{panel}");

    /// <summary>The button at the top that opens and closes Settings, in place of the tabs' panels.</summary>
    public ILocator SettingsButton => Page.Locator("#open-settings");

    public ILocator TokenField => Page.GetByLabel("Local API token");

    /// <param name="path">Where the browser goes first: the page, or the login address an opener gives.</param>
    public static async Task<PanelPage> OpenAsync(Chromium chromium, DaemonFactory daemon, bool notificationsAllowed = true, string path = "/")
    {
        var address = daemon.Address().ToString().TrimEnd('/');
        var context = await chromium.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = address });
        if (notificationsAllowed)
        {
            await context.GrantPermissionsAsync(["notifications"], new BrowserContextGrantPermissionsOptions { Origin = address });
        }

        await context.AddInitScriptAsync(NotificationRecorder);
        var page = await context.NewPageAsync();
        await page.Clock.InstallAsync();
        await page.GotoAsync(path);
        return new PanelPage(context, page);
    }

    public async Task SignInAsync(string token)
    {
        await TokenField.FillAsync(token);
        await Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Open" }).ClickAsync();
    }

    public ILocator Card(string decisionId) => Page.Locator($"article[data-decision=\"{decisionId}\"]");

    public static ILocator Button(ILocator within, string name) =>
        within.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = name, Exact = true });

    /// <summary>Moves the page's clock past its next read of the daemon and waits until the page has read and drawn it.</summary>
    public async Task ReadAgainAsync()
    {
        var before = await Page.Locator("#last-read").GetAttributeAsync("data-reads");
        await Page.Clock.FastForwardAsync("00:31");
        await Page.WaitForFunctionAsync(
            "before => document.querySelector('#last-read').getAttribute('data-reads') !== before",
            before);
    }

    /// <summary>
    /// Stops the page's clock, a few seconds ahead: from here it moves only when the test moves it. Until then it also runs
    /// by itself, so on a busy machine what lasts five seconds ("Undo") would be over before the test looks.
    /// </summary>
    public async Task StopClockAsync()
    {
        var now = await Page.EvaluateAsync<long>("() => Date.now()");
        await Page.Clock.PauseAtAsync(DateTimeOffset.FromUnixTimeMilliseconds(now).AddSeconds(10).UtcDateTime);
    }

    /// <summary>Waits until the page has read the daemon at least once.</summary>
    public Task ReadAsync() =>
        Page.WaitForFunctionAsync("() => Number(document.querySelector('#last-read')?.getAttribute('data-reads') ?? '0') > 0");

    /// <summary>The notifications the page raised: the title and the keys and body of the options.</summary>
    public async Task<IReadOnlyList<RaisedNotification>> NotificationsAsync()
    {
        var json = await Page.EvaluateAsync<string>(
            "() => JSON.stringify(window.__raised.map(n => ({ title: n.title, keys: n.keys, body: n.body ?? null, clickable: typeof n.self.onclick === 'function' })))");
        return JsonSerializer.Deserialize<List<RaisedNotification>>(json, Web)!;
    }

    public async ValueTask DisposeAsync() => await Context.DisposeAsync();

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}

internal sealed record RaisedNotification(string Title, IReadOnlyList<string> Keys, string? Body, bool Clickable);

/// <summary>What the tests make the daemon hold, through MCP and the daemon's own polls on its fake clock.</summary>
internal static class Holding
{
    public static readonly DateOnly Thursday = new(2026, 11, 5);
    public static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A confirmed plan of the given steps, with their ids.</summary>
    public static async Task<(string PlanId, List<string> Steps)> ConfirmedAsync(DaemonFactory daemon, LoomMcp mcp, params ExtractedStep[] steps)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(steps));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        var plan = await mcp.CallAsync("confirm_candidate", new { planId });
        return (planId, [.. plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!)]);
    }

    /// <summary>One reminder due on Thursday at 09:00, and its open decision after the poll then.</summary>
    public static async Task<(string DecisionId, string PlanId, string StepId)> DueAsync(DaemonFactory daemon, LoomMcp mcp, string description = "Send the retention ADR")
    {
        var (planId, steps) = await ConfirmedAsync(daemon, mcp, Extracted.OnDate(description, Thursday));
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var decision = (await mcp.CallAsync("list_decisions")).EnumerateArray().Single(d => d.GetProperty("plan").GetString() == planId);
        return (decision.GetProperty("id").GetString()!, planId, steps[0]);
    }

    /// <summary>One candidate waiting: a reminder due on Thursday at 09:00, not confirmed.</summary>
    public static async Task<string> CandidateAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Send the retention ADR", Thursday)));
        return (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
    }

    /// <summary>
    /// A line written down through the box's route, as the panel sends it (<c>{"text", "quick", "noReminder", "image"}</c>);
    /// returns the step's id.
    /// </summary>
    public static async Task<string> WrittenDownAsync(DaemonFactory daemon, LoomMcp mcp, object body)
    {
        await Polls.StartedAsync(mcp);
        using var tray = daemon.CreateClient();
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var saved = await tray.PostAsJsonAsync(new Uri("/tray/capture", UriKind.Relative), body, TestContext.Current.CancellationToken);
        saved.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return json.RootElement.GetProperty("step").GetString()!;
    }

    /// <summary>One decision due on Thursday at 09:00, deferred ("later"), with no other card in Now.</summary>
    public static async Task<string> DeferredAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        var (decisionId, _, _) = await DueAsync(daemon, mcp);
        await mcp.CallAsync("defer_decision", new { decisionId });
        return decisionId;
    }

    public static async Task<string> PlanStatusAsync(LoomMcp mcp, string planId) =>
        (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("status").GetString()!;

    public static async Task<string> StepStateAsync(LoomMcp mcp, string planId) =>
        (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("state").GetString()!;

    public static async Task<string> DispositionAsync(LoomMcp mcp, string decisionId) =>
        (await mcp.CallAsync("list_decisions")).EnumerateArray().Single(d => d.GetProperty("id").GetString() == decisionId).GetProperty("disposition").GetString()!;
}
