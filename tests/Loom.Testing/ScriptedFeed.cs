using Loom.Core;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Testing;

/// <summary>
/// A source feed that answers each read, poll or baseline, with the next answer the test queued, and nothing new once
/// the queue is empty: what a baseline returns is the feed's business, and the core commits it as a poll's answer. It
/// records the watermarks each read was handed (none for a baseline), the references of open plans each read was handed,
/// and which reads were baselines, which is how a test sees what the core committed and asked. Its name in plain words is
/// <paramref name="displayName"/>, or its name when none is given.
/// </summary>
public sealed class ScriptedFeed(string name = "scripted-feed", string? displayName = null) : ISourceFeed
{
    private readonly Queue<Func<CancellationToken, FeedPoll>> _answers = new();
    private readonly List<IReadOnlyDictionary<SourceKey, Watermark>> _polls = [];
    private readonly List<int> _baselines = [];
    private readonly List<DateTimeOffset> _pollStarts = [];
    private readonly List<IReadOnlyList<ResolvedReference>> _references = [];
    private readonly Lock _lock = new();

    public SourceKey Name { get; } = new(name);

    public string DisplayName { get; } = displayName ?? name;

    /// <summary>The web page of each source the feed reports; by default none has one.</summary>
    public Func<SourceKey, string?> WebUrls { get; init; } = _ => null;

    public string? WebUrl(SourceKey source) => WebUrls(source);

    /// <summary>The folder of each source the feed reports; by default none has one.</summary>
    public Func<SourceKey, string?> Folders { get; init; } = _ => null;

    public string? Folder(SourceKey source, string context) => Folders(source);

    /// <summary>The record of the source whose means the feed shares; by default none.</summary>
    public SourceKey? MeansRecord { get; init; }

    /// <summary>The watermarks handed to each read, in order; a baseline is handed none.</summary>
    public IReadOnlyList<IReadOnlyDictionary<SourceKey, Watermark>> Polls
    {
        get
        {
            lock (_lock)
            {
                return [.. _polls];
            }
        }
    }

    /// <summary>The references of open plans handed to each read, poll or baseline, in the order of <see cref="Polls"/>.</summary>
    public IReadOnlyList<IReadOnlyList<ResolvedReference>> References
    {
        get
        {
            lock (_lock)
            {
                return [.. _references];
            }
        }
    }

    /// <summary>The indexes in <see cref="Polls"/> of the reads that were baselines.</summary>
    public IReadOnlyList<int> Baselines
    {
        get
        {
            lock (_lock)
            {
                return [.. _baselines];
            }
        }
    }

    /// <summary>When the core said each poll started, in order; a baseline is told none.</summary>
    public IReadOnlyList<DateTimeOffset> PollStarts
    {
        get
        {
            lock (_lock)
            {
                return [.. _pollStarts];
            }
        }
    }

    /// <summary>The next read answers with <paramref name="answer"/>.</summary>
    public ScriptedFeed Then(FeedPoll answer) => ThenRuns(_ => answer);

    /// <summary>
    /// The next read runs <paramref name="read"/> with the read's token and answers with what it returns: a read that throws,
    /// as a feed does on an error it did not foresee, or one that cancels the poll.
    /// </summary>
    public ScriptedFeed ThenRuns(Func<CancellationToken, FeedPoll> read)
    {
        lock (_lock)
        {
            _answers.Enqueue(read);
        }

        return this;
    }

    public Task<FeedPoll> PollAsync(
        DateTimeOffset pollStarted, IReadOnlyDictionary<SourceKey, Watermark> since,
        IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _pollStarts.Add(pollStarted);
        }

        return PollAsync(since, openPlanReferences, cancellationToken);
    }

    public Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _polls.Add(new Dictionary<SourceKey, Watermark>(since));
            _references.Add([.. openPlanReferences]);
            return Task.FromResult(_answers.TryDequeue(out var next) ? next(cancellationToken) : FeedPoll.Ok());
        }
    }

    public Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _baselines.Add(_polls.Count);
            _polls.Add(new Dictionary<SourceKey, Watermark>());
            _references.Add([.. openPlanReferences]);
            return Task.FromResult(_answers.TryDequeue(out var next) ? next(cancellationToken) : FeedPoll.Ok());
        }
    }
}
