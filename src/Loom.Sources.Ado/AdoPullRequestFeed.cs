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
/// Azure DevOps pull request reviews as a source: the threads and the description
/// of every active PR of the organisation, in any project, that the user created or on which the user is a reviewer in
/// person. Each PR is one source, <c>ado-pr:&lt;org&gt;/&lt;project&gt;/&lt;repo&gt;/&lt;id&gt;</c>, whose watermark is
/// the latest thread update seen, the hash of the description, and whether the PR has left the set.
/// </summary>
/// <remarks>
/// Only <c>GET</c> calls, with the PAT as Basic authentication and an empty user name. A changed thread is sent whole,
/// written by <see cref="PrThreadTranscript"/>; system comments, deleted comments and deleted threads never reach the
/// text. A PR that leaves the set is read once more by id, then never again.
/// </remarks>
public sealed class AdoPullRequestFeed : ISourceFeed
{
    /// <summary>The prefix of every source key of this feed.</summary>
    public const string SourcePrefix = "ado-pr:";

    /// <summary>The size an excerpt is cut at, in estimated tokens, between threads (as for sessions).</summary>
    public const int ExcerptTokenBudget = 8000;

    /// <summary>
    /// The token estimate: characters of the rendered excerpt divided by this. A size limit, not a billing figure, so the
    /// usual rough figure for English is enough.
    /// </summary>
    public const int CharactersPerToken = 4;

    /// <summary>How many pull requests one page of a listing asks for (<c>$top</c>).</summary>
    public const int PageSize = 100;

    /// <summary>
    /// The longest <c>Retry-After</c> a read waits for before its one retry. A longer one is not waited for: the source is
    /// <see cref="SourceFailureKind.Unreachable"/> and the next poll is the retry.
    /// </summary>
    public static readonly TimeSpan LongestRetryAfter = TimeSpan.FromMinutes(1);

    private const int BudgetCharacters = ExcerptTokenBudget * CharactersPerToken;

    private static readonly JsonSerializerOptions WatermarkJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly AdoPullRequestOptions _options;
    private readonly Func<HttpClient> _http;
    private readonly TimeProvider _time;

    /// <param name="options">The organisation, the PAT and the user's zone.</param>
    /// <param name="http">Gives the client of one poll: the host's named client, a test's fake handler.</param>
    /// <param name="time">The clock of the poll, and of the wait before a retry.</param>
    public AdoPullRequestFeed(AdoPullRequestOptions options, Func<HttpClient> http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _http = http;
        _time = time;
    }

    /// <summary>The feed's name, <c>ado-prs</c>.</summary>
    public SourceKey Name { get; } = new("ado-prs");

    /// <summary>The feed in plain words, "Azure DevOps pull requests".</summary>
    public string DisplayName => "Azure DevOps pull requests";

    /// <summary>The page of a PR this feed reports, from its key; null for a key it did not write.</summary>
    public string? WebUrl(SourceKey source) =>
        PrOf(source) is { } pr ? AdoPages.PullRequest(_options.Organization, pr.Project, pr.Repository, pr.Id) : null;

    /// <summary>The folder of a PR this feed reports: its repository; null for a key it did not write.</summary>
    public string? Folder(SourceKey source, string context) => PrOf(source)?.Repository;

    /// <summary>The source key of a pull request, from the names ADO gives its project and repository.</summary>
    public static SourceKey SourceOf(string organization, string project, string repository, int pullRequestId) =>
        new(SourcePrefix + organization + "/" + project + "/" + repository + "/" + pullRequestId.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Every PR in the set, read from its watermark, or from its start when it has none; then every PR that left the set
    /// since the last poll, read once more by id and closed.
    /// </summary>
    /// <remarks>The references of open plans are the work item feed's concern: this feed ignores them.</remarks>
    public async Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(since);
        if (string.IsNullOrEmpty(_options.Pat))
        {
            return NotAvailable();
        }

        using var client = _http();
        var api = new AdoApi(client, _options, _time);
        AdoIdentity user;
        IReadOnlyList<PrRef> set;
        try
        {
            user = await api.UserAsync(cancellationToken).ConfigureAwait(false);
            set = await api.ActivePullRequestsAsync(user, cancellationToken).ConfigureAwait(false);
        }
        catch (AdoReadException ex)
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

        // A PR that left the set (completed, abandoned, the user removed) still has its watermark here: it is read once
        // more, because follow-ups are often written when a PR is completed, and then closed. A closed PR is not read.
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
    /// Every PR in the set at its current threads and description, with no excerpt: reading starts from the first poll.
    /// A PR whose read fails is placed at the baseline's time with its description unknown, so that only
    /// its threads updated afterwards are read; only a failure to learn which PRs to read fails the whole baseline, and
    /// the core asks again.
    /// </summary>
    public async Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_options.Pat))
        {
            return NotAvailable();
        }

        var now = _time.GetUtcNow();
        using var client = _http();
        var api = new AdoApi(client, _options, _time);
        IReadOnlyList<PrRef> set;
        try
        {
            set = await api.ActivePullRequestsAsync(await api.UserAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
        catch (AdoReadException ex)
        {
            return FeedPoll.Failed(ex.Kind, ex.Message);
        }

        var answers = new List<SourcePoll>();
        foreach (var pr in set)
        {
            Mark mark;
            try
            {
                var read = await api.PullRequestAsync(pr, cancellationToken).ConfigureAwait(false);
                var threads = await api.ThreadsAsync(pr, cancellationToken).ConfigureAwait(false);
                mark = new Mark(Latest(null, threads), Hash(Text(read.Description)), Closed: false);
            }
            catch (AdoReadException)
            {
                // Placed at the baseline's time rather than left without a watermark, which would have the next poll read
                // it from its start; its description is unknown until its first read, which records it unsent.
                mark = new Mark(now, DescriptionHash: null, Closed: false);
            }

            answers.Add(SourcePoll.Ok(SourceOf(pr), mark.ToWatermark()));
        }

        return FeedPoll.Ok([.. answers.Select(Named)]);
    }

    private FeedPoll NotAvailable() => FeedPoll.Failed(
        SourceFailureKind.NotAvailable,
        $"No Azure DevOps PAT: set AdoPat in secrets.json to a token scoped to the organisation {_options.Organization} with Code (Read).");

    private SourceKey SourceOf(PrRef pr) => SourceOf(_options.Organization, pr.Project, pr.Repository, pr.Id);

    // The PR a source key of this organisation names, or null for a key the feed did not write.
    // NOTE: the key holds the names of the project and repository, not their ids. After a rename, the old key
    // leaves the set, its last read by the old names answers 404 and closes it, and the PR comes back under a new key with
    // no watermark, so it is read from its start once more.
    private PrRef? PrOf(SourceKey source)
    {
        if (!source.Value.StartsWith(SourcePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = source.Value[SourcePrefix.Length..].Split('/');
        return parts.Length == 4
            && string.Equals(parts[0], _options.Organization, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? new PrRef(parts[1], parts[2], id)
                : null;
    }

    // Every read names its PR in plain words, failing or not: the key says which PR it is.
    private SourcePoll Named(SourcePoll read) =>
        PrOf(read.Source) is { } pr ? read with { DisplayName = $"Azure DevOps pull request {pr.Id.ToString(CultureInfo.InvariantCulture)}" } : read;

    private async Task<SourcePoll?> ReadSinceAsync(
        AdoApi api, AdoIdentity user, PrRef pr, SourceKey source, Watermark watermark, bool leaving, CancellationToken cancellationToken)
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
        AdoApi api, AdoIdentity user, PrRef pr, SourceKey source, Mark? mark, bool leaving, CancellationToken cancellationToken)
    {
        AdoPullRequest read;
        IReadOnlyList<AdoThread> threads;
        try
        {
            read = await api.PullRequestAsync(pr, cancellationToken).ConfigureAwait(false);
            threads = await api.ThreadsAsync(pr, cancellationToken).ConfigureAwait(false);
        }
        catch (AdoReadException ex) when (leaving && mark is not null && ex.Kind == SourceFailureKind.NotFound)
        {
            // Gone (deleted, or its repository removed): there is nothing left to read.
            return SourcePoll.Ok(source, (mark with { Closed = true }).ToWatermark());
        }
        catch (AdoReadException ex)
        {
            return SourcePoll.Failed(source, ex.Kind, ex.Message);
        }

        var description = Text(read.Description);
        var hash = Hash(description);
        var next = new Mark(Latest(mark?.LastUpdated, threads), hash, leaving);

        // From its start, the description is sent; after a baseline that could not read the PR its hash is unknown, and
        // the first read records it without sending it.
        var sendDescription = !string.IsNullOrWhiteSpace(description)
            && (mark is null || (mark.DescriptionHash is not null && !string.Equals(mark.DescriptionHash, hash, StringComparison.Ordinal)));
        var changed = threads
            .Where(t => !t.IsDeleted && t.Comments.Count > 0 && (mark?.LastUpdated is not { } last || t.LastUpdated > last))
            .ToList();
        if (mark is not null && next == mark && !sendDescription && changed.Count == 0)
        {
            return null;
        }

        var excerpts = Excerpts(user, pr, read, threads, sendDescription ? description : null, changed, mark?.LastUpdated);
        return SourcePoll.Ok(source, next.ToWatermark(), [.. excerpts]);
    }

    // The text cut between blocks at about the budget, the description first; a block over the budget goes alone. Each
    // block carries the comments in it that name the user in person and were written after the watermark's latest update:
    // a thread sent again whole, or with an edited comment, reports none of its old
    // ones, and a PR read from its start reports all of its own. A description is not a comment.
    private IEnumerable<SourceExcerpt> Excerpts(
        AdoIdentity user,
        PrRef pr,
        AdoPullRequest read,
        IReadOnlyList<AdoThread> threads,
        string? description,
        IReadOnlyList<AdoThread> changed,
        DateTimeOffset? since)
    {
        var people = People(user, read, threads);
        var blocks = new List<(string Text, DateTimeOffset? Latest, IReadOnlyList<string> UserComments, IReadOnlyList<ReportedMention> Mentions)>();
        if (description is not null)
        {
            blocks.Add((PrThreadTranscript.Description(Mentions(description, people)), null, [], []));
        }

        foreach (var thread in changed)
        {
            var comments = thread.Comments.Select(c => (c.Id, c.Author, c.Published, Raw: c.Content, Text: Mentions(Text(c.Content), people))).ToList();
            blocks.Add((
                PrThreadTranscript.Thread(new PrTranscriptThread(
                    thread.Status,
                    thread.File,
                    thread.Line,
                    thread.EndLine,
                    [.. comments.Select(c => new PrTranscriptComment(TimeZoneInfo.ConvertTime(c.Published, _options.UserZone), c.Author.DisplayName, c.Text))])),
                thread.Comments.Max(c => c.Published),
                [.. comments.Where(c => Same(c.Author.Id, user.Id)).Select(c => c.Text)],
                [
                    .. comments
                        .Where(c => (since is not { } last || c.Published > last) && !Same(c.Author.Id, user.Id) && NamesUser(c.Raw, user))
                        .Select(c => new ReportedMention(
                            string.Create(CultureInfo.InvariantCulture, $"{thread.Id}/{c.Id}"), c.Author.DisplayName, c.Published, c.Text)),
                ]));
        }

        // The PR as the work tracker resolves it, and in each excerpt the comments the user wrote, told by the user's id, as
        // the text writes them, so that the core can recognise a copy of a drafted message.
        var pullRequest = AdoWorkTracker.Resolved(
            _options.Organization, new AdoWorkReference(ReferenceKind.PullRequest, pr.Project, pr.Repository, pr.Id, read.Title));

        var context = string.Create(
            CultureInfo.InvariantCulture,
            $"Pull request {pr.Id} '{read.Title}' in {pr.Project}/{pr.Repository}, author {read.Author.DisplayName}, the user is {(Same(read.Author.Id, user.Id) ? "author" : "reviewer")}");
        var start = 0;
        while (start < blocks.Count)
        {
            var length = blocks[start].Text.Length;
            var end = start + 1;
            while (end < blocks.Count && length + PrThreadTranscript.BlockSeparator.Length + blocks[end].Text.Length <= BudgetCharacters)
            {
                length += PrThreadTranscript.BlockSeparator.Length + blocks[end].Text.Length;
                end++;
            }

            var part = blocks[start..end];

            // Dated by its latest comment, so that relative dates resolve; one holding only the description, by the poll.
            var at = part.Max(b => b.Latest) ?? _time.GetUtcNow();
            yield return new SourceExcerpt(
                SourceKind.PrReview,
                TimeZoneInfo.ConvertTime(at, _options.UserZone),
                context,
                PrThreadTranscript.Join(part.Select(b => b.Text)),
                Item: pullRequest,
                UserComments: [.. part.SelectMany(b => b.UserComments)],
                Mentions: [.. part.SelectMany(b => b.Mentions)]);
            start = end;
        }
    }

    // Everyone the PR knows, by id: a mention of one of them is written with the name.
    private static Dictionary<string, string> People(AdoIdentity user, AdoPullRequest read, IReadOnlyList<AdoThread> threads) =>
        AdoPeople.Directory(new[] { user, read.Author }.Concat(read.Reviewers).Concat(threads.SelectMany(t => t.Comments).Select(c => c.Author)));

    // ADO stores a mention as @<id>; one of a person the PR knows is written @<display name>, any other as stored.
    private static string Mentions(string text, Dictionary<string, string> people) => AdoPeople.Named(text, people);

    // A comment names the user in person when ADO stores a mention of the user's own id, compared ignoring case (ADO writes
    // some in upper case); a group is mentioned by its own id, and the user's name as plain text is no mention.
    private static bool NamesUser(string content, AdoIdentity user) =>
        user.Id.Length > 0 && AdoPeople.Mentioned(content).Any(id => Same(id, user.Id));

    // Text as ADO stores it, with LF line ends.
    private static string Text(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Hash(string description) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(description)));

    // The latest thread update seen, compared as instants (ADO writes zero to three decimals).
    private static DateTimeOffset? Latest(DateTimeOffset? since, IReadOnlyList<AdoThread> threads)
    {
        var latest = since;
        foreach (var thread in threads)
        {
            if (latest is null || thread.LastUpdated > latest)
            {
                latest = thread.LastUpdated;
            }
        }

        return latest;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A PR's watermark: the latest thread update seen (null when it had no thread), the SHA-256 of its description (null
    /// when a baseline could not read it), and whether it left the set and had its last read.
    /// </summary>
    private sealed record Mark(DateTimeOffset? LastUpdated, string? DescriptionHash, bool Closed)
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

/// <summary>What the PR feed reads and how it writes it.</summary>
/// <param name="Organization">The Azure DevOps organisation's name; configuration key <c>Sources:Ado:Organization</c>.</param>
/// <param name="Pat">
/// The personal access token, <c>AdoPat</c> in <c>secrets.json</c>; null or empty when it is not configured, and then
/// every read answers <see cref="SourceFailureKind.NotAvailable"/>. Never logged, stored or written into a message.
/// </param>
/// <param name="UserZone">The user's time zone, in which each comment's time is written.</param>
public sealed record AdoPullRequestOptions(string Organization, string? Pat, TimeZoneInfo UserZone)
{
    // The PAT stays out of logs and messages that print the options.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Organization = ").Append(Organization)
            .Append(", Pat = ").Append(string.IsNullOrEmpty(Pat) ? "(none)" : "***")
            .Append(", UserZone = ").Append(UserZone.Id);
        return true;
    }
}
