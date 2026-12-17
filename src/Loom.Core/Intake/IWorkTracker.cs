using Loom.Core.Extraction;
using Loom.Core.Plans;

namespace Loom.Core.Intake;

/// <summary>
/// The read side of one work tracker: what
/// the core asks a tracker to resolve a step's references, and, to read the PRs
/// and work items confirmed plans wait on. The tracker owns its reference forms and
/// says, without a call, what it would look up for a text; binding a reference to what a lookup finds, and a trigger to
/// what a read finds, is the core's.
/// </summary>
public interface IWorkTracker
{
    /// <summary>
    /// The tracker id, <c>{kind}:{name}</c>, one per configured credential: <c>ado:{organisation}</c> with the
    /// organisation as configured. Every reference this tracker resolves carries it.
    /// </summary>
    string Id { get; }

    /// <summary>
    /// The tracker in plain words, as a notice about it names it ("Azure DevOps (example)"); the
    /// technical <see cref="Id"/> stays behind the notice's "Details".
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    /// True when each lookup of this tracker costs a Claude Code run (Linear on the connector route), false when it is an
    /// HTTP request (Azure DevOps, GitHub, Linear on the key route). The capture's preview, computed while the user types,
    /// asks no tracker whose lookups cost a run: a reference such a tracker claims stays as written there and is resolved
    /// when the line is saved. No call is made.
    /// </summary>
    bool LookupsCostARun { get; }

    /// <summary>
    /// True when <paramref name="remoteUrl"/> is a repository of this tracker. No call is made.
    /// </summary>
    bool Tracks(string remoteUrl);

    /// <summary>
    /// The web page of a PR or work item this tracker resolved: a pure function of the
    /// stored resolution, so no call is made; null when the tracker has no page for it.
    /// </summary>
    string? WebUrl(ResolvedReference reference);

    /// <summary>
    /// What this tracker would look up for a reference <paramref name="text"/> written at <paramref name="origin"/>, or
    /// null when the text is not one of its forms there. Pure: no call is made. A null origin is text with no repository
    /// (pasted text, a PR thread).
    /// </summary>
    WorkClaim? Claim(string text, GitOrigin? origin);

    /// <summary>
    /// The PRs or work items a claim of this tracker names: one, none ("not found"), several, or why the tracker could
    /// not be asked.
    /// </summary>
    Task<WorkLookup> LookUpAsync(WorkClaim claim, CancellationToken cancellationToken);

    /// <summary>
    /// The states of the type of a work item this tracker resolved, each with its category, in the type's order, or why the tracker could not be asked. The core preselects a state from them for a watched trigger.
    /// </summary>
    Task<StatesLookup> StatesAsync(ResolvedReference workItem, CancellationToken cancellationToken);

    /// <summary>
    /// The one read of a poll for the watched items of this tracker: for each item, in the order
    /// given, what it reached since its watermark and the new watermark; or why the tracker could not be asked, in which
    /// case nothing was read.
    /// </summary>
    Task<WatchedRead> ReadWatchedAsync(IReadOnlyList<WatchedItem> items, CancellationToken cancellationToken);
}

/// <summary>One state of a work item's type, as the tracker names it, with the category it groups it under.</summary>
/// <param name="Name">The state's name, e.g. <c>Resolved</c>.</param>
/// <param name="Category">
/// Its category; on Azure DevOps one of <c>Proposed</c>, <c>InProgress</c>, <c>Resolved</c>, <c>Completed</c>,
/// <c>Removed</c>. The core preselects the first state of the <c>Completed</c> category.
/// </param>
public sealed record WorkItemTypeState(string Name, string Category);

/// <summary>The answer of <see cref="IWorkTracker.StatesAsync"/>: the type's states, or why the tracker could not be asked.</summary>
/// <param name="States">The states, in the type's order; empty when the lookup failed.</param>
/// <param name="Failure">Why the tracker could not be asked, or null when it answered.</param>
public sealed record StatesLookup(IReadOnlyList<WorkItemTypeState> States, string? Failure)
{
    public static StatesLookup Of(params WorkItemTypeState[] states) => new(states, null);

    public static StatesLookup CouldNotAsk(string detail) => new([], detail);

    /// <summary>
    /// The provider calls this answer cost: one per Claude Code run of a tracker read
    /// through a connector, whatever its outcome; empty for a tracker that asks over HTTP (Azure DevOps, GitHub, Linear with a
    /// key). The core records them under <see cref="LlmOperation.ReadLinear"/>.
    /// </summary>
    public IReadOnlyList<ProviderCall> Calls { get; init; } = [];
}

/// <summary>One PR or work item a confirmed plan waits on, as the core hands it to its tracker's read.</summary>
/// <param name="Kind">PR or work item.</param>
/// <param name="Locator">The tracker's own address of it (<see cref="ResolvedReference.Locator"/>).</param>
/// <param name="Watermark">Where the last read stopped, or null for the first read.</param>
/// <param name="Since">
/// When the source the plan came from was written: the first read takes what happened after it, so that an event between
/// the source and the confirmation still counts.
/// </param>
public sealed record WatchedItem(ReferenceKind Kind, string Locator, Watermark? Watermark, DateTimeOffset Since);

/// <summary>What one read found of one watched item.</summary>
/// <param name="Completed">For a PR: true when it is completed (on GitHub, merged). Always false for a work item.</param>
/// <param name="Reached">
/// For a work item: the states it reached after the watermark, oldest first; on the first read, those reached after
/// <see cref="WatchedItem.Since"/>, with the current state included as the tracker reads it. Empty for a PR.
/// </param>
/// <param name="Blocked">
/// Why a step waiting on it cannot become due: the PR abandoned or closed without merging, the item not found. Null when
/// nothing is in the way.
/// </param>
/// <param name="Watermark">Where the next read starts; null when the tracker needs none.</param>
public sealed record WatchedItemState(bool Completed, IReadOnlyList<string> Reached, string? Blocked, Watermark? Watermark);

/// <summary>The answer of <see cref="IWorkTracker.ReadWatchedAsync"/>.</summary>
/// <param name="Items">One state per item asked, in the same order; empty when the read failed.</param>
/// <param name="Failure">Why the tracker could not be asked, or null when it answered. A not found item is no failure.</param>
public sealed record WatchedRead(IReadOnlyList<WatchedItemState> Items, SourceFailure? Failure)
{
    public static WatchedRead Of(params WatchedItemState[] items) => new(items, null);

    public static WatchedRead CouldNotAsk(SourceFailureKind kind, string detail) => new([], new SourceFailure(kind, detail));

    /// <summary>
    /// The provider calls this answer cost: one per Claude Code run of a tracker read
    /// through a connector, whatever its outcome; empty for a tracker that asks over HTTP (Azure DevOps, GitHub, Linear with a
    /// key). The core records them under <see cref="LlmOperation.ReadLinear"/>.
    /// </summary>
    public IReadOnlyList<ProviderCall> Calls { get; init; } = [];
}

/// <summary>
/// What a tracker would look up for a reference text. Opaque to the core: only the
/// tracker that made it reads its key. Equal claims are looked up once per analysis.
/// </summary>
/// <param name="Key">The tracker's own description of the lookup.</param>
public sealed record WorkClaim(string Key);

/// <summary>
/// The answer of one lookup: what was found, none when nothing matched, or why the tracker could not be asked.
/// </summary>
/// <param name="Found">What matched; empty when nothing did or when the lookup failed.</param>
/// <param name="Failure">Why the tracker could not be asked, or null when it answered.</param>
public sealed record WorkLookup(IReadOnlyList<ResolvedReference> Found, string? Failure)
{
    public static WorkLookup Of(params ResolvedReference[] found) => new(found, null);

    public static WorkLookup CouldNotAsk(string detail) => new([], detail);

    /// <summary>
    /// The provider calls this answer cost: one per Claude Code run of a tracker read
    /// through a connector, whatever its outcome; empty for a tracker that asks over HTTP (Azure DevOps, GitHub, Linear with a
    /// key). The core records them under <see cref="LlmOperation.ReadLinear"/>.
    /// </summary>
    public IReadOnlyList<ProviderCall> Calls { get; init; } = [];
}
