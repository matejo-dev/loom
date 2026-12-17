using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Testing;

/// <summary>
/// A Linear tracker at the level of its meaning: a <see cref="FakeWorkTracker"/>
/// that tracks no repository and claims a scripted text only once the team keys handed to it hold the text's key (the part
/// before its first <c>-</c>), with the team keys read the test scripts. It records every read of its keys and every list of
/// keys the core hands it, so that a test sees when the core reads them, keeps them and hands them back after a restart.
/// </summary>
/// <param name="id">The tracker id, <see cref="TrackerId"/> by default.</param>
public sealed class FakeLinearTracker(string id = FakeLinearTracker.TrackerId) : IWorkTracker, ITeamKeys
{
    /// <summary>The tracker id of the fake, <c>linear:{workspace}</c>.</summary>
    public const string TrackerId = "linear:example";

    private readonly Lock _lock = new();
    private readonly List<IReadOnlyList<string>> _handed = [];
    private IReadOnlyList<string> _keys = [];
    private TeamKeysRead _answer = TeamKeysRead.Of();
    private Exception? _keysError;
    private int _reads;

    /// <summary>The tracker's lookups, states and watched reads, scripted as any fake tracker's; it tracks no repository.</summary>
    public FakeWorkTracker Tracker { get; } = new(id, trackedRemote: "");

    public string Id => Tracker.Id;

    /// <summary>The tracker in plain words.</summary>
    public string DisplayName => "Linear (example)";

    /// <summary>How many times the core read the team keys.</summary>
    public int KeyReads
    {
        get
        {
            lock (_lock)
            {
                return _reads;
            }
        }
    }

    /// <summary>Every list of keys the core handed the tracker, in order.</summary>
    public IReadOnlyList<IReadOnlyList<string>> KeysHanded
    {
        get
        {
            lock (_lock)
            {
                return [.. _handed];
            }
        }
    }

    /// <summary>From now on every read of the team keys answers <paramref name="keys"/>, with the tracker's calls per answer.</summary>
    public FakeLinearTracker HasTeamKeys(params string[] keys)
    {
        lock (_lock)
        {
            _answer = TeamKeysRead.Of(keys);
        }

        return this;
    }

    /// <summary>From now on every read of the team keys answers "could not ask", with the tracker's calls per answer.</summary>
    public FakeLinearTracker KeysReadFails(SourceFailureKind kind, string detail)
    {
        lock (_lock)
        {
            _answer = TeamKeysRead.CouldNotAsk(kind, detail);
        }

        return this;
    }

    /// <summary>
    /// From now on every read of the team keys throws <paramref name="error"/>, as an adapter does on an error it did not
    /// foresee.
    /// </summary>
    public FakeLinearTracker KeysReadThrows(Exception error)
    {
        lock (_lock)
        {
            _keysError = error;
        }

        return this;
    }

    public Task<TeamKeysRead> ReadTeamKeysAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _reads++;
            if (_keysError is { } error)
            {
                throw error;
            }

            return Task.FromResult(_answer with { Calls = Tracker.CallsPerAnswer });
        }
    }

    public void UseTeamKeys(IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_lock)
        {
            _keys = [.. keys];
            _handed.Add(_keys);
        }
    }

    public WorkClaim? Claim(string text, GitOrigin? origin)
    {
        ArgumentNullException.ThrowIfNull(text);
        IReadOnlyList<string> keys;
        lock (_lock)
        {
            keys = _keys;
        }

        return keys.Any(k => text.StartsWith(k + "-", StringComparison.Ordinal)) ? Tracker.Claim(text, origin) : null;
    }

    /// <summary>Whether the tracker's lookups cost a run, as on the connector route; true by default.</summary>
    public bool LookupsCostARun { get; set; } = true;

    public bool Tracks(string remoteUrl) => false;

    public string? WebUrl(ResolvedReference reference) => Tracker.WebUrl(reference);

    public Task<WorkLookup> LookUpAsync(WorkClaim claim, CancellationToken cancellationToken) => Tracker.LookUpAsync(claim, cancellationToken);

    public Task<StatesLookup> StatesAsync(ResolvedReference workItem, CancellationToken cancellationToken) =>
        Tracker.StatesAsync(workItem, cancellationToken);

    public Task<WatchedRead> ReadWatchedAsync(IReadOnlyList<WatchedItem> items, CancellationToken cancellationToken) =>
        Tracker.ReadWatchedAsync(items, cancellationToken);

    /// <summary>A reference to a Linear issue, in the shape the Linear tracker gives it: locator <c>{"uuid":…}</c>, display its identifier.</summary>
    public static StepReference Issue(string identifier, string uuid, string title, string text = "") =>
        new(text.Length > 0 ? text : identifier, new ResolvedReference(TrackerId, ReferenceKind.WorkItem, $$"""{"uuid":"{{uuid}}"}""", identifier, title));
}

/// <summary>The states of a Linear team as the Linear tracker gives them, with their categories.</summary>
public static class LinearStates
{
    /// <summary>A team's default workflow: one state per type, Done the only one of Completed.</summary>
    public static readonly WorkItemTypeState[] Default =
    [
        new("Backlog", "Proposed"),
        new("Todo", "Proposed"),
        new("In Progress", "InProgress"),
        new("In Review", "InProgress"),
        new("Done", "Completed"),
        new("Canceled", "Removed"),
        new("Duplicate", "Removed"),
    ];
}
