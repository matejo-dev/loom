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
/// GitHub pull request reviews as a source, for one owner: the description, review
/// threads, conversation and reviews of every open PR of the owner that the user created, whose review is requested of
/// the user in person, or that the user has already reviewed. It mirrors the Azure DevOps PR feed wherever GitHub allows:
/// each PR is one source, <c>github-pr:{owner}/{repo}/{number}</c>, whose watermark is the latest update seen by each of
/// its reads, the hash of the description, and whether the PR has left the set.
/// </summary>
/// <remarks>
/// Only <c>GET</c> calls, through <see cref="GitHubApi"/>, with the owner's token. A changed review thread is sent whole,
/// a changed conversation with the comments before it as context, written by <see cref="GitHubPrTranscript"/>; bots'
/// comments and reviews with no body never reach the text. A PR that leaves the set is read once more, then never again.
/// One feed per owner, so that an owner without a token, or with a refused one, fails alone.
/// </remarks>
public sealed class GitHubPullRequestFeed : ISourceFeed
{
    /// <summary>The prefix of every source key of this feed.</summary>
    public const string SourcePrefix = "github-pr:";

    /// <summary>The size an excerpt is cut at, in estimated tokens, between blocks (as for Azure DevOps).</summary>
    public const int ExcerptTokenBudget = 8000;

    /// <summary>
    /// The token estimate: characters of the rendered excerpt divided by this. A size limit, not a billing figure, so the
    /// usual rough figure for English is enough.
    /// </summary>
    public const int CharactersPerToken = 4;

    // How many conversation comments before the first changed one are sent with it, as context.
    private const int ContextComments = 4;

    private const int BudgetCharacters = ExcerptTokenBudget * CharactersPerToken;

    // The three ways a PR is the user's: created by the user, review requested of the user in person (never
    // "review-requested:", which also matches a team's request), or already reviewed, since GitHub drops the request once
    // the user submits a review.
    private static readonly string[] Qualifiers = ["author:@me", "user-review-requested:@me", "reviewed-by:@me"];

    private static readonly JsonSerializerOptions WatermarkJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // The three positions a watermark holds, as its JSON names them.
    private static readonly string[] PositionNames = ["reviewComments", "conversation", "reviews"];

    private readonly GitHubOptions _options;
    private readonly TimeZoneInfo _userZone;
    private readonly Func<HttpClient> _http;
    private readonly TimeProvider _time;

    /// <param name="options">The owner and its token.</param>
    /// <param name="userZone">The user's time zone, in which each comment's time is written.</param>
    /// <param name="http">Gives the client of one poll: the host's named client, a test's fake handler.</param>
    /// <param name="time">The clock of the poll, and of the wait before a retry.</param>
    public GitHubPullRequestFeed(GitHubOptions options, TimeZoneInfo userZone, Func<HttpClient> http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(userZone);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _userZone = userZone;
        _http = http;
        _time = time;
        Name = new SourceKey("github-prs:" + options.Owner);
    }

    /// <summary>The feed's name, <c>github-prs:{owner}</c>.</summary>
    public SourceKey Name { get; }

    /// <summary>The feed in plain words, "GitHub pull requests of {owner}".</summary>
    public string DisplayName => $"GitHub pull requests of {_options.Owner}";

    /// <summary>The page of a PR this feed reports, from its key; null for a key it did not write.</summary>
    public string? WebUrl(SourceKey source) => PrOf(source) is { } pr ? GitHubPages.PullRequest(pr) : null;

    /// <summary>
    /// The folder of a PR this feed reports: <c>{owner}/{repo}</c>; null for a key it did not write.
    /// </summary>
    public string? Folder(SourceKey source, string context) => PrOf(source) is { } pr ? pr.Owner + "/" + pr.Repository : null;

    /// <summary>The source key of a pull request, <c>github-pr:{owner}/{repo}/{number}</c>, names as GitHub spells them.</summary>
    public static SourceKey SourceOf(string owner, string repository, int number) =>
        new(SourcePrefix + owner + "/" + repository + "/" + number.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Every PR in the set, read from its watermark, or from its start when it has none; then every PR that left the set
    /// since the last poll, read once more and closed.
    /// </summary>
    /// <remarks>The references of open plans are the work item feed's concern: this feed ignores them.</remarks>
    public async Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(since);
        if (string.IsNullOrEmpty(_options.Token))
        {
            return NotAvailable();
        }

        using var client = _http();
        var api = new GitHubApi(client, _options, _time);
        string user;
        IReadOnlyList<GitHubPullRequestRef> set;
        try
        {
            user = await api.UserLoginAsync(cancellationToken).ConfigureAwait(false);
            set = await SetAsync(api, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubReadException ex)
        {
            return FeedPoll.Failed(ex.Kind, ex.Message);
        }

        var answers = new List<SourcePoll>();
        var inSet = new HashSet<SourceKey>();
        foreach (var pr in set)
        {
            var source = SourceOf(pr);
            inSet.Add(source);
            var answer = since.TryGetValue(source, out var watermark)
                ? await ReadSinceAsync(api, user, pr, source, watermark, leaving: false, cancellationToken).ConfigureAwait(false)
                : await ReadAsync(api, user, pr, source, mark: null, leaving: false, cancellationToken).ConfigureAwait(false);
            if (answer is not null)
            {
                answers.Add(answer);
            }
        }

        // A PR that left the set (merged, closed, the review request withdrawn) still has its watermark here: it is read
        // once more, because follow-ups are often written when a PR is merged, and then closed. A closed PR is not read.
        foreach (var (source, watermark) in since.OrderBy(s => s.Key.Value, StringComparer.Ordinal))
        {
            if (!inSet.Contains(source) && PrOf(source) is { } pr)
            {
                var answer = await ReadSinceAsync(api, user, pr, source, watermark, leaving: true, cancellationToken).ConfigureAwait(false);
                if (answer is not null)
                {
                    answers.Add(answer);
                }
            }
        }

        return FeedPoll.Ok([.. answers.Select(Named)]);
    }

    /// <summary>
    /// Every PR in the set at its current position, with no excerpt: reading starts from the first poll. A PR
    /// whose read fails is placed at the baseline's time with its description unknown; only a failed search fails the
    /// whole baseline, and the core asks again.
    /// </summary>
    public async Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_options.Token))
        {
            return NotAvailable();
        }

        var now = _time.GetUtcNow();
        using var client = _http();
        var api = new GitHubApi(client, _options, _time);
        IReadOnlyList<GitHubPullRequestRef> set;
        try
        {
            set = await SetAsync(api, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubReadException ex)
        {
            return FeedPoll.Failed(ex.Kind, ex.Message);
        }

        var answers = new List<SourcePoll>();
        foreach (var pr in set)
        {
            Mark mark;
            try
            {
                var read = await ReadPullRequestAsync(api, pr, since: null, cancellationToken).ConfigureAwait(false);
                mark = Mark.Of(null, read, Hash(Text(read.Pull.Body)), closed: false);
            }
            catch (GitHubReadException)
            {
                // Placed at the baseline's time rather than left without a watermark, which would have the next poll read
                // it from its start; its description is unknown until its first read, which records it unsent.
                mark = new Mark(now, now, now, DescriptionHash: null, Closed: false);
            }

            answers.Add(SourcePoll.Ok(SourceOf(pr), mark.ToWatermark()));
        }

        return FeedPoll.Ok([.. answers.Select(Named)]);
    }

    private FeedPoll NotAvailable() => FeedPoll.Failed(
        SourceFailureKind.NotAvailable,
        $"No GitHub token for {_options.Owner}: set GitHubTokens:{_options.Owner} in secrets.json to a fine-grained token whose resource owner is {_options.Owner}, with Pull requests, Issues and Metadata (Read).");

    // The three searches, merged by repository and number; owner and repository as GitHub spells them.
    private async Task<IReadOnlyList<GitHubPullRequestRef>> SetAsync(GitHubApi api, CancellationToken cancellationToken)
    {
        var set = new List<GitHubPullRequestRef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var qualifier in Qualifiers)
        {
            var found = await api.SearchPullRequestsAsync($"is:pr is:open org:{_options.Owner} {qualifier}", cancellationToken).ConfigureAwait(false);
            set.AddRange(found.Where(pr => seen.Add(pr.ToString())));
        }

        return set;
    }

    private static SourceKey SourceOf(GitHubPullRequestRef pr) => SourceOf(pr.Owner, pr.Repository, pr.Number);

    // Every read names its PR in plain words, failing or not: the key says which PR it is.
    private SourcePoll Named(SourcePoll read) =>
        PrOf(read.Source) is { } pr
            ? read with { DisplayName = string.Create(CultureInfo.InvariantCulture, $"GitHub pull request {pr.Repository}#{pr.Number}") }
            : read;

    // The PR a source key of this owner names, or null for a key the feed did not write.
    // NOTE: the key holds the repository's name. After a rename or a transfer, the old key leaves the set, its last read by
    // the old name answers 404 (or follows GitHub's redirect) and closes it, and the PR comes back under a new key with no
    // watermark, so it is read from its start once more, as on Azure DevOps.
    private GitHubPullRequestRef? PrOf(SourceKey source)
    {
        if (!source.Value.StartsWith(SourcePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = source.Value[SourcePrefix.Length..].Split('/');
        return parts.Length == 3
            && string.Equals(parts[0], _options.Owner, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? new GitHubPullRequestRef(parts[0], parts[1], number)
                : null;
    }

    private async Task<SourcePoll?> ReadSinceAsync(
        GitHubApi api, string user, GitHubPullRequestRef pr, SourceKey source, Watermark watermark, bool leaving, CancellationToken cancellationToken)
    {
        if (Mark.Parse(watermark) is not { } mark)
        {
            return SourcePoll.Failed(source, SourceFailureKind.FormatNotUnderstood, $"The read position of pull request {pr} is not one loom wrote: {watermark}.");
        }

        // A closed PR that is not back in the set has had its last read.
        return leaving && mark.Closed ? null : await ReadAsync(api, user, pr, source, mark, leaving, cancellationToken).ConfigureAwait(false);
    }

    // What one PR holds since its watermark, or since its start when it has none; null when nothing changed.
    private async Task<SourcePoll?> ReadAsync(
        GitHubApi api, string user, GitHubPullRequestRef pr, SourceKey source, Mark? mark, bool leaving, CancellationToken cancellationToken)
    {
        PrRead read;
        try
        {
            read = await ReadPullRequestAsync(api, pr, mark?.Conversation, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubReadException ex) when (leaving && mark is not null && ex.Kind == SourceFailureKind.NotFound)
        {
            // Gone (deleted, its repository removed, or no longer reachable): there is nothing left to read.
            return SourcePoll.Ok(source, (mark with { Closed = true }).ToWatermark());
        }
        catch (GitHubReadException ex)
        {
            return SourcePoll.Failed(source, ex.Kind, ex.Message);
        }

        var description = Text(read.Pull.Body);
        var hash = Hash(description);
        var next = Mark.Of(mark, read, hash, leaving);

        // From its start, the description is sent; after a baseline that could not read the PR its hash is unknown, and
        // the first read records it without sending it.
        var sendDescription = !string.IsNullOrWhiteSpace(description)
            && (mark is null || (mark.DescriptionHash is not null && !string.Equals(mark.DescriptionHash, hash, StringComparison.Ordinal)));
        // Each read is filtered by its own position: the four calls that read a PR follow one another,
        // and a review submitted after the review comments were read is seen by the reviews' read, not by theirs.
        // NOTE: the comments of a pending review become visible when it is submitted, and may carry the times they were
        // drafted at. A comment drafted before another reviewer's later single
        // comment, already read, then falls behind the review comments' position and is never sent. A structural fix would
        // also take the comments whose review was submitted after the reviews' position. Not done: the drafted times
        // are not confirmed.
        var threads = Threads(read.ReviewComments).Where(t => t.Any(c => After(c.Updated, mark?.ReviewComments))).ToList();
        var conversation = ChangedConversation(read.Conversation, mark?.Conversation);
        var reviews = read.Reviews
            .Where(r => r.Submitted is { } submitted && After(submitted, mark?.Reviews) && !r.User.IsBot && !string.IsNullOrWhiteSpace(r.Body))
            .OrderBy(r => r.Submitted)
            .ThenBy(r => r.Id)
            .ToList();
        if (mark is not null && next == mark && !sendDescription && threads.Count == 0 && conversation.Count == 0 && reviews.Count == 0)
        {
            return null;
        }

        var excerpts = Excerpts(user, pr, read.Pull, sendDescription ? description : null, threads, conversation, reviews, mark);
        return SourcePoll.Ok(source, next.ToWatermark(), [.. excerpts]);
    }

    /// <summary>
    /// The four reads of a PR: the PR, every review comment, the conversation since <paramref name="since"/>, the
    /// conversation's own position (every comment when null), every review. The conversation is read again whole when it
    /// changed after <paramref name="since"/>, because the comments before the changed ones are sent with them as context
    /// and are older than the watermark.
    /// </summary>
    private static async Task<PrRead> ReadPullRequestAsync(
        GitHubApi api, GitHubPullRequestRef pr, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var pull = await api.PullRequestAsync(pr, cancellationToken).ConfigureAwait(false);
        var reviewComments = await api.ReviewCommentsAsync(pr, cancellationToken).ConfigureAwait(false);
        var conversation = await api.ConversationAsync(pr, since, cancellationToken).ConfigureAwait(false);
        var reviews = await api.ReviewsAsync(pr, cancellationToken).ConfigureAwait(false);
        if (since is { } last && conversation.Any(c => !c.User.IsBot && After(c.Updated, last)))
        {
            conversation = await api.ConversationAsync(pr, since: null, cancellationToken).ConfigureAwait(false);
        }

        return new PrRead(pull, reviewComments, conversation, reviews);
    }

    // Review comments grouped into threads (a first comment and its replies), bots' comments left out, each thread in the
    // order written, threads in the order they started.
    private static List<List<GitHubReviewComment>> Threads(IReadOnlyList<GitHubReviewComment> comments)
    {
        var byId = comments.ToDictionary(c => c.Id);
        return [.. comments
            .Where(c => !c.User.IsBot)
            .GroupBy(c => Root(c, byId))
            .Select(g => g.OrderBy(c => c.Created).ThenBy(c => c.Id).ToList())
            .OrderBy(t => t[0].Created)
            .ThenBy(t => t[0].Id)];
    }

    // GitHub points every reply at its thread's first comment; a chain is followed anyway, with a bound.
    private static long Root(GitHubReviewComment comment, Dictionary<long, GitHubReviewComment> byId)
    {
        var current = comment;
        for (var depth = 0; depth < byId.Count && current.InReplyTo is { } parent && byId.TryGetValue(parent, out var up); depth++)
        {
            current = up;
        }

        return current.InReplyTo ?? current.Id;
    }

    // The conversation comments changed after the watermark, with up to four comments before the first of them as
    // context; bots' comments left out. Empty when none changed.
    private static List<GitHubComment> ChangedConversation(IReadOnlyList<GitHubComment> conversation, DateTimeOffset? last)
    {
        var people = conversation.Where(c => !c.User.IsBot).OrderBy(c => c.Created).ThenBy(c => c.Id).ToList();
        var first = people.FindIndex(c => After(c.Updated, last));
        return first < 0
            ? []
            : [.. people.Skip(Math.Max(0, first - ContextComments)).Take(Math.Min(first, ContextComments)), .. people.Skip(first).Where(c => After(c.Updated, last))];
    }

    // The text cut between blocks at about the budget, the description first; a block over the budget goes alone. Each
    // block carries the comments and review bodies in it that name the user's login and were written after the latest
    // update its read had seen: comments sent again as a thread's or a conversation's
    // context, or edited, report nothing, and a PR read from its start (no mark) reports all of its own. A description is
    // not a comment.
    private IEnumerable<SourceExcerpt> Excerpts(
        string user,
        GitHubPullRequestRef pr,
        GitHubPullRequest pull,
        string? description,
        List<List<GitHubReviewComment>> threads,
        List<GitHubComment> conversation,
        List<GitHubReview> reviews,
        Mark? since)
    {
        // In each block, the comments and review bodies the user wrote, told by the user's login, as the text writes them,
        // so that the core can recognise a copy of a drafted message.
        bool Users(GitHubUser author) => string.Equals(author.Login, user, StringComparison.OrdinalIgnoreCase);
        ReportedMention? Mention(string kind, long id, GitHubUser author, DateTimeOffset written, string body, DateTimeOffset? seen) =>
            After(written, seen) && !Users(author) && GitHubMentions.Names(body, user)
                ? new ReportedMention(kind + "/" + id.ToString(CultureInfo.InvariantCulture), author.Login, written, Text(body))
                : null;

        var blocks = new List<(string Text, DateTimeOffset? Latest, IReadOnlyList<string> UserComments, IReadOnlyList<ReportedMention> Mentions)>();
        if (description is not null)
        {
            blocks.Add((GitHubPrTranscript.Description(description), null, [], []));
        }

        foreach (var thread in threads)
        {
            blocks.Add((
                GitHubPrTranscript.Thread(new GitHubTranscriptThread(
                    thread[0].Path, thread[0].Line, thread[0].StartLine, [.. thread.Select(c => Comment(c.Created, c.User, c.Body))])),
                thread.Max(c => c.Created),
                [.. thread.Where(c => Users(c.User)).Select(c => Text(c.Body))],
                [.. thread.Select(c => Mention("review-comment", c.Id, c.User, c.Created, c.Body, since?.ReviewComments)).OfType<ReportedMention>()]));
        }

        if (conversation.Count > 0)
        {
            blocks.Add((
                GitHubPrTranscript.Conversation([.. conversation.Select(c => Comment(c.Created, c.User, c.Body))]),
                conversation.Max(c => c.Created),
                [.. conversation.Where(c => Users(c.User)).Select(c => Text(c.Body))],
                [.. conversation.Select(c => Mention("issue-comment", c.Id, c.User, c.Created, c.Body, since?.Conversation)).OfType<ReportedMention>()]));
        }

        foreach (var review in reviews)
        {
            var submitted = review.Submitted!.Value;
            blocks.Add((
                GitHubPrTranscript.Review(new GitHubTranscriptReview(Local(submitted), review.User.Login, review.State, Text(review.Body))),
                submitted,
                Users(review.User) ? [Text(review.Body)] : [],
                Mention("review", review.Id, review.User, submitted, review.Body, since?.Reviews) is { } mention ? [mention] : []));
        }

        var pullRequest = GitHubWorkTracker.Resolved(
            _options.Owner, new GitHubItem(Loom.Core.Plans.ReferenceKind.PullRequest, pr.Owner, pr.Repository, pr.Number, pull.Title));

        // The user's login is named, since the text names people by login and the extraction knows the user by name.
        var context = string.Create(
            CultureInfo.InvariantCulture,
            $"Pull request {pr} '{pull.Title}', author {pull.Author}, the user (login {user}) is {(string.Equals(pull.Author, user, StringComparison.OrdinalIgnoreCase) ? "the author" : "the reviewer")}");

        // The repository is the excerpt's origin, so that a "#n" written in the PR is a PR or issue of that repository;
        // no branch, because the text was not written on one.
        var origin = new GitOrigin("https://github.com/" + pr.Owner + "/" + pr.Repository, Branch: null);
        var start = 0;
        while (start < blocks.Count)
        {
            var length = blocks[start].Text.Length;
            var end = start + 1;
            while (end < blocks.Count && length + GitHubPrTranscript.BlockSeparator.Length + blocks[end].Text.Length <= BudgetCharacters)
            {
                length += GitHubPrTranscript.BlockSeparator.Length + blocks[end].Text.Length;
                end++;
            }

            var part = blocks[start..end];

            // Dated by its latest comment, so that relative dates resolve; one holding only the description, by the poll.
            var at = part.Max(b => b.Latest) ?? _time.GetUtcNow();
            yield return new SourceExcerpt(
                SourceKind.PrReview,
                Local(at),
                context,
                GitHubPrTranscript.Join(part.Select(b => b.Text)),
                origin,
                pullRequest,
                [.. part.SelectMany(b => b.UserComments)],
                [.. part.SelectMany(b => b.Mentions)]);
            start = end;
        }
    }

    private GitHubTranscriptComment Comment(DateTimeOffset created, GitHubUser user, string body) => new(Local(created), user.Login, Text(body));

    private DateTimeOffset Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, _userZone);

    // Text as GitHub stores it, with LF line ends: a browser sends CRLF.
    private static string Text(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Hash(string description) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(description)));

    // NOTE: GitHub writes times to the second. A comment written in the same second as the latest update a poll saw, but
    // after that poll's read, is not after the watermark and is never read; accepted, as ADO's milliseconds are, because
    // a poll would have to fall inside that second.
    private static bool After(DateTimeOffset at, DateTimeOffset? last) => last is not { } watermark || at > watermark;

    // The latest update one read saw, compared as instants, from where that read stood: comments' updated_at, reviews'
    // submitted_at, bots' included, so that what a bot wrote is not looked at again.
    private static DateTimeOffset? Latest(DateTimeOffset? since, IEnumerable<DateTimeOffset> seen)
    {
        var latest = since;
        foreach (var at in seen)
        {
            if (latest is null || at > latest)
            {
                latest = at;
            }
        }

        return latest;
    }

    private sealed record PrRead(
        GitHubPullRequest Pull,
        IReadOnlyList<GitHubReviewComment> ReviewComments,
        IReadOnlyList<GitHubComment> Conversation,
        IReadOnlyList<GitHubReview> Reviews);

    /// <summary>
    /// A PR's watermark: the latest update each read saw, the review comments, the conversation and the reviews (null when
    /// that read had seen none), the SHA-256 of its description (null when a baseline could not read it), and whether it left
    /// the set and had its last read. One position per read: the reads follow one another, and one
    /// instant for all of them moves past what an earlier read could not yet see.
    /// </summary>
    private sealed record Mark(
        DateTimeOffset? ReviewComments, DateTimeOffset? Conversation, DateTimeOffset? Reviews, string? DescriptionHash, bool Closed)
    {
        /// <summary>
        /// The one position a watermark written before the three positions holds: the latest update of all three reads. Written
        /// beside them, so that an older daemon reading this watermark keeps a position and does not read every open
        /// PR again from its start; read only from a watermark that holds none of the three, as each read's position.
        /// </summary>
        public DateTimeOffset? LastUpdated => new[] { ReviewComments, Conversation, Reviews }.Max();

        // The mark after a read: each read's position moved to the latest update it saw.
        public static Mark Of(Mark? before, PrRead read, string descriptionHash, bool closed) => new(
            Latest(before?.ReviewComments, read.ReviewComments.Select(c => c.Updated)),
            Latest(before?.Conversation, read.Conversation.Select(c => c.Updated)),
            Latest(before?.Reviews, read.Reviews.Where(r => r.Submitted is not null).Select(r => r.Submitted!.Value)),
            descriptionHash,
            closed);

        public static Mark? Parse(Watermark watermark)
        {
            try
            {
                using var document = JsonDocument.Parse(watermark.Value);
                var root = document.RootElement;
                if (root.Deserialize<Mark>(WatermarkJson) is not { } mark)
                {
                    return null;
                }

                // Written before the three positions: one position, read as each read's.
                var before = !PositionNames.Any(name => root.TryGetProperty(name, out _));
                return before && root.TryGetProperty("lastUpdated", out var one) && one.ValueKind == JsonValueKind.String
                    && one.TryGetDateTimeOffset(out var at)
                        ? mark with { ReviewComments = at, Conversation = at, Reviews = at }
                        : mark;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public Watermark ToWatermark() => new(JsonSerializer.Serialize(this, WatermarkJson));
    }
}
