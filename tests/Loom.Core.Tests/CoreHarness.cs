using Loom.Core.Application;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Core.Tests;

/// <summary>
/// The application for one owner over a real store on a temporary file, a fake clock, the stubbed extraction, match and
/// recall operations and, when the test gives them, a scripted source feed and the stubbed rewrite of a question. A restart is <see cref="Restart"/>: the instance is dropped and a
/// new one opens the same file.
/// </summary>
internal sealed class CoreHarness : IDisposable
{
    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    public static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    public static readonly LoomSettings Settings = new("Dario Conti", Zone, new TimeOnly(9, 0));

    private readonly TempFolder _folder = new();

    /// <param name="settings">The settings the application is opened with; <see cref="Settings"/> when none is given.</param>
    public CoreHarness(
        string owner = "dario",
        ScriptedFeed? feed = null,
        FakeWorkTracker? workTracker = null,
        IReadOnlyList<FakeWorkTracker>? workTrackers = null,
        LoomSettings? settings = null,
        FakeCalendar? calendar = null,
        FakeTranscripts? transcripts = null,
        StubRewriteQuestion? rewrite = null,
        FakeChats? chats = null,
        FakeTranscripts? fireflies = null,
        FakeLinearTracker? linear = null,
        IReadOnlyList<ScriptedFeed>? moreFeeds = null)
    {
        MoreFeeds = moreFeeds ?? [];
        Linear = linear;
        Fireflies = fireflies;
        Chats = chats;
        Rewrite = rewrite;
        Calendar = calendar;
        Transcripts = transcripts;
        Owner = new OwnerId(owner);
        Feed = feed;
        WorkTrackers = workTrackers ?? (workTracker is null ? [] : [workTracker]);
        AppSettings = settings ?? Settings;
        Store = SqliteStore.Open(_folder.File("loom.db"));
        App = LoomApp.Open(Owner, Ports(), AppSettings);
    }

    /// <summary>The settings the application was opened with.</summary>
    public LoomSettings AppSettings { get; private set; }

    public OwnerId Owner { get; }

    /// <summary>Wednesday 2026-11-04, 10:30 in the test zone.</summary>
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 4, 9, 30, 0, TimeSpan.Zero));

    public StubExtraction Extraction { get; } = new();

    /// <summary>The match operation, stubbed at the level of its meaning; with no pairing it matches nothing.</summary>
    public StubMentionMatch MentionMatch { get; } = new();

    /// <summary>The Answer recall operation, stubbed at the level of its meaning; with no answer declared it covers nothing.</summary>
    public StubAnswerRecall Recall { get; } = new();

    /// <summary>
    /// The Rewrite question operation, stubbed at the level of its meaning, or null for none: then recall searches on
    /// the question's own terms, and says the rewrite is unavailable.
    /// </summary>
    public StubRewriteQuestion? Rewrite { get; }

    /// <summary>The transcript files as the test declares them; a file declared neither read nor refused cannot be opened.</summary>
    public FakeTranscriptFiles Files { get; } = new();

    /// <summary>The user's calendar, or null for none.</summary>
    public FakeCalendar? Calendar { get; }

    /// <summary>
    /// The Teams transcripts of the calendar's meetings, or null for none; a test sets them before
    /// <see cref="Restart"/> to start the application again with them, as a daemon starts on an older store.
    /// </summary>
    public FakeTranscripts? Transcripts { get; set; }

    /// <summary>
    /// The Fireflies transcripts of the calendar's meetings, the watch's second source, or null for none;
    /// a test sets them before <see cref="Restart"/> to start the application again with them.
    /// </summary>
    public FakeTranscripts? Fireflies { get; set; }

    /// <summary>
    /// The user's Teams chats, or null for none; a test sets them before <see cref="Restart"/> to start the
    /// application again with or without them, as a daemon started with <c>Chats:ReadEveryMinutes</c> on or at 0.
    /// </summary>
    public FakeChats? Chats { get; set; }

    /// <summary>
    /// The source feed every poll reads, or null when only pasted text comes in; a test sets another before <see cref="Restart"/>
    /// to start the application again with it, as the daemon starts with a feed switched on or off.
    /// </summary>
    public ScriptedFeed? Feed { get; set; }

    /// <summary>
    /// Further feeds every poll reads after <see cref="Feed"/>, in order, as the host registers several; empty by default.
    /// </summary>
    public IReadOnlyList<ScriptedFeed> MoreFeeds { get; }

    /// <summary>
    /// The feeds the application is opened with switched off; empty by default. A test sets them before
    /// <see cref="Restart"/>.
    /// </summary>
    public IReadOnlyList<SourceKey> SwitchedOff { get; set; } = [];

    /// <summary>The work trackers references are resolved through, in the order the host would register them; empty when none is configured.</summary>
    public IReadOnlyList<FakeWorkTracker> WorkTrackers { get; }

    /// <summary>A Linear tracker registered after <see cref="WorkTrackers"/>, as the host registers it, or null for none.</summary>
    public FakeLinearTracker? Linear { get; }

    public SqliteStore Store { get; private set; }

    public LoomApp App { get; private set; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Pastes a text that the extraction reads as <paramref name="steps"/>, and returns the candidate. It reads the
    /// candidate back, so the candidate counts as presented at the current time.
    /// </summary>
    public async Task<Plan> CandidateAsync(params Loom.Core.Extraction.ExtractedStep[] steps)
    {
        Extraction.Yields(Extracted.Plan(steps));
        var result = await App.AddSourceTextAsync("text " + Guid.NewGuid().ToString("N"), Ct);
        var id = Assert.IsType<PlanId>(result.Candidate);
        var detail = await App.GetPlanAsync(id, Ct);
        return Assert.IsType<PlanDetail>(detail).Plan;
    }

    /// <summary>A candidate as <see cref="CandidateAsync"/> makes it, confirmed without edits.</summary>
    public async Task<Plan> ConfirmedAsync(params Loom.Core.Extraction.ExtractedStep[] steps)
    {
        var candidate = await CandidateAsync(steps);
        return await App.ConfirmCandidateAsync(candidate.Id, null, Ct);
    }

    /// <summary>Moves the clock to <paramref name="at"/> and runs one poll that starts then.</summary>
    public async Task PollAtAsync(DateTimeOffset at)
    {
        Time.SetUtcNow(at);
        await App.RunPollAsync(Ct);
    }

    /// <summary>The plan, as a read returns it now.</summary>
    public async Task<Plan> PlanAsync(PlanId id) => Assert.IsType<PlanDetail>(await App.GetPlanAsync(id, Ct)).Plan;

    /// <summary>The step, as a read of its plan returns it now.</summary>
    public async Task<Step> StepAsync(PlanId plan, StepId step) => (await PlanAsync(plan)).Steps.Single(s => s.Id == step);

    /// <summary>The decisions not yet answered that ask about <paramref name="step"/>.</summary>
    public async Task<List<Loom.Core.Decisions.Decision>> DecisionsAboutAsync(StepId step) =>
        [.. (await App.ListDecisionsAsync(Ct)).Where(d => d.Steps.Contains(step))];

    /// <summary>What the tray would have on screen now, or null for nothing.</summary>
    public Task<Flyout?> FlyoutAsync() => App.GetFlyoutAsync(Ct);

    /// <summary>
    /// The tray's report of a flyout it has on screen: its decisions, and the digest's end and candidates when it shows one.
    /// </summary>
    public static FlyoutReport ReportOf(Flyout flyout) =>
        new([.. flyout.Decisions.Select(d => d.Id)], flyout.Digest?.Until, flyout.Digest is { } digest ? [.. digest.Candidates.Select(c => c.Id)] : null);

    /// <summary>The user's start of day on <paramref name="date"/>: when a step extracted with that date is due.</summary>
    public static DateTimeOffset StartOfDay(DateOnly date) =>
        new(date.ToDateTime(Settings.StartOfDay), Zone.BaseUtcOffset);

    /// <summary>A restart with other settings, as the daemon applies a setting changed "at restart".</summary>
    public void Restart(LoomSettings settings)
    {
        AppSettings = settings;
        Restart();
    }

    public void Restart()
    {
        App.Dispose();
        Store = SqliteStore.Open(_folder.File("loom.db"));
        App = LoomApp.Open(Owner, Ports(), AppSettings);
    }

    public void Dispose()
    {
        App.Dispose();
        _folder.Dispose();
    }

    private List<ISourceFeed>? Feeds() =>
        Feed is null && MoreFeeds.Count == 0 ? null : [.. Feed is null ? Array.Empty<ScriptedFeed>() : [Feed], .. MoreFeeds];

    private LoomPorts Ports() => new(
        Store, Extraction, Time, Feeds(), [.. WorkTrackers, .. Linear is null ? Array.Empty<IWorkTracker>() : [Linear]], MentionMatch, SwitchedOff, Calendar, Transcripts, Recall, Rewrite, Files, Chats, Fireflies);
}
