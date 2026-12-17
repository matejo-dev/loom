using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Sources.GitHub;

/// <summary>
/// The work tracker over one GitHub owner, an organisation or a user account: its tracker id <c>github:{owner}</c>, whether a remote is a repository of the
/// owner, the reference forms it claims, and the lookups of a number in a repository and of the open PR from a branch.
/// Only <c>GET</c> calls; a number GitHub does not have is "not found" only when its repository can be read, and every
/// other failure is "could not ask".
/// </summary>
/// <remarks>
/// The forms it claims: anywhere, a GitHub URL of an issue or PR of the owner, or <c>owner/repo#n</c>; at an origin in
/// one of the owner's repositories, a text with exactly one number written <c>#n</c>, <c>PR n</c>, <c>PR #n</c> or
/// <c>pull request n</c>; and there, with a branch, a PR named without a number. A claim's key is
/// <c>n {owner}/{repo} {n}</c> or <c>branch {owner}/{repo} {branch}</c>, owner and repository in lower case, because
/// GitHub's names ignore case and equal claims are looked up once.
/// </remarks>
public sealed partial class GitHubWorkTracker : IWorkTracker
{
    private const string NumberKey = "n";
    private const string BranchKey = "branch";

    // The one state an issue can reach.
    private const string Closed = "closed";

    private readonly GitHubOptions _options;
    private readonly Func<HttpClient> _http;
    private readonly TimeProvider _time;

    /// <param name="options">The owner and its token.</param>
    /// <param name="http">Gives the client of one lookup: the host's named client, a test's fake handler.</param>
    /// <param name="time">The clock of the wait before a retry.</param>
    public GitHubWorkTracker(GitHubOptions options, Func<HttpClient> http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _http = http;
        _time = time;
    }

    public string Id => IdOf(_options.Owner);

    /// <summary>The tracker in plain words, "GitHub (&lt;owner&gt;)".</summary>
    public string DisplayName => $"GitHub ({_options.Owner})";

    /// <summary>False: a lookup is an HTTP request.</summary>
    public bool LookupsCostARun => false;

    public bool Tracks(string remoteUrl) => Repository(remoteUrl) is not null;

    /// <summary>The page of a PR or an issue this tracker resolved, from its locator.</summary>
    public string? WebUrl(ResolvedReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var item = ItemAt(reference.Locator);
        return reference.Kind == ReferenceKind.PullRequest ? GitHubPages.PullRequest(item) : GitHubPages.Issue(item);
    }

    public WorkClaim? Claim(string text, GitOrigin? origin)
    {
        ArgumentNullException.ThrowIfNull(text);

        // A URL or owner/repo#n names its repository itself, wherever it is written. A text naming another owner's item,
        // or two different items, is not this tracker's to look up.
        var named = NamedItems(text).Distinct().ToList();
        if (named.Count > 0)
        {
            return named is [var only] && Ours(only.Owner) ? ByNumber(only.Owner, only.Repository, only.Number) : null;
        }

        // "#14", "PR 12" and the branch name a PR or issue of the repository the text was written in, and only there.
        if (origin is null || Repository(origin.RemoteUrl) is not { } repository)
        {
            return null;
        }

        if (ReferenceText.HoldsOneNumber(text))
        {
            var number = PullRequestByNumber().Match(text) is { Success: true } pr ? pr
                : NumberSign().Match(text) is { Success: true } sign ? sign
                : null;
            return number is not null && Parse(number.Groups["n"].Value) is { } n ? ByNumber(repository.Owner, repository.Name, n) : null;
        }

        return ReferenceText.NamesPullRequestWithoutNumber(text) && origin.Branch is { Length: > 0 } branch
            ? new WorkClaim($"{BranchKey} {Lower(repository.Owner)}/{Lower(repository.Name)} {branch}")
            : null;
    }

    public async Task<WorkLookup> LookUpAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        Func<GitHubApi, Task<IReadOnlyList<GitHubItem>>> lookup = claim.Key.Split(' ', 3) switch
        {
            [NumberKey, var where, var n] when where.Split('/') is [var owner, var repository] =>
                async api => await api.ItemAsync(owner, repository, Parse(n) ?? 0, cancellationToken).ConfigureAwait(false) is { } item ? [item] : [],
            [BranchKey, var where, var branch] when where.Split('/') is [var owner, var repository] =>
                api => api.OpenPullRequestsFromBranchAsync(owner, repository, branch, cancellationToken),
            _ => throw new ArgumentException($"'{claim.Key}' is not a claim of the GitHub tracker.", nameof(claim)),
        };

        if (string.IsNullOrEmpty(_options.Token))
        {
            return WorkLookup.CouldNotAsk($"No GitHub token for {_options.Owner} (GitHubTokens:{_options.Owner} in secrets.json): references are not looked up.");
        }

        using var client = _http();
        try
        {
            var found = await lookup(new GitHubApi(client, _options, _time)).ConfigureAwait(false);
            return new WorkLookup([.. found.Select(Resolved)], null);
        }
        catch (GitHubReadException ex)
        {
            // A 404 that reaches here is the repository's own: the token does not reach it, or it does not exist.
            return WorkLookup.CouldNotAsk(ex.Message);
        }
    }

    /// <summary>
    /// An issue can only close: its one state is <c>closed</c>, of the Completed category,
    /// answered with no call, so a step waiting on an issue waits on its closing and a binding can name no other state.
    /// </summary>
    public Task<StatesLookup> StatesAsync(ResolvedReference workItem, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        return Task.FromResult(StatesLookup.Of(new WorkItemTypeState(Closed, "Completed")));
    }

    /// <summary>
    /// The poll's read of the watched PRs and issues, one call per PR or issue
    /// however many items name it. A PR merged is completed; closed without merging, it blocks the steps waiting on it. An
    /// issue closed as completed, or with no reason recorded, has reached <c>closed</c>; closed for any other reason, it
    /// blocks with that reason. Open, a PR or an issue blocks nothing, and not found in a repository the token reads blocks.
    /// Any other failure, a repository the token does not reach included, fails the whole read.
    /// </summary>
    public async Task<WatchedRead> ReadWatchedAsync(IReadOnlyList<WatchedItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (string.IsNullOrEmpty(_options.Token))
        {
            return WatchedRead.CouldNotAsk(
                SourceFailureKind.NotAvailable,
                $"No GitHub token for {_options.Owner} (GitHubTokens:{_options.Owner} in secrets.json): the PRs plans wait on are not read.");
        }

        using var client = _http();
        var api = new GitHubApi(client, _options, _time);
        try
        {
            var read = new Dictionary<string, WatchedItemState>(StringComparer.Ordinal);
            var answers = new List<WatchedItemState>(items.Count);
            foreach (var item in items)
            {
                if (!read.TryGetValue(item.Locator, out var state))
                {
                    state = item.Kind == ReferenceKind.PullRequest
                        ? await PullRequestAsync(api, item.Locator, cancellationToken).ConfigureAwait(false)
                        : await IssueAsync(api, item.Locator, cancellationToken).ConfigureAwait(false);
                    read[item.Locator] = state;
                }

                answers.Add(state);
            }

            return new WatchedRead(answers, null);
        }
        catch (GitHubReadException ex)
        {
            return WatchedRead.CouldNotAsk(ex.Kind, ex.Message);
        }
    }

    private static async Task<WatchedItemState> PullRequestAsync(GitHubApi api, string locator, CancellationToken cancellationToken)
    {
        var pr = ItemAt(locator);
        return await api.PullRequestStateAsync(pr, cancellationToken).ConfigureAwait(false) switch
        {
            null => new WatchedItemState(false, [], $"{pr} was not found", null),
            (_, true) => new WatchedItemState(true, [], null, null),
            ("closed", false) => new WatchedItemState(false, [], $"{pr} was closed without merging", null),
            _ => new WatchedItemState(false, [], null, null),
        };
    }

    // An issue closed as completed has reached its one state; closed with no state_reason, it was closed before GitHub
    // recorded reasons, when closing meant completed; any other reason blocks with that reason.
    private static async Task<WatchedItemState> IssueAsync(GitHubApi api, string locator, CancellationToken cancellationToken)
    {
        var issue = ItemAt(locator);
        return await api.IssueStateAsync(issue, cancellationToken).ConfigureAwait(false) switch
        {
            null => new WatchedItemState(false, [], $"{issue} was not found", null),
            ("closed", null or "completed") => new WatchedItemState(false, [Closed], null, null),
            ("closed", var reason) => new WatchedItemState(false, [], $"{issue} was closed as {reason}", null),
            _ => new WatchedItemState(false, [], null, null),
        };
    }

    // The locator {"owner":…,"repository":…,"number":…} of a PR or an issue, as Resolved writes it.
    private static GitHubPullRequestRef ItemAt(string locator)
    {
        using var json = JsonDocument.Parse(locator);
        var root = json.RootElement;
        return new GitHubPullRequestRef(root.GetProperty("owner").GetString()!, root.GetProperty("repository").GetString()!, root.GetProperty("number").GetInt32());
    }

    private bool Ours(string owner) => string.Equals(owner, _options.Owner, StringComparison.OrdinalIgnoreCase);

    private static WorkClaim ByNumber(string owner, string repository, int number) =>
        new(string.Create(CultureInfo.InvariantCulture, $"{NumberKey} {Lower(owner)}/{Lower(repository)} {number}"));

    private static string Lower(string name) => name.ToLowerInvariant();

    private static int? Parse(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static IEnumerable<(string Owner, string Repository, int Number)> NamedItems(string text) =>
        GitHubUrl().Matches(text).Concat(OwnerRepositoryNumber().Matches(text))
            .Select(m => (Owner: m.Groups["owner"].Value, Repository: m.Groups["repo"].Value, Number: Parse(m.Groups["n"].Value)))
            .Where(x => x.Number is not null)
            .Select(x => (Lower(x.Owner), Lower(x.Repository), x.Number!.Value));

    /// <summary>The tracker id of an owner, <c>github:{owner}</c>.</summary>
    internal static string IdOf(string owner) => "github:" + owner;

    /// <summary>
    /// A PR or issue as the tracker of <paramref name="owner"/> resolves it, whichever route found it: the PR feed names the
    /// PR an excerpt is on with it, so that it equals what a lookup of the same PR answers.
    /// </summary>
    internal static ResolvedReference Resolved(string owner, GitHubItem found) => new(
        IdOf(owner),
        found.Kind,
        Locator(found),
        string.Create(CultureInfo.InvariantCulture, $"{found.Owner}/{found.Repository}#{found.Number}"),
        found.Title);

    private ResolvedReference Resolved(GitHubItem found) => Resolved(_options.Owner, found);

    // The locator: compact JSON, keys in the order owner, repository, number, names as GitHub spells them.
    private static string Locator(GitHubItem found)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("owner", found.Owner);
            json.WriteString("repository", found.Repository);
            json.WriteNumber("number", found.Number);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    // The URL forms GitHub gives for cloning a repository: HTTPS, with or without a user name, and SSH in both spellings;
    // with or without ".git". The owner is compared ignoring case.
    private GitHubRepository? Repository(string remoteUrl)
    {
        ArgumentNullException.ThrowIfNull(remoteUrl);
        var match = RemoteUrl().Match(remoteUrl.Trim());
        return match.Success && Ours(match.Groups["owner"].Value)
            ? new GitHubRepository(match.Groups["owner"].Value, match.Groups["repo"].Value)
            : null;
    }

    [GeneratedRegex(
        """
        ^(?:https://(?:[^@/]+@)?github\.com/|git@github\.com:|ssh://git@github\.com/)
        (?<owner>[A-Za-z0-9-]+)/(?<repo>[A-Za-z0-9._-]+?)(?:\.git)?/?$
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace | RegexOptions.ExplicitCapture)]
    private static partial Regex RemoteUrl();

    [GeneratedRegex(
        @"https?://(?:www\.)?github\.com/(?<owner>[A-Za-z0-9-]+)/(?<repo>[A-Za-z0-9._-]+)/(?:issues|pull)/(?<n>[0-9]+)(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex GitHubUrl();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}./:_-])(?<owner>[A-Za-z0-9-]+)/(?<repo>[A-Za-z0-9._-]+)#(?<n>[0-9]+)(?![\p{L}\p{N}])",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex OwnerRepositoryNumber();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:pr|pull\s+request)\s*#?\s*(?<n>[0-9]+)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex PullRequestByNumber();

    [GeneratedRegex(@"(?<![\p{L}\p{N}/])#(?<n>[0-9]+)(?![\p{L}\p{N}])", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex NumberSign();

    private sealed record GitHubRepository(string Owner, string Name);
}
