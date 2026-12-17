using Loom.Core.Extraction;

namespace Loom.Core.Intake;

/// <summary>
/// A work tracker whose claims depend on the team keys it reads from the tracker itself. <see cref="IWorkTracker.Claim"/>
/// makes no call, so the core reads the keys for it at the first poll after start and then at the first poll from each start of
/// day, keeps the last read in the store, and hands the kept keys to the tracker when it opens, before any claim, so that a
/// restart claims at once. Before the first read ever the tracker is handed none and claims no bare key. A failed read keeps the
/// last keys, counts as a failure of the tracker (its record is keyed by <see cref="Id"/>) and is tried again at the next poll.
/// </summary>
/// <remarks>Implemented beside <see cref="IWorkTracker"/> by the same object; Azure DevOps and GitHub have no team keys.</remarks>
public interface ITeamKeys
{
    /// <summary>The tracker id of the work tracker the keys are for, <c>linear:{workspace}</c>.</summary>
    string Id { get; }

    /// <summary>The workspace's team keys as the tracker gives them now, or why it could not be asked, with the calls it cost.</summary>
    Task<TeamKeysRead> ReadTeamKeysAsync(CancellationToken cancellationToken);

    /// <summary>The keys the tracker claims from now on, in place of any it held. Pure: no call is made.</summary>
    void UseTeamKeys(IReadOnlyList<string> keys);
}

/// <summary>The answer of <see cref="ITeamKeys.ReadTeamKeysAsync"/>.</summary>
/// <param name="Keys">The team keys, as the tracker writes them; empty when the read failed.</param>
/// <param name="Failure">Why the tracker could not be asked, or null when it answered.</param>
/// <param name="Calls">The provider calls the read cost; empty for a read over HTTP.</param>
public sealed record TeamKeysRead(IReadOnlyList<string> Keys, SourceFailure? Failure, IReadOnlyList<ProviderCall> Calls)
{
    public static TeamKeysRead Of(params string[] keys) => new(keys, null, []);

    public static TeamKeysRead CouldNotAsk(SourceFailureKind kind, string detail) => new([], new SourceFailure(kind, detail), []);
}

/// <summary>The last team keys read of one tracker, as the store keeps them.</summary>
/// <param name="Tracker">The tracker id, <c>linear:{workspace}</c>.</param>
/// <param name="Keys">The keys read, in the order the tracker gave them.</param>
/// <param name="ReadAt">When the read was committed.</param>
public sealed record TrackerTeamKeys(string Tracker, IReadOnlyList<string> Keys, DateTimeOffset ReadAt);
