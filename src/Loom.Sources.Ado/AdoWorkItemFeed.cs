using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Sources.Ado;

/// <summary>
/// Azure DevOps work items as a source: the
/// description and the comments of every work item of the watched set, the work items assigned to the user or created by
/// the user in any project and any state, read with one WIQL query, plus those the open plans reference or wait on, which
/// the core hands every poll. Each work item is one source, <c>ado-wi:&lt;org&gt;/&lt;project&gt;/&lt;id&gt;</c>, whose
/// watermark is the revision seen, the hash of the description, the time of the latest comment read, and whether the
/// work item has left the set.
/// </summary>
/// <remarks>
/// Same organisation, PAT, client, headers, retries and failure kinds as <see cref="AdoPullRequestFeed"/>. Every request
/// is a <c>GET</c> but the WIQL query, a <c>POST</c> that only reads. A work item whose revision did not move costs no
/// comment read; one that leaves the set is read once more, then not again unless it comes back.
/// </remarks>
public sealed class AdoWorkItemFeed : ISourceFeed
{
    /// <summary>The prefix of every source key of this feed.</summary>
    public const string SourcePrefix = "ado-wi:";

    /// <summary>The size an excerpt is cut at, in estimated tokens, between comments (as for PRs and sessions).</summary>
    public const int ExcerptTokenBudget = AdoPullRequestFeed.ExcerptTokenBudget;

    /// <summary>The token estimate: characters of the rendered excerpt divided by this, as for PRs.</summary>
    public const int CharactersPerToken = AdoPullRequestFeed.CharactersPerToken;

    /// <summary>The most work items one read by id asks for: the service refuses 201.</summary>
    public const int MaxIdsPerRead = 200;

    private const int BudgetCharacters = ExcerptTokenBudget * CharactersPerToken;

    // The user's part in a work item read once more as it leaves the set: neither its assignee, its creator nor referenced.
    private const string NoLongerFollowed = "the user no longer follows it";

    private const string MarkdownHash = "markdown:";

    private static readonly JsonSerializerOptions WatermarkJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly AdoPullRequestOptions _options;
    private readonly Func<HttpClient> _http;
    private readonly TimeProvider _time;

    /// <param name="options">The organisation, the PAT and the user's zone, as the PR feed has them.</param>
    /// <param name="http">Gives the client of one poll: the host's named client, a test's fake handler.</param>
    /// <param name="time">The clock of the poll, and of the wait before a retry.</param>
    public AdoWorkItemFeed(AdoPullRequestOptions options, Func<HttpClient> http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _http = http;
        _time = time;
    }

    /// <summary>The feed's name, <c>ado-work-items</c>.</summary>
    public SourceKey Name { get; } = new("ado-work-items");

    /// <summary>The feed in plain words, "Azure DevOps work items".</summary>
    public string DisplayName => "Azure DevOps work items";

    /// <summary>
    /// The page of a work item this feed reports, from its key; null for a key it did not write.
    /// </summary>
    public string? WebUrl(SourceKey source) =>
        WorkItemOf(source) is { } item ? AdoPages.WorkItem(_options.Organization, item.Project, item.Id) : null;

    /// <summary>The folder of a work item this feed reports: its project; null for a key it did not write.</summary>
    public string? Folder(SourceKey source, string context) => WorkItemOf(source)?.Project;

    /// <summary>The source key of a work item, from the name ADO gives its project.</summary>
    public static SourceKey SourceOf(string organization, string project, int workItemId) =>
        new(SourcePrefix + organization + "/" + project + "/" + workItemId.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Every work item of the set read from its watermark, or from its start when it has none; then every one that left
    /// the set since the last poll, read once more and marked as left.
    /// </summary>
    /// <remarks>
    /// The set is the query's answer and the work items of this organisation among <paramref name="openPlanReferences"/>.
    /// A work item with a watermark that the read by id leaves out (deleted, moved out of reach, no longer readable) is
    /// treated as one that left the set: no excerpt, no failure, its watermark marked as left; if it comes back it is read
    /// from there.
    /// </remarks>
    public async Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(since);
        ArgumentNullException.ThrowIfNull(openPlanReferences);
        if (string.IsNullOrEmpty(_options.Pat))
        {
            return NotAvailable();
        }

        // The sources read before; one whose watermark loom did not write fails alone, and is not read.
        var answers = new List<SourcePoll>();
        var marks = new Dictionary<SourceKey, (WorkItemRef Item, Mark Mark)>();
        foreach (var (source, watermark) in since.OrderBy(s => s.Key.Value, StringComparer.Ordinal))
        {
            if (WorkItemOf(source) is not { } item)
            {
                continue;
            }

            if (Mark.Parse(watermark) is { } mark)
            {
                marks[source] = (item, mark);
            }
            else
            {
                answers.Add(SourcePoll.Failed(source, SourceFailureKind.FormatNotUnderstood, $"The read position of work item {item} is not one loom wrote: {watermark}."));
            }
        }

        var referenced = Referenced(openPlanReferences);
        using var client = _http();
        var api = new AdoApi(client, _options, _time);
        AdoIdentity user;
        IReadOnlyList<int> inSet;
        IReadOnlyDictionary<int, AdoWatchedWorkItem> read;
        try
        {
            user = await api.UserAsync(cancellationToken).ConfigureAwait(false);
            inSet = [.. (await api.WatchedWorkItemIdsAsync(cancellationToken).ConfigureAwait(false)).Concat(referenced.Keys).Distinct()];

            // The set, and every work item read before that has not left it, so that one leaving is read once more.
            read = await ReadByIdAsync(api, inSet.Concat(marks.Values.Where(m => !m.Mark.Left).Select(m => m.Item.Id)), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AdoReadException ex)
        {
            return FeedPoll.Failed(ex.Kind, ex.Message);
        }

        var readInSet = new HashSet<SourceKey>();
        foreach (var id in inSet)
        {
            // One the read left out has nothing to read now: with a watermark it is marked as left below, without one it is
            // read from its start once it can be read.
            if (!read.TryGetValue(id, out var item))
            {
                continue;
            }

            var source = SourceOf(item);
            if (!readInSet.Add(source) || (since.ContainsKey(source) && !marks.ContainsKey(source)))
            {
                continue;
            }

            var mark = marks.TryGetValue(source, out var known) ? known.Mark : null;
            var answer = await ReadAsync(api, user, item, source, mark, UsersPart(user, item, referenced.ContainsKey(id)), leaving: false, cancellationToken)
                .ConfigureAwait(false);
            if (answer is not null)
            {
                answers.Add(answer);
            }
        }

        // A work item read before that is no longer in the set (reassigned, no longer referenced) is read once more, because
        // follow-ups are often written when a work item is handed over, then marked as left. One the read left out, or found
        // under another project (moved, so under another key), is marked as left with no read. One left is not read again.
        foreach (var (source, (known, mark)) in marks)
        {
            if (readInSet.Contains(source) || mark.Left)
            {
                continue;
            }

            var answer = read.TryGetValue(known.Id, out var item) && AdoPeople.Same(item.Project, known.Project)
                ? await ReadAsync(api, user, item, source, mark, NoLongerFollowed, leaving: true, cancellationToken).ConfigureAwait(false)
                : SourcePoll.Ok(source, (mark with { Left = true }).ToWatermark());
            if (answer is not null)
            {
                answers.Add(answer);
            }
        }

        return FeedPoll.Ok([.. answers.Select(Named)]);
    }

    /// <summary>
    /// Every work item of the set at its current revision, description and latest change, with no excerpt: reading starts
    /// from the first poll. A work item a plan references that the read leaves out is
    /// placed at the baseline's time with its description unknown, so that only its comments written afterwards are read;
    /// only a failure to learn or read the set fails the whole baseline, and the core asks again.
    /// </summary>
    public async Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openPlanReferences);
        if (string.IsNullOrEmpty(_options.Pat))
        {
            return NotAvailable();
        }

        var now = _time.GetUtcNow();
        var referenced = Referenced(openPlanReferences);
        using var client = _http();
        var api = new AdoApi(client, _options, _time);
        IReadOnlyList<int> inSet;
        IReadOnlyDictionary<int, AdoWatchedWorkItem> read;
        try
        {
            await api.UserAsync(cancellationToken).ConfigureAwait(false);
            inSet = [.. (await api.WatchedWorkItemIdsAsync(cancellationToken).ConfigureAwait(false)).Concat(referenced.Keys).Distinct()];
            read = await ReadByIdAsync(api, inSet, cancellationToken).ConfigureAwait(false);
        }
        catch (AdoReadException ex)
        {
            return FeedPoll.Failed(ex.Kind, ex.Message);
        }

        var answers = new Dictionary<SourceKey, SourcePoll>();
        foreach (var id in inSet)
        {
            if (read.TryGetValue(id, out var item))
            {
                // The baseline reads no comment: the latest change stands for the latest comment, since a comment moves the
                // revision and the change time a few seconds after it is written.
                var source = SourceOf(item);
                answers.TryAdd(source, SourcePoll.Ok(source, new Mark(item.Rev, HashOf(item), item.Changed, Left: false).ToWatermark()));
            }
            else if (referenced.TryGetValue(id, out var project))
            {
                var source = SourceOf(_options.Organization, project, id);
                answers.TryAdd(source, SourcePoll.Ok(source, new Mark(null, null, now, Left: false).ToWatermark()));
            }

            // NOTE: a work item the query answers but the read leaves out has no project to name its source by; it is not
            // placed, and is read from its start once it can be read.
        }

        return FeedPoll.Ok([.. answers.Values.Select(Named)]);
    }

    // The user's part in a work item, for the context: what the item's fields say first, then a plan's reference.
    private static string UsersPart(AdoIdentity user, AdoWatchedWorkItem item, bool referenced) =>
        item.AssignedTo is { } assignee && AdoPeople.Same(assignee.Id, user.Id) ? "the user is the assignee"
        : AdoPeople.Same(item.CreatedBy.Id, user.Id) ? "the user is the creator"
        : referenced ? "a plan of the user references it"
        : NoLongerFollowed;

    private FeedPoll NotAvailable() => FeedPoll.Failed(
        SourceFailureKind.NotAvailable,
        $"No Azure DevOps PAT: set AdoPat in secrets.json to a token scoped to the organisation {_options.Organization} with Work Items (Read).");

    private SourceKey SourceOf(AdoWatchedWorkItem item) => SourceOf(_options.Organization, item.Project, item.Id);

    // The work items of this organisation among the references of open plans, by id, with the project the reference
    // names. A PR, another tracker's item and a locator loom cannot read are not this feed's.
    private Dictionary<int, string> Referenced(IReadOnlyCollection<ResolvedReference> references)
    {
        var tracker = AdoWorkTracker.IdOf(_options.Organization);
        var found = new Dictionary<int, string>();
        foreach (var reference in references)
        {
            if (reference.Kind == ReferenceKind.WorkItem
                && string.Equals(reference.Tracker, tracker, StringComparison.OrdinalIgnoreCase)
                && Locator(reference.Locator) is { } item)
            {
                found.TryAdd(item.Id, item.Project);
            }
        }

        return found;
    }

    // A work item's locator as the work tracker writes it: {"project": ..., "id": ...}.
    private static WorkItemRef? Locator(string locator)
    {
        try
        {
            using var json = JsonDocument.Parse(locator);
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.String
                && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var number)
                    ? new WorkItemRef(project.GetString()!, number)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Every read names its work item in plain words, failing or not: the key says which one it is.
    private SourcePoll Named(SourcePoll read) =>
        WorkItemOf(read.Source) is { } item ? read with { DisplayName = $"Azure DevOps work item {item.Id.ToString(CultureInfo.InvariantCulture)}" } : read;

    // The work item a source key of this organisation names, or null for a key the feed did not write.
    // NOTE: the key holds the name of the project, not its id. A work item moved to another project comes back under a new
    // key, read from its start; the old key is marked as left.
    private WorkItemRef? WorkItemOf(SourceKey source)
    {
        if (!source.Value.StartsWith(SourcePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = source.Value[SourcePrefix.Length..].Split('/');
        return parts.Length == 3
            && string.Equals(parts[0], _options.Organization, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? new WorkItemRef(parts[1], id)
                : null;
    }

    // The work items asked, by id, at most MaxIdsPerRead in one read; one the service leaves out is absent.
    private static async Task<IReadOnlyDictionary<int, AdoWatchedWorkItem>> ReadByIdAsync(
        AdoApi api, IEnumerable<int> ids, CancellationToken cancellationToken)
    {
        var read = new Dictionary<int, AdoWatchedWorkItem>();
        foreach (var batch in ids.Distinct().Chunk(MaxIdsPerRead))
        {
            foreach (var item in await api.WatchedWorkItemsAsync(batch, cancellationToken).ConfigureAwait(false))
            {
                read[item.Id] = item;
            }
        }

        return read;
    }

    // What one work item holds since its watermark, or since its start when it has none; null when nothing changed. A
    // revision that did not move costs no comment read; one that moved reads the comments, since only they tell whether
    // it was a comment, and a change of other fields then moves only the watermark.
    private async Task<SourcePoll?> ReadAsync(
        AdoApi api, AdoIdentity user, AdoWatchedWorkItem item, SourceKey source, Mark? mark, string part, bool leaving, CancellationToken cancellationToken)
    {
        if (mark is not null && mark.Rev == item.Rev)
        {
            // Nothing new: only a work item leaving the set, or back in it, has its watermark marked so.
            return mark.Left == leaving ? null : SourcePoll.Ok(source, (mark with { Left = leaving }).ToWatermark());
        }

        IReadOnlyList<AdoWorkItemComment> comments;
        try
        {
            comments = await api.WorkItemCommentsAsync(item.Project, item.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (AdoReadException ex) when (leaving && mark is not null && ex.Kind == SourceFailureKind.NotFound)
        {
            // Gone between the two reads: there is nothing left to read.
            return SourcePoll.Ok(source, (mark with { Left = true }).ToWatermark());
        }
        catch (AdoReadException ex)
        {
            return SourcePoll.Failed(source, ex.Kind, ex.Message);
        }

        // The comments come oldest first: the new ones are those written after the latest one read before.
        var fresh = comments.Where(c => mark?.LatestComment is not { } last || c.Created > last).ToList();
        var description = DescriptionOf(item);
        var hash = HashOf(item);
        var next = new Mark(item.Rev, hash, fresh.Count > 0 ? fresh[^1].Created : mark?.LatestComment, leaving);

        // From its start, the description is sent; after a baseline that could not read the work item its hash is
        // unknown, and the first read records it without sending it.
        var sendDescription = description.Length > 0
            && (mark is null || (mark.DescriptionHash is not null && !string.Equals(mark.DescriptionHash, hash, StringComparison.Ordinal)
                && !ReadAsHtmlBefore(item, mark.DescriptionHash)));
        if (!sendDescription && fresh.Count == 0)
        {
            return SourcePoll.Ok(source, next.ToWatermark());
        }

        var excerpts = Excerpts(user, item, part, sendDescription ? description : null, comments, fresh.Count);
        return SourcePoll.Ok(source, next.ToWatermark(), [.. excerpts]);
    }

    // The description first, then the new comments (the last freshCount of comments), cut between comments at about the
    // budget; a comment over the budget goes alone. The first new comment is led by the earlier comments that fit beside it
    // in its excerpt, as context: context never adds an excerpt. Each excerpt
    // carries the new comments in it that name the user in person and were written by others, and every
    // comment in it the user wrote, context included, for the copy check, as a PR thread sent whole
    // reports every comment of the user in it.
    private IEnumerable<SourceExcerpt> Excerpts(
        AdoIdentity user, AdoWatchedWorkItem item, string part, string? description, IReadOnlyList<AdoWorkItemComment> comments, int freshCount)
    {
        AdoIdentity[] known = item.AssignedTo is { } assignee ? [user, assignee, item.CreatedBy] : [user, item.CreatedBy];
        var people = AdoPeople.Directory(known.Concat(comments.Select(c => c.Author)));
        var earlier = comments.Count - freshCount;

        var cuts = new List<Cut>();
        var current = new Cut(description is null ? null : WorkItemTranscript.Description(AdoPeople.Named(description, people)));
        for (var i = earlier; i < comments.Count; i++)
        {
            var line = LineOf(comments[i], people, isNew: true);
            if (!current.IsEmpty && !current.Fits(line))
            {
                cuts.Add(current);
                current = new Cut(null);
            }

            current.Append(line);
        }

        cuts.Add(current);

        // The context: the comments before the first new one, latest first, as many as fit in the excerpt that holds it.
        if (freshCount > 0)
        {
            var first = cuts.First(c => c.Lines.Count > 0);
            for (var i = earlier - 1; i >= 0; i--)
            {
                var line = LineOf(comments[i], people, isNew: false);
                if (!first.Fits(line))
                {
                    break;
                }

                first.Prepend(line);
            }
        }

        var reference = AdoWorkTracker.Resolved(
            _options.Organization, new AdoWorkReference(ReferenceKind.WorkItem, item.Project, null, item.Id, item.Title));
        var context = string.Create(CultureInfo.InvariantCulture, $"Work item {item.Id} '{item.Title}' ({item.Type}, {item.State}) in {item.Project}, {part}");
        foreach (var cut in cuts)
        {
            // Dated by its latest comment, so that relative dates resolve; one holding only the description, by the poll.
            var at = cut.Lines.Count > 0 ? cut.Lines[^1].Comment.Created : _time.GetUtcNow();
            yield return new SourceExcerpt(
                SourceKind.WorkItem,
                TimeZoneInfo.ConvertTime(at, _options.UserZone),
                context,
                WorkItemTranscript.Join(cut.Description, cut.Lines.Select(l => l.Text)),
                Item: reference,
                UserComments: [.. cut.Lines.Where(l => AdoPeople.Same(l.Comment.Author.Id, user.Id)).Select(l => l.Plain)],
                Mentions:
                [
                    .. cut.Lines
                        .Where(l => l.IsNew && NamesUser(l.Comment, user))
                        .Select(l => new ReportedMention(
                            string.Create(CultureInfo.InvariantCulture, $"comment/{l.Comment.Id}"), l.Comment.Author.DisplayName, l.Comment.Created, l.Plain)),
                ]);
        }
    }

    // A comment names the user in person when the service lists the user's id among its mentions, compared ignoring case,
    // and the user did not write it: a group is listed by its own id, and the user's name as plain text is
    // not listed at all.
    private static bool NamesUser(AdoWorkItemComment comment, AdoIdentity user) =>
        user.Id.Length > 0 && !AdoPeople.Same(comment.Author.Id, user.Id) && comment.Mentioned.Any(id => AdoPeople.Same(id, user.Id));

    // A comment as the transcript writes it: HTML made plain, markdown as written with LF line ends, mentions of people the
    // work item knows written with their names.
    private Line LineOf(AdoWorkItemComment comment, Dictionary<string, string> people, bool isNew)
    {
        var plain = AdoPeople.Named(comment.IsHtml ? HtmlText.From(comment.Text) : comment.Text.Replace("\r\n", "\n", StringComparison.Ordinal), people);
        var local = TimeZoneInfo.ConvertTime(comment.Created, _options.UserZone);
        return new Line(comment, plain, WorkItemTranscript.Comment(new WorkItemTranscriptComment(local, comment.Author.DisplayName, plain)), isNew);
    }

    // The description as it is sent: HTML made plain, markdown as written with LF line ends.
    private static string DescriptionOf(AdoWatchedWorkItem item) =>
        item.DescriptionIsHtml ? HtmlText.From(item.Description) : item.Description.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\n').TrimEnd();

    // The hash of a description as it is sent, marked when it is markdown: an earlier version read markdown as HTML too, and its
    // hashes carry no mark.
    private static string HashOf(AdoWatchedWorkItem item) => (item.DescriptionIsHtml ? "" : MarkdownHash) + Hash(DescriptionOf(item));

    // Whether the hash is the one an earlier version kept of this same markdown description: the description is then the one
    // already sent, not a new one.
    private static bool ReadAsHtmlBefore(AdoWatchedWorkItem item, string hash) =>
        !item.DescriptionIsHtml && string.Equals(hash, Hash(HtmlText.From(item.Description)), StringComparison.Ordinal);

    private static string Hash(string description) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(description)));

    /// <summary>Where a work item is: the name ADO gives its project, and its id.</summary>
    private sealed record WorkItemRef(string Project, int Id)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Id} in {Project}");
    }

    /// <summary>A comment written for the transcript: its plain text, its whole line, and whether it is new in this read.</summary>
    private sealed record Line(AdoWorkItemComment Comment, string Plain, string Text, bool IsNew);

    /// <summary>One excerpt being cut: the description block, if it is sent in it, and the comment lines, oldest first.</summary>
    private sealed class Cut(string? description)
    {
        private int _length = description?.Length ?? 0;

        public string? Description { get; } = description;

        public List<Line> Lines { get; } = [];

        public bool IsEmpty => Description is null && Lines.Count == 0;

        // What one more line adds before its text: the blank line after the description, or the line end between comments.
        private int Separator => Lines.Count > 0 ? 1 : Description is not null ? WorkItemTranscript.BlockSeparator.Length : 0;

        // Whether one more line keeps the excerpt within the budget.
        public bool Fits(Line line) => _length + Separator + line.Text.Length <= BudgetCharacters;

        public void Append(Line line)
        {
            _length += Separator + line.Text.Length;
            Lines.Add(line);
        }

        public void Prepend(Line line)
        {
            _length += Separator + line.Text.Length;
            Lines.Insert(0, line);
        }
    }

    /// <summary>
    /// A work item's watermark: the revision seen (null when a baseline could not read it), the SHA-256 of its description
    /// as it is sent, marked when it is markdown (null when a baseline could not read it), when the latest comment read was written (the work item's
    /// latest change after a baseline, which reads no comment, or the baseline's time when it could not read it; null when
    /// none was read yet), and whether it left the set and had its last read.
    /// </summary>
    private sealed record Mark(int? Rev, string? DescriptionHash, DateTimeOffset? LatestComment, bool Left)
    {
        public static Mark? Parse(Watermark watermark)
        {
            try
            {
                return JsonSerializer.Deserialize<Mark>(watermark.Value, WatermarkJson);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public Watermark ToWatermark() => new(JsonSerializer.Serialize(this, WatermarkJson));
    }
}
