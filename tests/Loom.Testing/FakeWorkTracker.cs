using System.Globalization;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Testing;

/// <summary>
/// One work tracker at the level of its meaning: the test scripts
/// which texts it claims and what each claim finds, so that the core's policy is tested without any tracker's reference
/// forms. Unscripted texts are not claimed; an unscripted claim finds nothing. It records every claim it is asked for,
/// with the origin, and every lookup, and it can be told to fail. By default it is the Azure DevOps organisation of the
/// orders repository; a test of several trackers gives each its own id and repository.
/// </summary>
/// <remarks>
/// It also answers the states of a work item's type and the poll's read of the watched items, as scripted: a work item with no states scripted answers "could not ask"; an item with no answer
/// scripted has reached nothing since its watermark, which it keeps.
/// </remarks>
/// <param name="id">The tracker id, <see cref="TrackerId"/> by default.</param>
/// <param name="trackedRemote">The remote of the one repository the fake tracks, <see cref="OrdersRemote"/> by default.</param>
public sealed class FakeWorkTracker(string id = FakeWorkTracker.TrackerId, string trackedRemote = FakeWorkTracker.OrdersRemote) : IWorkTracker
{
    /// <summary>The tracker id of the fake, the one <see cref="Resolved"/> gives its references.</summary>
    public const string TrackerId = "ado:example";

    /// <summary>The remote of the repository the fake tracks.</summary>
    public const string OrdersRemote = "https://dev.azure.com/example/Platform/_git/orders";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, WorkClaim> _claims = new(StringComparer.Ordinal);
    private readonly Dictionary<WorkClaim, ResolvedReference[]> _found = [];
    private readonly Dictionary<WorkClaim, string> _failing = [];
    private readonly List<(string Text, GitOrigin? Origin)> _asked = [];
    private readonly List<string> _lookups = [];
    private readonly Dictionary<string, WorkItemTypeState[]> _states = new(StringComparer.Ordinal);
    private readonly List<string> _statesAsked = [];
    private readonly Dictionary<string, WatchedItemState> _answers = new(StringComparer.Ordinal);
    private readonly List<IReadOnlyList<WatchedItem>> _reads = [];
    private TaskCompletionSource? _lookupGate;
    private TaskCompletionSource? _lookupStarted;

    public string Id => id;

    /// <summary>The tracker in plain words; its id unless a test sets it.</summary>
    public string DisplayName
    {
        get => field ?? Id;
        init;
    }

    /// <summary>
    /// The web page of a PR or work item the fake resolved: by default
    /// <c>https://work.example/&lt;display form&gt;</c>, escaped; a test gives another function to see a tracker with no page or
    /// one that is not <c>https</c>.
    /// </summary>
    public Func<ResolvedReference, string?> WebUrls { get; init; } = reference => "https://work.example/" + Uri.EscapeDataString(reference.Display);

    /// <summary>When set, every read of the watched items answers "could not ask" with this failure, and reads nothing.</summary>
    public SourceFailure? ReadFailing { get; set; }

    /// <summary>
    /// When set, every read of the watched items throws this, as an adapter does on an error it did not foresee; it wins over <see cref="ReadFailing"/>.
    /// </summary>
    public Exception? ReadThrows { get; set; }

    /// <summary>
    /// The provider calls every answer carries, a lookup's, a type's states' and a watched read's, failed or not; none by default, as Azure DevOps and GitHub cost none.
    /// </summary>
    public IReadOnlyList<ProviderCall> CallsPerAnswer { get; set; } = [];

    /// <summary>The locators of every work item whose type's states were asked, in order.</summary>
    public IReadOnlyList<string> StatesAsked
    {
        get
        {
            lock (_lock)
            {
                return [.. _statesAsked];
            }
        }
    }

    /// <summary>Every read of the watched items, in order, each with the items the core handed it.</summary>
    public IReadOnlyList<IReadOnlyList<WatchedItem>> Reads
    {
        get
        {
            lock (_lock)
            {
                return [.. _reads];
            }
        }
    }

    /// <summary>The remote of the repository the fake tracks.</summary>
    public string TrackedRemote => trackedRemote;

    /// <summary>When set, every lookup answers "could not ask" with this detail.</summary>
    public string? Failing { get; set; }

    /// <summary>Every claim the core asked for, in order: the text and the origin it was written at.</summary>
    public IReadOnlyList<(string Text, GitOrigin? Origin)> ClaimsAsked
    {
        get
        {
            lock (_lock)
            {
                return [.. _asked];
            }
        }
    }

    /// <summary>Every lookup made, in order, by the key of its claim.</summary>
    public IReadOnlyList<string> Lookups
    {
        get
        {
            lock (_lock)
            {
                return [.. _lookups];
            }
        }
    }

    /// <summary>The tracker claims <paramref name="text"/>, at any origin, as the claim keyed <paramref name="claim"/>.</summary>
    public FakeWorkTracker Claims(string text, string claim)
    {
        lock (_lock)
        {
            _claims[text] = new WorkClaim(claim);
        }

        return this;
    }

    /// <summary>The lookup of the claim keyed <paramref name="claim"/> finds <paramref name="found"/>: none, one or several.</summary>
    public FakeWorkTracker Finds(string claim, params ResolvedReference[] found)
    {
        lock (_lock)
        {
            _found[new WorkClaim(claim)] = found;
        }

        return this;
    }

    /// <summary>The lookup of the claim keyed <paramref name="claim"/> answers "could not ask".</summary>
    public FakeWorkTracker FailsOn(string claim)
    {
        lock (_lock)
        {
            _failing[new WorkClaim(claim)] = "Unreachable: the fake was told to fail on " + claim;
        }

        return this;
    }

    /// <summary>The type of the work item at <paramref name="reference"/> has <paramref name="states"/>, in this order.</summary>
    public FakeWorkTracker HasStates(ResolvedReference reference, params WorkItemTypeState[] states)
    {
        ArgumentNullException.ThrowIfNull(reference);
        lock (_lock)
        {
            _states[reference.Locator] = states;
        }

        return this;
    }

    /// <summary>
    /// From now on every read of the watched items finds <paramref name="state"/> for the item at
    /// <paramref name="reference"/>, until the test scripts another.
    /// </summary>
    public FakeWorkTracker Answers(ResolvedReference reference, WatchedItemState state)
    {
        ArgumentNullException.ThrowIfNull(reference);
        lock (_lock)
        {
            _answers[reference.Locator] = state;
        }

        return this;
    }

    /// <summary>From now on every read finds the PR at <paramref name="reference"/> completed.</summary>
    public FakeWorkTracker Completes(ResolvedReference reference) => Answers(reference, new WatchedItemState(true, [], null, null));

    /// <summary>From now on every read finds the item at <paramref name="reference"/> in the way of its steps, for <paramref name="reason"/>.</summary>
    public FakeWorkTracker Blocks(ResolvedReference reference, string reason) => Answers(reference, new WatchedItemState(false, [], reason, null));

    /// <summary>
    /// From now on every lookup waits until the release is called. The task returned completes when the first lookup held
    /// starts, so that a test can act while a command waits on the tracker.
    /// </summary>
    public (Task Started, Action Release) HoldLookups()
    {
        lock (_lock)
        {
            _lookupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = _lookupGate;
            return (_lookupStarted.Task, () => gate.TrySetResult());
        }
    }

    public Task<StatesLookup> StatesAsync(ResolvedReference workItem, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        lock (_lock)
        {
            _statesAsked.Add(workItem.Locator);
            return Task.FromResult((_states.TryGetValue(workItem.Locator, out var states)
                ? StatesLookup.Of(states)
                : StatesLookup.CouldNotAsk("Unreachable: the fake has no states for " + workItem.Display)) with { Calls = CallsPerAnswer });
        }
    }

    public Task<WatchedRead> ReadWatchedAsync(IReadOnlyList<WatchedItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        lock (_lock)
        {
            _reads.Add([.. items]);
            if (ReadThrows is { } error)
            {
                throw error;
            }

            if (ReadFailing is { } failure)
            {
                return Task.FromResult(new WatchedRead([], failure) { Calls = CallsPerAnswer });
            }

            return Task.FromResult(new WatchedRead(
                [.. items.Select(i => _answers.TryGetValue(i.Locator, out var answer)
                    ? answer with { Watermark = answer.Watermark ?? i.Watermark }
                    : new WatchedItemState(false, [], null, i.Watermark))],
                null) { Calls = CallsPerAnswer });
        }
    }

    /// <summary>Whether the tracker's lookups cost a Claude Code run; false by default, as Azure DevOps' and GitHub's.</summary>
    public bool LookupsCostARun { get; set; }

    public bool Tracks(string remoteUrl) => string.Equals(remoteUrl, trackedRemote, StringComparison.OrdinalIgnoreCase);

    public string? WebUrl(ResolvedReference reference) => WebUrls(reference);

    public WorkClaim? Claim(string text, GitOrigin? origin)
    {
        lock (_lock)
        {
            _asked.Add((text, origin));
            return _claims.GetValueOrDefault(text);
        }
    }

    public async Task<WorkLookup> LookUpAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        Task? held;
        lock (_lock)
        {
            _lookups.Add(claim.Key);
            held = _lookupGate?.Task;
            _lookupStarted?.TrySetResult();
        }

        if (held is not null)
        {
            await held.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_lock)
        {
            if ((Failing ?? _failing.GetValueOrDefault(claim)) is { } detail)
            {
                return WorkLookup.CouldNotAsk(detail) with { Calls = CallsPerAnswer };
            }

            return WorkLookup.Of(_found.GetValueOrDefault(claim) ?? []) with { Calls = CallsPerAnswer };
        }
    }
}

/// <summary>The states of work item types as Azure DevOps's process templates group them.</summary>
public static class TypeStates
{
    /// <summary>The states of a bug in the Agile process: one per category, Closed the only one of Completed.</summary>
    public static readonly WorkItemTypeState[] Bug =
    [
        new("New", "Proposed"),
        new("Active", "InProgress"),
        new("Resolved", "Resolved"),
        new("Closed", "Completed"),
        new("Removed", "Removed"),
    ];
}

/// <summary>
/// Builders for references resolved on Azure DevOps, in the shape its tracker gives them, so that a test states only the id and title.
/// </summary>
public static class Resolved
{
    /// <summary>A reference to a PR, by default of the orders repository, its text written as <c>PR &lt;id&gt;</c>.</summary>
    public static StepReference Pr(int id, string title, string text = "", string project = "Platform", string repository = "orders")
    {
        var display = "PR " + id.ToString(CultureInfo.InvariantCulture);
        return new(
            text.Length > 0 ? text : display,
            new ResolvedReference(FakeWorkTracker.TrackerId, ReferenceKind.PullRequest, PrLocator(project, repository, id), display, title));
    }

    /// <summary>A reference to a work item, by default of the Platform project, its text written as <c>work item &lt;id&gt;</c>.</summary>
    public static StepReference WorkItem(int id, string title, string text = "", string project = "Platform")
    {
        var display = "work item " + id.ToString(CultureInfo.InvariantCulture);
        return new(
            text.Length > 0 ? text : display,
            new ResolvedReference(FakeWorkTracker.TrackerId, ReferenceKind.WorkItem, WorkItemLocator(project, id), display, title));
    }

    /// <summary>
    /// The locator Azure DevOps gives a PR: compact JSON, keys in this order, names written as they are (a test passes
    /// names with no character JSON must escape).
    /// </summary>
    public static string PrLocator(string project, string repository, int id) =>
        string.Create(CultureInfo.InvariantCulture, $$"""{"project":"{{project}}","repository":"{{repository}}","id":{{id}}}""");

    /// <summary>The locator Azure DevOps gives a work item: compact JSON, keys in this order.</summary>
    public static string WorkItemLocator(string project, int id) =>
        string.Create(CultureInfo.InvariantCulture, $$"""{"project":"{{project}}","id":{{id}}}""");
}
