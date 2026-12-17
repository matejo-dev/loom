using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Sources.GitHub;

/// <summary>
/// GitHub issues as a source, for one owner: the description and
/// the comments of every open issue of the owner assigned to the user or created by the user, plus every issue of the
/// owner that an open plan references or waits on, in any state, which the core hands every poll. It mirrors the Azure
/// DevOps work item feed and the GitHub PR feed: each issue is one source,
/// <c>github-issue:{owner}/{repo}/{number}</c>, of kind <c>work_item</c>, whose watermark is the <c>updated_at</c> seen,
/// the hash of the description, the time of the latest comment read, and whether the issue has left the set.
/// </summary>
/// <remarks>
/// Same token, client, headers, retries and failure kinds as <see cref="GitHubPullRequestFeed"/>; only <c>GET</c> calls.
/// An issue whose <c>updated_at</c> did not move costs no comment read; one that leaves the set is read once more, then not
/// again unless it comes back. One feed per owner, so that an owner without a token, or with a refused one, fails alone.
/// </remarks>
public sealed class GitHubIssueFeed : ISourceFeed
{
    /// <summary>The prefix of every source key of this feed.</summary>
    public const string SourcePrefix = "github-issue:";

    /// <summary>The size an excerpt is cut at, in estimated tokens, between comments (as for PRs and work items).</summary>
    public const int ExcerptTokenBudget = GitHubPullRequestFeed.ExcerptTokenBudget;

    /// <summary>The token estimate: characters of the rendered excerpt divided by this, as for PRs.</summary>
    public const int CharactersPerToken = GitHubPullRequestFeed.CharactersPerToken;

    private const int BudgetCharacters = ExcerptTokenBudget * CharactersPerToken;

    // The two ways an open issue is the user's.
    private static readonly string[] Qualifiers = ["assignee:@me", "author:@me"];

    private static readonly JsonSerializerOptions WatermarkJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly GitHubOptions _options;
    private readonly TimeZoneInfo _userZone;
    private readonly Func<HttpClient> _http;
    private readonly TimeProvider _time;

    /// <param name="options">The owner and its token, as the PR feed has them.</param>
    /// <param name="userZone">The user's time zone, in which each comment's time is written.</param>
    /// <param name="http">Gives the client of one poll: the host's named client, a test's fake handler.</param>
    /// <param name="time">The clock of the poll, and of the wait before a retry.</param>
    public GitHubIssueFeed(GitHubOptions options, TimeZoneInfo userZone, Func<HttpClient> http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(userZone);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _userZone = userZone;
        _http = http;
        _time = time;
        Name = new SourceKey("github-issues:" + options.Owner);
    }

    /// <summary>The feed's name, <c>github-issues:{owner}</c>.</summary>
    public SourceKey Name { get; }

    /// <summary>The feed in plain words, "GitHub issues of {owner}".</summary>
    public string DisplayName => $"GitHub issues of {_options.Owner}";

    /// <summary>The page of an issue this feed reports, from its key; null for a key it did not write.</summary>
    public string? WebUrl(SourceKey source) => IssueOf(source) is { } issue ? GitHubPages.Issue(issue) : null;

    /// <summary>
    /// The folder of an issue this feed reports: <c>{owner}/{repo}</c>; null for a key it did not write.
    /// </summary>
    public string? Folder(SourceKey source, string context) => IssueOf(source) is { } issue ? issue.Owner + "/" + issue.Repository : null;

    /// <summary>The source key of an issue, <c>github-issue:{owner}/{repo}/{number}</c>, names as GitHub spells them.</summary>
    public static SourceKey SourceOf(string owner, string repository, int number) =>
        new(SourcePrefix + owner + "/" + repository + "/" + number.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Every issue of the set read from its watermark, or from its start when it has none; then every one that left the
    /// set since the last poll, read once more and marked as left.
    /// </summary>
    /// <remarks>
    /// The set is the two searches' answer and this owner's issues among <paramref name="openPlanReferences"/>, read by
    /// number. A referenced number GitHub answers as a PR is the PR feed's. A referenced issue answering 404 is treated as
    /// one that left the set: no excerpt, no failure, its watermark marked as left.
    /// </remarks>
    public async Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(since);
        ArgumentNullException.ThrowIfNull(openPlanReferences);
        if (string.IsNullOrEmpty(_options.Token))
        {
            return NotAvailable();
        }

        // The sources read before; one whose watermark loom did not write fails alone, and is not read.
        var answers = new List<SourcePoll>();
        var marks = new Dictionary<SourceKey, (GitHubPullRequestRef Issue, Mark Mark)>();
        var unreadable = new HashSet<SourceKey>();
        foreach (var (source, watermark) in since.OrderBy(s => s.Key.Value, StringComparer.Ordinal))
        {
            if (IssueOf(source) is not { } issue)
            {
                continue;
            }

            if (Mark.Parse(watermark) is { } mark)
            {
                marks[source] = (issue, mark);
            }
            else
            {
                unreadable.Add(source);
                answers.Add(SourcePoll.Failed(source, SourceFailureKind.FormatNotUnderstood, $"The read position of issue {issue} is not one loom wrote: {watermark}."));
            }
        }

        var referenced = Referenced(openPlanReferences);
        using var client = _http();
        var api = new GitHubApi(client, _options, _time);
        string user;
        IReadOnlyList<GitHubIssue> searched;
        try
        {
            user = await api.UserLoginAsync(cancellationToken).ConfigureAwait(false);
            searched = await SetAsync(api, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubReadException ex)
        {
            return FeedPoll.Failed(ex.Kind, ex.Message);
        }

        var found = new Dictionary<SourceKey, GitHubIssue>();
        foreach (var issue in searched)
        {
            found.TryAdd(SourceOf(issue.Ref), issue);
        }

        // The referenced issues the searches did not return, read by number whatever their state. A read that fails fails
        // that issue alone; one that answers 404 has gone, as one leaving the set.
        var inSet = new HashSet<SourceKey>(found.Keys);
        foreach (var (source, issueRef) in referenced.OrderBy(r => r.Key.Value, StringComparer.Ordinal))
        {
            if (found.ContainsKey(source) || unreadable.Contains(source))
            {
                continue;
            }

            inSet.Add(source);
            try
            {
                var issue = await api.IssueAsync(issueRef, cancellationToken).ConfigureAwait(false);
                if (issue.IsPullRequest)
                {
                    inSet.Remove(source);
                    continue;
                }

                found[source] = issue;
            }
            catch (GitHubReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
            {
                if (marks.TryGetValue(source, out var known) && !known.Mark.Left)
                {
                    answers.Add(SourcePoll.Ok(source, (known.Mark with { Left = true }).ToWatermark()));
                }
            }
            catch (GitHubReadException ex)
            {
                answers.Add(SourcePoll.Failed(source, ex.Kind, ex.Message));
            }
        }

        foreach (var (source, issue) in found.OrderBy(f => f.Key.Value, StringComparer.Ordinal))
        {
            if (unreadable.Contains(source))
            {
                continue;
            }

            var mark = marks.TryGetValue(source, out var known) ? known.Mark : null;
            var answer = await ReadAsync(api, user, issue, source, mark, UsersPart(user, issue, referenced.ContainsKey(source)), leaving: false, cancellationToken)
                .ConfigureAwait(false);
            if (answer is not null)
            {
                answers.Add(answer);
            }
        }

        // An issue read before that is no longer in the set (closed, unassigned, no longer referenced) is read once more,
        // because follow-ups are often written when an issue is closed or handed over, then marked as left. One gone (404)
        // is marked as left with no excerpt. One left is not read again.
        foreach (var (source, (issueRef, mark)) in marks.OrderBy(m => m.Key.Value, StringComparer.Ordinal))
        {
            if (inSet.Contains(source) || mark.Left)
            {
                continue;
            }

            SourcePoll? answer;
            try
            {
                var issue = await api.IssueAsync(issueRef, cancellationToken).ConfigureAwait(false);
                answer = issue.IsPullRequest
                    ? SourcePoll.Ok(source, (mark with { Left = true }).ToWatermark())
                    : await ReadAsync(api, user, issue, source, mark, UsersPart(user, issue, referenced: false), leaving: true, cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
            {
                answer = SourcePoll.Ok(source, (mark with { Left = true }).ToWatermark());
            }
            catch (GitHubReadException ex)
            {
                answer = SourcePoll.Failed(source, ex.Kind, ex.Message);
            }

            if (answer is not null)
            {
                answers.Add(answer);
            }
        }

        return FeedPoll.Ok([.. answers.Select(Named)]);
    }

    /// <summary>
    /// Every issue of the set at its current position, with no excerpt and no comment read: reading starts from the first
    /// poll. A referenced issue whose read fails is placed at the baseline's time with its description unknown,
    /// so that only its comments written afterwards are read; only a failed search fails the whole baseline, and the core
    /// asks again.
    /// </summary>
    public async Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openPlanReferences);
        if (string.IsNullOrEmpty(_options.Token))
        {
            return NotAvailable();
        }

        var now = _time.GetUtcNow();
        var referenced = Referenced(openPlanReferences);
        using var client = _http();
        var api = new GitHubApi(client, _options, _time);
        IReadOnlyList<GitHubIssue> searched;
        try
        {
            searched = await SetAsync(api, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubReadException ex)
        {
            return FeedPoll.Failed(ex.Kind, ex.Message);
        }

        var answers = new Dictionary<SourceKey, SourcePoll>();
        foreach (var issue in searched)
        {
            var source = SourceOf(issue.Ref);
            answers.TryAdd(source, SourcePoll.Ok(source, Placed(issue).ToWatermark()));
        }

        foreach (var (source, issueRef) in referenced.OrderBy(r => r.Key.Value, StringComparer.Ordinal))
        {
            if (answers.ContainsKey(source))
            {
                continue;
            }

            try
            {
                var issue = await api.IssueAsync(issueRef, cancellationToken).ConfigureAwait(false);
                if (!issue.IsPullRequest)
                {
                    answers[source] = SourcePoll.Ok(source, Placed(issue).ToWatermark());
                }
            }
            catch (GitHubReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
            {
                // Gone: nothing to place. Should it come back while still referenced, it is read from its start.
            }
            catch (GitHubReadException)
            {
                // Placed at the baseline's time rather than left without a watermark, which would have the next poll read
                // it from its start; its description is unknown until its first read, which records it unsent.
                answers[source] = SourcePoll.Ok(source, new Mark(null, null, now, Left: false).ToWatermark());
            }
        }

        return FeedPoll.Ok([.. answers.Values.Select(Named)]);
    }

    // The baseline reads no comment: updated_at stands for the latest comment, since GitHub moves it when a comment is
    // written, so every comment written afterwards is newer.
    private static Mark Placed(GitHubIssue issue) => new(issue.Updated, Hash(Text(issue.Body)), issue.Updated, Left: false);

    private FeedPoll NotAvailable() => FeedPoll.Failed(
        SourceFailureKind.NotAvailable,
        $"No GitHub token for {_options.Owner}: set GitHubTokens:{_options.Owner} in secrets.json to a fine-grained token whose resource owner is {_options.Owner}, with Pull requests, Issues and Metadata (Read).");

    // The two searches, merged by repository and number; owner and repository as GitHub spells them.
    private async Task<IReadOnlyList<GitHubIssue>> SetAsync(GitHubApi api, CancellationToken cancellationToken)
    {
        var set = new List<GitHubIssue>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var qualifier in Qualifiers)
        {
            var found = await api.SearchIssuesAsync($"is:issue is:open org:{_options.Owner} {qualifier}", cancellationToken).ConfigureAwait(false);
            set.AddRange(found.Where(issue => seen.Add(issue.Ref.ToString())));
        }

        return set;
    }

    // The user's part in an issue, for the context: what the issue's fields say first (an issue both assigned to and opened
    // by the user is the assignee's, as for a work item), then a plan's reference, else an issue read once more as it leaves the set.
    // The user's login is named, since the text names people by login.
    private static string UsersPart(string user, GitHubIssue issue, bool referenced) =>
        issue.Assignees.Any(a => Same(a, user)) ? $"the user (login {user}) is the assignee"
        : Same(issue.Author, user) ? $"the user (login {user}) is the author"
        : referenced ? $"a plan of the user (login {user}) references it"
        : $"the user (login {user}) no longer follows it";

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static SourceKey SourceOf(GitHubPullRequestRef issue) => SourceOf(issue.Owner, issue.Repository, issue.Number);

    // This owner's issues among the references of open plans, by source key. A PR, another owner's issue, another
    // tracker's item and a locator loom cannot read are not this feed's.
    private Dictionary<SourceKey, GitHubPullRequestRef> Referenced(IReadOnlyCollection<ResolvedReference> references)
    {
        var tracker = GitHubWorkTracker.IdOf(_options.Owner);
        var found = new Dictionary<SourceKey, GitHubPullRequestRef>();
        foreach (var reference in references)
        {
            if (reference.Kind == ReferenceKind.WorkItem
                && string.Equals(reference.Tracker, tracker, StringComparison.OrdinalIgnoreCase)
                && Locator(reference.Locator) is { } issue
                && Same(issue.Owner, _options.Owner))
            {
                found.TryAdd(SourceOf(issue), issue);
            }
        }

        return found;
    }

    // An issue's locator as the work tracker writes it: {"owner": ..., "repository": ..., "number": ...}.
    private static GitHubPullRequestRef? Locator(string locator)
    {
        try
        {
            using var json = JsonDocument.Parse(locator);
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.String
                && root.TryGetProperty("repository", out var repository) && repository.ValueKind == JsonValueKind.String
                && root.TryGetProperty("number", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var n)
                    ? new GitHubPullRequestRef(owner.GetString()!, repository.GetString()!, n)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Every read names its issue in plain words, failing or not: the key says which issue it is.
    private SourcePoll Named(SourcePoll read) =>
        IssueOf(read.Source) is { } issue
            ? read with { DisplayName = string.Create(CultureInfo.InvariantCulture, $"GitHub issue {issue.Repository}#{issue.Number}") }
            : read;

    // The issue a source key of this owner names, or null for a key the feed did not write.
    // NOTE: the key holds the repository's name. After a rename or a transfer, the old key leaves the set, its last read by
    // the old name answers 404 (or follows GitHub's redirect) and marks it as left, and the issue comes back under a new
    // key with no watermark, so it is read from its start once more, as a PR is.
    private GitHubPullRequestRef? IssueOf(SourceKey source)
    {
        if (!source.Value.StartsWith(SourcePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = source.Value[SourcePrefix.Length..].Split('/');
        return parts.Length == 3
            && Same(parts[0], _options.Owner)
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? new GitHubPullRequestRef(parts[0], parts[1], number)
                : null;
    }

    // What one issue holds since its watermark, or since its start when it has none; null when nothing changed. An
    // updated_at that did not move costs no comment read; one that moved reads the comments, since only they tell whether
    // it was a comment, and a change of other fields then moves only the watermark.
    private async Task<SourcePoll?> ReadAsync(
        GitHubApi api, string user, GitHubIssue issue, SourceKey source, Mark? mark, string part, bool leaving, CancellationToken cancellationToken)
    {
        if (mark is not null && mark.Updated == issue.Updated)
        {
            // Nothing new: only an issue leaving the set, or back in it, has its watermark marked so.
            return mark.Left == leaving ? null : SourcePoll.Ok(source, (mark with { Left = leaving }).ToWatermark());
        }

        var last = mark?.LatestComment;
        IReadOnlyList<GitHubComment> comments;
        try
        {
            comments = await CommentsAsync(api, issue.Ref, last, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubReadException ex) when (leaving && mark is not null && ex.Kind == SourceFailureKind.NotFound)
        {
            // Gone between the two reads: there is nothing left to read.
            return SourcePoll.Ok(source, (mark with { Left = true }).ToWatermark());
        }
        catch (GitHubReadException ex)
        {
            return SourcePoll.Failed(source, ex.Kind, ex.Message);
        }

        // New are the comments written after the latest one read before, bots' included in the watermark so that what a
        // bot wrote is not looked at again; an edited comment is not new.
        var ordered = comments.OrderBy(c => c.Created).ThenBy(c => c.Id).ToList();
        var fresh = ordered.Where(c => last is not { } at || c.Created > at).ToList();
        var description = Text(issue.Body);
        var hash = Hash(description);
        var next = new Mark(issue.Updated, hash, fresh.Count > 0 ? fresh.Max(c => c.Created) : last, leaving);

        // From its start, the description is sent; after a baseline that could not read the issue its hash is unknown, and
        // the first read records it without sending it.
        var sendDescription = !string.IsNullOrWhiteSpace(description)
            && (mark is null || (mark.DescriptionHash is not null && !string.Equals(mark.DescriptionHash, hash, StringComparison.Ordinal)));
        var people = ordered.Where(c => !c.User.IsBot).ToList();
        var freshCount = people.Count(c => last is not { } at || c.Created > at);
        if (!sendDescription && freshCount == 0)
        {
            return SourcePoll.Ok(source, next.ToWatermark());
        }

        var excerpts = Excerpts(user, issue, part, sendDescription ? description : null, people, freshCount);
        return SourcePoll.Ok(source, next.ToWatermark(), [.. excerpts]);
    }

    /// <summary>
    /// The comments to look at: every one when none was read before; otherwise those GitHub says were updated since the
    /// latest one read, and every one again when a new one is among them, because the comments before it are sent with it
    /// as context and are older than the watermark.
    /// </summary>
    private static async Task<IReadOnlyList<GitHubComment>> CommentsAsync(
        GitHubApi api, GitHubPullRequestRef issue, DateTimeOffset? last, CancellationToken cancellationToken)
    {
        if (last is not { } at)
        {
            return await api.IssueCommentsAsync(issue, since: null, cancellationToken).ConfigureAwait(false);
        }

        var changed = await api.IssueCommentsAsync(issue, at, cancellationToken).ConfigureAwait(false);
        return changed.Any(c => !c.User.IsBot && c.Created > at)
            ? await api.IssueCommentsAsync(issue, since: null, cancellationToken).ConfigureAwait(false)
            : changed;
    }

    // The description first, then the new comments (the last freshCount of comments), cut between comments at about the
    // budget; a comment over the budget goes alone. The first new comment is led by the earlier comments that fit beside it
    // in its excerpt, as context: context never adds an excerpt. Each excerpt carries the new comments in it that
    // name the user's login and were written by others, and every comment in it the user wrote, context
    // included, for the copy check. A description is not a comment.
    private IEnumerable<SourceExcerpt> Excerpts(
        string user, GitHubIssue issue, string part, string? description, List<GitHubComment> comments, int freshCount)
    {
        var earlier = comments.Count - freshCount;
        var cuts = new List<Cut>();
        var current = new Cut(description is null ? null : WorkItemTranscriptFormat.Description(description));
        for (var i = earlier; i < comments.Count; i++)
        {
            var line = LineOf(comments[i], isNew: true);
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
                var line = LineOf(comments[i], isNew: false);
                if (!first.Fits(line))
                {
                    break;
                }

                first.Prepend(line);
            }
        }

        var reference = GitHubWorkTracker.Resolved(
            _options.Owner, new GitHubItem(ReferenceKind.WorkItem, issue.Ref.Owner, issue.Ref.Repository, issue.Ref.Number, issue.Title));
        var context = string.Create(CultureInfo.InvariantCulture, $"Issue {issue.Ref} '{issue.Title}' ({issue.State}), {part}");

        // The repository is the excerpt's origin, so that a "#n" written in the issue is a PR or issue of that repository;
        // no branch, because the text was not written on one.
        var origin = new GitOrigin("https://github.com/" + issue.Ref.Owner + "/" + issue.Ref.Repository, Branch: null);
        foreach (var cut in cuts)
        {
            // Dated by its latest comment, so that relative dates resolve; one holding only the description, by the poll.
            var at = cut.Lines.Count > 0 ? cut.Lines[^1].Comment.Created : _time.GetUtcNow();
            yield return new SourceExcerpt(
                SourceKind.WorkItem,
                Local(at),
                context,
                WorkItemTranscriptFormat.Join(cut.Description, cut.Lines.Select(l => l.Text)),
                origin,
                reference,
                [.. cut.Lines.Where(l => Same(l.Comment.User.Login, user)).Select(l => l.Plain)],
                [
                    .. cut.Lines
                        .Where(l => l.IsNew && !Same(l.Comment.User.Login, user) && GitHubMentions.NamesAsWord(l.Comment.Body, user))
                        .Select(l => new ReportedMention(
                            string.Create(CultureInfo.InvariantCulture, $"issue-comment/{l.Comment.Id}"), l.Comment.User.Login, l.Comment.Created, l.Plain)),
                ]);
        }
    }

    // A comment as the transcript writes it: markdown as written with LF line ends, the author by login.
    private Line LineOf(GitHubComment comment, bool isNew)
    {
        var plain = Text(comment.Body);
        return new Line(comment, plain, WorkItemTranscriptFormat.Comment(Local(comment.Created), comment.User.Login, plain), isNew);
    }

    private DateTimeOffset Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, _userZone);

    // Text as GitHub stores it, with LF line ends: a browser sends CRLF.
    private static string Text(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Hash(string description) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(description)));

    /// <summary>A comment written for the transcript: its plain text, its whole line, and whether it is new in this read.</summary>
    private sealed record Line(GitHubComment Comment, string Plain, string Text, bool IsNew);

    /// <summary>One excerpt being cut: the description block, if it is sent in it, and the comment lines, oldest first.</summary>
    private sealed class Cut(string? description)
    {
        private int _length = description?.Length ?? 0;

        public string? Description { get; } = description;

        public List<Line> Lines { get; } = [];

        public bool IsEmpty => Description is null && Lines.Count == 0;

        // What one more line adds before its text: the blank line after the description, or the line end between comments.
        private int Separator => Lines.Count > 0 ? 1 : Description is not null ? WorkItemTranscriptFormat.BlockSeparator.Length : 0;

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
    /// An issue's watermark: the <c>updated_at</c> seen (null when a baseline could not read it), the SHA-256 of its
    /// description (null when a baseline could not read it), when the latest comment read was written (the issue's
    /// <c>updated_at</c> after a baseline, which reads no comment, or the baseline's time when it could not read it; null
    /// when none was read yet), and whether it left the set and had its last read.
    /// </summary>
    private sealed record Mark(DateTimeOffset? Updated, string? DescriptionHash, DateTimeOffset? LatestComment, bool Left)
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
