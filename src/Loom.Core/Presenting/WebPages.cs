using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Core.Presenting;

/// <summary>
/// The web pages of what a card names: each PR or work item through the registration of the
/// tracker that resolved it, a source through the feeds. The core writes no URL and makes no call; what no registration
/// gives a page for stays text.
/// </summary>
internal sealed class WebPages(IReadOnlyList<ISourceFeed> feeds, IReadOnlyList<IWorkTracker> trackers)
{
    /// <summary>
    /// One link per PR or work item of <paramref name="step"/> loom resolved, in the order of its references, then those its
    /// triggers wait on, each once; one whose tracker is not registered, or writes no page for it, is left out.
    /// </summary>
    public IReadOnlyList<FlyoutLink> Of(Step step) =>
    [
        .. step.References.Select(r => r.Resolved)
            .Concat(step.Triggers.OfType<WatchedTrigger>().Select(t => t.Reference))
            .OfType<ResolvedReference>()
            .DistinctBy(r => (r.Tracker, r.Locator))
            .Select(r => trackers.FirstOrDefault(t => t.Id == r.Tracker)?.WebUrl(r) is { } url ? new FlyoutLink(r.Display, url) : null)
            .OfType<FlyoutLink>(),
    ];

    /// <summary>The page of <paramref name="source"/>, as the first feed that writes one gives it, or null.</summary>
    public string? Of(SourceKey source) => feeds.Select(f => f.WebUrl(source)).FirstOrDefault(url => url is not null);

    /// <summary>
    /// The folder of <paramref name="source"/> in the panel's folder view, as the first feed that places it
    /// names it, or null.
    /// </summary>
    public string? Folder(SourceKey source, string context) =>
        feeds.Select(f => f.Folder(source, context)).FirstOrDefault(folder => !string.IsNullOrWhiteSpace(folder));
}
