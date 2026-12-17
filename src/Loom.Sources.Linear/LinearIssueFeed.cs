using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Sources.Linear;

/// <summary>
/// The watched Linear issues as a source, for one workspace: the
/// description and the comments of every issue not done that is assigned to the user or was created by the user, plus every
/// issue of the workspace an open plan references, in any state. It mirrors the Azure DevOps work item feed and the
/// GitHub issue feed: each issue is one source, <c>linear-issue:{workspace}/{uuid}</c>, of kind <c>work_item</c>.
/// Built by <see cref="LinearWorkTracker.CreateIssueFeed"/>, on the tracker's route.
/// </summary>
public sealed class LinearIssueFeed : ISourceFeed
{
    // The same estimate and cut as the issue feed: 8,000 tokens at four characters per token.
    private const int BudgetCharacters = 8000 * 4;
    private const string ContextPrefix = "Issue ";
    private static readonly JsonSerializerOptions WatermarkJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _workspace;
    private readonly string _sourcePrefix;
    private readonly string _workspaceUrl;
    private readonly ILinearAsker _asker;
    private readonly LinearWorkTracker _tracker;
    private readonly TimeZoneInfo _userZone;
    private readonly TimeProvider _time;

    internal LinearIssueFeed(string workspace, ILinearAsker asker, LinearWorkTracker tracker, TimeZoneInfo userZone, TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentNullException.ThrowIfNull(asker);
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(userZone);
        ArgumentNullException.ThrowIfNull(time);
        _workspace = workspace;
        _sourcePrefix = $"linear-issue:{workspace}/";
        _workspaceUrl = $"https://linear.app/{Uri.EscapeDataString(workspace)}";
        _asker = asker;
        _tracker = tracker;
        _userZone = userZone;
        _time = time;
        Name = new SourceKey($"linear-issues:{workspace}");
    }

    public SourceKey Name { get; }

    public string DisplayName => $"Linear issues of {_workspace}";

    // The tracker's key or connector: their absence is the tracker's cause, one notice for both.
    public SourceKey? MeansRecord => new(_tracker.Id);

    public string? WebUrl(SourceKey source) => UuidOf(source) is { } uuid ? $"{_workspaceUrl}/issue/{uuid}" : null;

    public string? Folder(SourceKey source, string context)
    {
        if (UuidOf(source) is null || !context.StartsWith(ContextPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var end = context.IndexOf(' ', ContextPrefix.Length);
        if (end < 0)
        {
            return null;
        }

        var identifier = context.AsSpan(ContextPrefix.Length, end - ContextPrefix.Length);
        var dash = identifier.LastIndexOf('-');
        return dash > 0 && dash < identifier.Length - 1 && identifier[(dash + 1)..].IndexOfAnyExceptInRange('0', '9') < 0
            && !identifier[..dash].Contains('/')
            ? $"{_workspace}/{identifier[..dash]}"
            : null;
    }

    public async Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        var referenced = Referenced(openPlanReferences);
        var answer = await _asker.FeedSetAsync(null, [.. referenced.Order(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
        if (answer.Failure is { } failure)
        {
            return new([], failure) { Calls = answer.Calls };
        }

        var set = answer.Value!;
        var sources = Rows(set).Values.OfType<LinearIssueRow>().Select(row => Placed(row,
            new Mark(row.UpdatedAt, Hash(Text(row.Description)), row.UpdatedAt, !InSet(row, set.Me, referenced.Contains(row.Uuid)))));
        return new([.. sources], null) { Calls = answer.Calls };
    }

    public async Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(since);
        var referenced = Referenced(openPlanReferences);
        var marks = new Dictionary<string, Mark>(StringComparer.Ordinal);
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<SourcePoll>();
        foreach (var (source, watermark) in since)
        {
            if (UuidOf(source) is not { } uuid)
            {
                continue;
            }

            if (Mark.Parse(watermark) is { } mark)
            {
                marks.Add(uuid, mark);
            }
            else
            {
                unreadable.Add(uuid);
                sources.Add(SourcePoll.Failed(source, SourceFailureKind.FormatNotUnderstood, "The read position of this Linear issue is not one loom wrote."));
            }
        }

        // NOTE: an issue is read again only when its updatedAt moves. That a new comment moves it is not verified yet. If it
        // does not, a comment on an issue nothing else changes is never read, and the comments must be asked by their own time.
        // The lists are strict after the cutoff, so the oldest issues and the plan's references must be read by UUID.
        // When no issue outside the references holds the cutoff, start at the newest
        // position of any kind: the references are read by UUID anyway, and no cutoff would list every issue of the user.
        var oldest = marks.Where(pair => !pair.Value.Left && !referenced.Contains(pair.Key)).Select(pair => (DateTimeOffset?)pair.Value.Updated).Min();
        var after = oldest ?? marks.Values.Select(mark => (DateTimeOffset?)mark.Updated).Max();
        var byUuid = referenced.Concat(marks.Where(pair => !pair.Value.Left && pair.Value.Updated == oldest).Select(pair => pair.Key))
            .Where(uuid => !unreadable.Contains(uuid)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var setAnswer = await _asker.FeedSetAsync(after, byUuid, cancellationToken).ConfigureAwait(false);
        if (setAnswer.Failure is { } failure)
        {
            return new([], failure) { Calls = setAnswer.Calls };
        }

        var set = setAnswer.Value!;
        var rows = Rows(set);
        var moved = new Dictionary<string, LinearIssueRow?>(StringComparer.Ordinal);
        foreach (var (uuid, row) in rows)
        {
            if (unreadable.Contains(uuid))
            {
                continue;
            }

            var mark = marks.GetValueOrDefault(uuid);
            if (row is null)
            {
                MarkGone(sources, uuid, mark);
                continue;
            }

            var leaving = !InSet(row, set.Me, referenced.Contains(uuid));
            if (leaving && mark is not { Left: false })
            {
                if (mark?.Updated != row.UpdatedAt)
                {
                    sources.Add(Placed(row, new Mark(row.UpdatedAt, mark?.DescriptionHash, mark?.LatestComment, Left: true)));
                }
            }
            else if (mark?.Updated != row.UpdatedAt || mark is { Left: true })
            {
                moved.Add(uuid, row);
            }
            else if (leaving)
            {
                sources.Add(Placed(row, mark! with { Left = true }));
            }
        }

        // A previous member absent from both lists and the explicit reads has left. Read its final row and comments
        // together.
        var missing = marks.Where(pair => !pair.Value.Left && !rows.ContainsKey(pair.Key)).Select(pair => pair.Key)
            .Order(StringComparer.Ordinal).ToArray();
        foreach (var uuid in missing)
        {
            moved.Add(uuid, null);
        }

        if (moved.Count == 0)
        {
            return new(sources, null) { Calls = setAnswer.Calls };
        }

        var threads = await _asker.CommentsAsync([.. moved.Keys.Order(StringComparer.Ordinal)], missing, cancellationToken).ConfigureAwait(false);
        var calls = new List<ProviderCall>(setAnswer.Calls.Count + threads.Calls.Count);
        calls.AddRange(setAnswer.Calls);
        calls.AddRange(threads.Calls);
        if (threads.Failure is { } commentFailure)
        {
            // An entering issue has no active position to hold the cutoff. Keep this poll's cutoff available for its
            // retry if the previous oldest issue left or a left issue advanced the fallback timestamp.
            if (moved.Keys.Any(uuid => marks.GetValueOrDefault(uuid) is not { Left: false }))
            {
                sources.RemoveAll(source => source.Watermark is not null);
            }

            sources.AddRange(moved.Select(pair => SourcePoll.Failed(SourceOf(pair.Key), commentFailure.Kind, commentFailure.Detail)
                with { DisplayName = pair.Value is { } row ? IssueName(row) : null }));
            return new(sources, null) { Calls = calls };
        }

        var reread = threads.Value!.Issues.ToDictionary(read => read.Uuid, read => read.Row, StringComparer.Ordinal);
        var comments = threads.Value.Comments.ToDictionary(thread => thread.Uuid, thread => thread.Comments, StringComparer.Ordinal);
        var now = _time.GetUtcNow();
        foreach (var (uuid, firstRow) in moved)
        {
            var mark = marks.GetValueOrDefault(uuid);
            if ((firstRow ?? reread.GetValueOrDefault(uuid)) is { } row)
            {
                sources.Add(Read(row, set.Me, mark, referenced.Contains(uuid), comments[uuid], now));
            }
            else
            {
                MarkGone(sources, uuid, mark);
            }
        }

        return new(sources, null) { Calls = calls };
    }

    private static Dictionary<string, LinearIssueRow?> Rows(LinearWatchedSet set)
    {
        var rows = set.ByUuid.ToDictionary(read => read.Uuid, read => read.Row, StringComparer.Ordinal);
        foreach (var row in set.Assigned.Concat(set.Created))
        {
            // A direct read says whether the issue still exists, including archived issues the lists leave out.
            rows.TryAdd(row.Uuid, row);
        }

        return rows;
    }

    private HashSet<string> Referenced(IReadOnlyCollection<ResolvedReference> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        return references.Where(reference => reference.Kind == ReferenceKind.WorkItem
            && string.Equals(reference.Tracker, _tracker.Id, StringComparison.Ordinal))
            .Select(reference => LinearWorkTracker.Uuid(reference.Locator))
            .OfType<string>().Where(IsUuid).ToHashSet(StringComparer.Ordinal);
    }

    private static bool InSet(LinearIssueRow row, LinearUser me, bool referenced) =>
        referenced || (row.ArchivedAt is null && row.StateType is not ("completed" or "canceled" or "duplicate")
            && (Same(row.AssigneeId, me.Id) || Same(row.CreatorId, me.Id)));

    private static bool Same(string? first, string second) => string.Equals(first, second, StringComparison.Ordinal);

    private static string IssueName(LinearIssueRow row) => $"Linear issue {row.Identifier}";

    private SourceKey SourceOf(string uuid) => new(_sourcePrefix + uuid);

    private static bool IsUuid(string uuid) => Guid.TryParseExact(uuid, "D", out _);

    private string? UuidOf(SourceKey source) =>
        source.Value.StartsWith(_sourcePrefix, StringComparison.Ordinal) && IsUuid(source.Value[_sourcePrefix.Length..])
            ? source.Value[_sourcePrefix.Length..] : null;

    private SourcePoll Placed(LinearIssueRow row, Mark mark) =>
        SourcePoll.Ok(SourceOf(row.Uuid), mark.ToWatermark()) with { DisplayName = IssueName(row) };

    private void MarkGone(List<SourcePoll> sources, string uuid, Mark? mark)
    {
        if (mark is { Left: false })
        {
            sources.Add(SourcePoll.Ok(SourceOf(uuid), (mark with { Left = true }).ToWatermark()));
        }
    }

    private SourcePoll Read(
        LinearIssueRow row, LinearUser me, Mark? before, bool referenced, IReadOnlyList<LinearComment> comments, DateTimeOffset now)
    {
        var last = before?.LatestComment;
        var lines = comments.DistinctBy(comment => comment.Id, StringComparer.Ordinal).OrderBy(comment => comment.CreatedAt)
            .ThenBy(comment => comment.Id, StringComparer.Ordinal)
            .Select(comment => LineOf(comment, me, last)).ToArray();
        var freshAt = Array.FindIndex(lines, line => line.IsNew);
        var description = Text(row.Description);
        var hash = Hash(description);
        var next = new Mark(row.UpdatedAt, hash, freshAt < 0 ? last : lines[^1].Comment.CreatedAt, !InSet(row, me, referenced));
        var sendDescription = !string.IsNullOrWhiteSpace(description) && !Same(before?.DescriptionHash, hash);
        var placed = Placed(row, next);
        return sendDescription || freshAt >= 0
            ? placed with { Excerpts = [.. Excerpts(row, me, referenced, sendDescription ? description : null, lines, freshAt, now)] }
            : placed;
    }

    // As in the GitHub issue feed, older comments fill the first new comment's excerpt only, and the budget cuts between comments.
    private IEnumerable<SourceExcerpt> Excerpts(
        LinearIssueRow row, LinearUser me, bool referenced, string? description, Line[] lines, int freshAt, DateTimeOffset now)
    {
        var block = description is null ? null : WorkItemTranscriptFormat.Description(description);
        var part = Same(row.AssigneeId, me.Id) ? $"the user ({me.Name}) is the assignee"
            : Same(row.CreatorId, me.Id) ? $"the user ({me.Name}) is the creator"
            : referenced ? $"a plan of the user ({me.Name}) references it"
            : $"the user ({me.Name}) no longer follows it";
        var context = $"{ContextPrefix}{row.Identifier} '{row.Title}' ({row.State}), {part}";
        var reference = _tracker.Resolved(row.Uuid, row.Identifier, row.Title);
        var profile = $"{_workspaceUrl}/profiles/{Uri.EscapeDataString(me.Username)}";
        if (freshAt < 0)
        {
            yield return Excerpt(block, [], now);
            yield break;
        }

        var start = freshAt;
        while (start < lines.Length)
        {
            var length = block?.Length ?? 0;
            var end = start;
            while (end < lines.Length)
            {
                var separator = end > start ? 1 : block is null ? 0 : WorkItemTranscriptFormat.BlockSeparator.Length;
                var added = separator + lines[end].Rendered.Length;
                if (length + added > BudgetCharacters && (block is not null || end > start))
                {
                    break;
                }

                length += added;
                end++;
            }

            if (end == start)
            {
                yield return Excerpt(block, [], now);
                block = null;
                continue;
            }

            var first = start;
            if (start == freshAt)
            {
                while (first > 0 && length + 1 + lines[first - 1].Rendered.Length <= BudgetCharacters)
                {
                    first--;
                    length += 1 + lines[first].Rendered.Length;
                }
            }

            yield return Excerpt(block, lines[first..end], lines[end - 1].Comment.CreatedAt);
            block = null;
            start = end;
        }

        SourceExcerpt Excerpt(string? descriptionBlock, Line[] included, DateTimeOffset at) => new(
            SourceKind.WorkItem, Local(at), context, WorkItemTranscriptFormat.Join(descriptionBlock, included.Select(line => line.Rendered)),
            Item: reference,
            UserComments: [.. included.Where(line => line.ByMe).Select(line => line.Text)],
            Mentions: [.. included.Where(line => line.IsNew && !line.ByMe && LinksProfile(line.Comment.Body, profile))
                .Select(line => new ReportedMention($"comment/{line.Comment.Id}", line.Author, line.Comment.CreatedAt, line.Text))]);
    }

    private Line LineOf(LinearComment comment, LinearUser me, DateTimeOffset? last)
    {
        var byMe = Same(comment.AuthorId, me.Id);
        var author = byMe ? me.Name : comment.AuthorName ?? "Unknown author";
        var text = comment.QuotedText is { } quote ? $"(on \"{Text(quote)}\") {Text(comment.Body)}" : Text(comment.Body);
        return new Line(comment, author, text, WorkItemTranscriptFormat.Comment(Local(comment.CreatedAt), author, text), byMe, comment.CreatedAt > last || last is null);
    }

    // A profile mention must end at the username. A username can hold a dot, so a dot followed by more of a name continues it, and a dot that ends a sentence does not.
    private static bool LinksProfile(string body, string profile)
    {
        var next = body.AsSpan();
        while (next.IndexOf(profile, StringComparison.Ordinal) is var index && index >= 0)
        {
            next = next[(index + profile.Length)..];
            if (next.IsEmpty || !(NamePart(next[0]) || (next[0] == '.' && next.Length > 1 && NamePart(next[1]))))
            {
                return true;
            }
        }

        return false;

        static bool NamePart(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '%';
    }

    private DateTimeOffset Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, _userZone);

    private static string Text(string? text) => text?.Replace("\r\n", "\n", StringComparison.Ordinal) ?? string.Empty;

    private static string Hash(string description) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(description)));

    private sealed record Line(LinearComment Comment, string Author, string Text, string Rendered, bool ByMe, bool IsNew);

    private sealed record Mark(DateTimeOffset Updated, string? DescriptionHash, DateTimeOffset? LatestComment, bool Left)
    {
        public static Mark? Parse(Watermark watermark)
        {
            try
            {
                using var document = JsonDocument.Parse(watermark.Value);
                var root = document.RootElement;
                var hash = LinearJson.Property(root, "descriptionHash");
                var left = LinearJson.Property(root, "left");
                return hash.ValueKind is JsonValueKind.Null or JsonValueKind.String
                    && left.ValueKind is JsonValueKind.True or JsonValueKind.False
                    && LinearJson.Property(root, "latestComment").ValueKind != JsonValueKind.Undefined
                    && LinearJson.Instant(root, "updated") is { } updated
                        ? new Mark(updated, hash.GetString(), LinearJson.Instant(root, "latestComment"), left.GetBoolean())
                        : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public Watermark ToWatermark() => new(JsonSerializer.Serialize(this, WatermarkJson));
    }
}
