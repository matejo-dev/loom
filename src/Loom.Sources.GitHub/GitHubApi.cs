using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Sources.GitHub;

/// <summary>
/// The read calls of loom's GitHub adapter, on one <see cref="HttpClient"/>: every request a
/// <c>GET</c> on <c>api.github.com</c> with the token as a bearer token and the pinned API version, every answer parsed
/// into the few fields loom reads, every failure turned into a <see cref="GitHubReadException"/> of its own kinds.
/// </summary>
internal sealed class GitHubApi
{
    /// <summary>The REST API version loom is written against.</summary>
    public const string ApiVersion = "2022-11-28";

    /// <summary>The longest wait loom accepts before a retry; a longer one is left to the next poll.</summary>
    public static readonly TimeSpan LongestRetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>How many items one page of a list asks for (<c>per_page</c>), GitHub's largest.</summary>
    public const int PageSize = 100;

    // GitHub serves only the first 1,000 results of a search.
    private const int SearchPageLimit = 1000 / PageSize;

    /// <summary>The login GitHub shows for a deleted account, whose comments come back with a null <c>user</c>.</summary>
    public const string GhostLogin = "ghost";

    private static readonly Uri Api = new("https://api.github.com/");

    private readonly HttpClient _client;
    private readonly GitHubOptions _options;
    private readonly TimeProvider _time;

    public GitHubApi(HttpClient client, GitHubOptions options, TimeProvider time)
    {
        _client = client;
        _options = options;
        _time = time;
    }

    /// <summary>The issue or PR numbered <paramref name="number"/> in a repository; null when the repository has none.</summary>
    /// <exception cref="GitHubReadException">The repository cannot be read, or GitHub could not be asked.</exception>
    public async Task<GitHubItem?> ItemAsync(string owner, string repository, int number, CancellationToken cancellationToken)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"{owner}/{repository}#{number}");
        try
        {
            using var json = await GetAsync(Repo(owner, repository, string.Create(CultureInfo.InvariantCulture, $"/issues/{number}")), what, cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            var (spelledOwner, spelledRepository) = FromApiUrl(Json.String(root, "repository_url", what), what);
            var kind = root.TryGetProperty("pull_request", out var pr) && pr.ValueKind == JsonValueKind.Object
                ? ReferenceKind.PullRequest
                : ReferenceKind.WorkItem;
            return new GitHubItem(kind, spelledOwner, spelledRepository, Json.Int(root, "number", what), Json.String(root, "title", what));
        }
        catch (GitHubReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
        {
            // A 404 is also GitHub's answer for a repository the token does not reach: only a readable repository makes
            // it "no such number".
            using var _ = await GetAsync(Repo(owner, repository, ""), owner + "/" + repository, cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// The state of a PR: <c>open</c> or <c>closed</c>, and whether it was merged (<c>merged_at</c>
    /// set); null when its repository, which the token reads, has no such PR.
    /// </summary>
    /// <exception cref="GitHubReadException">The repository cannot be read, or GitHub could not be asked.</exception>
    public async Task<(string State, bool Merged)?> PullRequestStateAsync(GitHubPullRequestRef pr, CancellationToken cancellationToken)
    {
        var what = "pull request " + pr;
        try
        {
            using var json = await GetAsync(Pull(pr, ""), what, cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            return (Json.String(root, "state", what), Json.OptionalString(root, "merged_at", what) is not null);
        }
        catch (GitHubReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
        {
            // As for a lookup: only a readable repository makes a 404 "no such PR".
            using var _ = await GetAsync(Repo(pr.Owner, pr.Repository, ""), pr.Owner + "/" + pr.Repository, cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// The state of an issue: <c>open</c> or <c>closed</c>, and its <c>state_reason</c>
    /// (null when GitHub recorded none); null when its repository, which the token reads, has no such issue.
    /// </summary>
    /// <exception cref="GitHubReadException">The repository cannot be read, or GitHub could not be asked.</exception>
    public async Task<(string State, string? Reason)?> IssueStateAsync(GitHubPullRequestRef issue, CancellationToken cancellationToken)
    {
        var what = "issue " + issue;
        try
        {
            using var json = await GetAsync(Repo(issue.Owner, issue.Repository, string.Create(CultureInfo.InvariantCulture, $"/issues/{issue.Number}")), what, cancellationToken)
                .ConfigureAwait(false);
            var root = json.RootElement;
            return (Json.String(root, "state", what), Json.OptionalString(root, "state_reason", what));
        }
        catch (GitHubReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
        {
            using var _ = await GetAsync(Repo(issue.Owner, issue.Repository, ""), issue.Owner + "/" + issue.Repository, cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>The open PRs whose head is <paramref name="branch"/> of the repository itself.</summary>
    public async Task<IReadOnlyList<GitHubItem>> OpenPullRequestsFromBranchAsync(
        string owner, string repository, string branch, CancellationToken cancellationToken)
    {
        var what = $"the open PRs of {owner}/{repository} from {branch}";
        var query = "?head=" + Uri.EscapeDataString(owner + ":" + branch) + "&state=open&per_page=100";
        using var json = await GetAsync(Repo(owner, repository, "/pulls" + query), what, cancellationToken).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw Json.NotUnderstood(what);
        }

        return [.. json.RootElement.EnumerateArray().Select(pr =>
        {
            var baseRepository = Json.Object(Json.Object(pr, "base", what), "repo", what);
            return new GitHubItem(
                ReferenceKind.PullRequest,
                Json.String(Json.Object(baseRepository, "owner", what), "login", what),
                Json.String(baseRepository, "name", what),
                Json.Int(pr, "number", what),
                Json.String(pr, "title", what));
        })];
    }

    /// <summary>The login of the user the token belongs to (<c>GET /user</c>).</summary>
    public async Task<string> UserLoginAsync(CancellationToken cancellationToken)
    {
        const string what = "the user the token belongs to";
        using var json = await GetAsync(new Uri(Api, "user"), what, cancellationToken).ConfigureAwait(false);
        return Json.String(json.RootElement, "login", what);
    }

    /// <summary>
    /// Up to 1,000 PRs an issue search finds (<c>GET /search/issues?q=</c>), most recently updated first, with owner and
    /// repository spelled as GitHub stores them.
    /// </summary>
    public Task<IReadOnlyList<GitHubPullRequestRef>> SearchPullRequestsAsync(string query, CancellationToken cancellationToken)
    {
        var what = $"the search '{query}'";
        return PagesAsync(
            Search(query),
            what,
            root => Json.Array(root, "items", what),
            item =>
            {
                var (owner, repository) = FromApiUrl(Json.String(item, "repository_url", what), what);
                return new GitHubPullRequestRef(owner, repository, Json.Int(item, "number", what));
            },
            cancellationToken,
            SearchPageLimit);
    }

    /// <summary>
    /// Up to 1,000 items an issue search finds (<c>GET /search/issues?q=</c>), most recently updated first. An item GitHub
    /// marks as a pull request is left out.
    /// </summary>
    public async Task<IReadOnlyList<GitHubIssue>> SearchIssuesAsync(string query, CancellationToken cancellationToken)
    {
        var what = $"the search '{query}'";
        var found = await PagesAsync(
            Search(query),
            what,
            root => Json.Array(root, "items", what),
            item => Issue(item, what),
            cancellationToken,
            SearchPageLimit).ConfigureAwait(false);
        return [.. found.Where(i => !i.IsPullRequest)];
    }

    private static Uri Search(string query) =>
        new(Api, "search/issues?q=" + Uri.EscapeDataString(query) + "&sort=updated&order=desc");

    /// <summary>
    /// An issue by number (<c>GET /repos/{o}/{r}/issues/{n}</c>), in any state; GitHub answers a PR's number too, which
    /// comes back marked <see cref="GitHubIssue.IsPullRequest"/>.
    /// </summary>
    /// <exception cref="GitHubReadException">Of kind <see cref="SourceFailureKind.NotFound"/> when GitHub does not know it.</exception>
    public async Task<GitHubIssue> IssueAsync(GitHubPullRequestRef issue, CancellationToken cancellationToken)
    {
        var what = "issue " + issue;
        using var json = await GetAsync(Repo(issue.Owner, issue.Repository, "/issues/" + issue.Number.ToString(CultureInfo.InvariantCulture)), what, cancellationToken)
            .ConfigureAwait(false);
        return Issue(json.RootElement, what);
    }

    /// <summary>
    /// The comments of an issue (<c>GET /repos/{o}/{r}/issues/{n}/comments</c>), paged: every one, or those GitHub says
    /// were updated after <paramref name="since"/>, sent to the second, so that the caller still compares instants.
    /// </summary>
    public Task<IReadOnlyList<GitHubComment>> IssueCommentsAsync(GitHubPullRequestRef issue, DateTimeOffset? since, CancellationToken cancellationToken) =>
        CommentsAsync(issue, since, "the comments of issue " + issue, cancellationToken);

    /// <summary>A PR by number (<c>GET /repos/{o}/{r}/pulls/{n}</c>): its title, author and description.</summary>
    public async Task<GitHubPullRequest> PullRequestAsync(GitHubPullRequestRef pr, CancellationToken cancellationToken)
    {
        var what = "pull request " + pr;
        using var json = await GetAsync(Pull(pr, ""), what, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        return new GitHubPullRequest(Json.String(root, "title", what), User(root, what).Login, Json.OptionalString(root, "body", what) ?? "");
    }

    /// <summary>Every review comment of a PR (<c>GET .../pulls/{n}/comments</c>), paged.</summary>
    public Task<IReadOnlyList<GitHubReviewComment>> ReviewCommentsAsync(GitHubPullRequestRef pr, CancellationToken cancellationToken)
    {
        var what = "the review comments of " + pr;
        return PagesAsync(Pull(pr, "/comments"), what, root => Json.Array(root, what), c => new GitHubReviewComment(
            Json.Long(c, "id", what),
            Json.OptionalLong(c, "in_reply_to_id", what),
            User(c, what),
            Json.OptionalString(c, "body", what) ?? "",
            Json.Time(c, "created_at", what),
            Json.Time(c, "updated_at", what),
            Json.String(c, "path", what),
            Json.OptionalInt(c, "line", what),
            Json.OptionalInt(c, "start_line", what)), cancellationToken);
    }

    /// <summary>
    /// The conversation comments of a PR (<c>GET /repos/{o}/{r}/issues/{n}/comments</c>), paged: every one, or those GitHub
    /// says were updated after <paramref name="since"/>, sent to the second, so that the caller still compares instants.
    /// </summary>
    public Task<IReadOnlyList<GitHubComment>> ConversationAsync(GitHubPullRequestRef pr, DateTimeOffset? since, CancellationToken cancellationToken) =>
        CommentsAsync(pr, since, "the conversation of " + pr, cancellationToken);

    // A PR's conversation and an issue's comments are the same list on GitHub.
    private Task<IReadOnlyList<GitHubComment>> CommentsAsync(GitHubPullRequestRef pr, DateTimeOffset? since, string what, CancellationToken cancellationToken)
    {
        var query = since is { } at
            ? "?since=" + Uri.EscapeDataString(at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            : "";
        var uri = Repo(pr.Owner, pr.Repository, "/issues/" + pr.Number.ToString(CultureInfo.InvariantCulture) + "/comments" + query);
        return PagesAsync(uri, what, root => Json.Array(root, what), c => new GitHubComment(
            Json.Long(c, "id", what),
            User(c, what),
            Json.OptionalString(c, "body", what) ?? "",
            Json.Time(c, "created_at", what),
            Json.Time(c, "updated_at", what)), cancellationToken);
    }

    /// <summary>Every review of a PR (<c>GET .../pulls/{n}/reviews</c>), paged; a pending one has no submission time.</summary>
    public Task<IReadOnlyList<GitHubReview>> ReviewsAsync(GitHubPullRequestRef pr, CancellationToken cancellationToken)
    {
        var what = "the reviews of " + pr;
        return PagesAsync(Pull(pr, "/reviews"), what, root => Json.Array(root, what), r => new GitHubReview(
            Json.Long(r, "id", what),
            User(r, what),
            Json.String(r, "state", what),
            Json.OptionalString(r, "body", what) ?? "",
            Json.OptionalTime(r, "submitted_at", what)), cancellationToken);
    }

    /// <summary>
    /// A list read page by page, <see cref="PageSize"/> at a time, until a page comes back short. Each page's
    /// items are read into records before its JSON is released.
    /// </summary>
    private async Task<IReadOnlyList<T>> PagesAsync<T>(
        Uri first, string what, Func<JsonElement, JsonElement> items, Func<JsonElement, T> read, CancellationToken cancellationToken,
        int? lastPage = null)
    {
        var all = new List<T>();
        var separator = string.IsNullOrEmpty(first.Query) ? "?" : "&";
        for (var page = 1; ; page++)
        {
            var uri = new Uri(first.AbsoluteUri + separator + string.Create(CultureInfo.InvariantCulture, $"per_page={PageSize}&page={page}"));
            using var json = await GetAsync(uri, what, cancellationToken).ConfigureAwait(false);
            var count = 0;
            foreach (var item in items(json.RootElement).EnumerateArray())
            {
                all.Add(read(item));
                count++;
            }

            if (count < PageSize || page == lastPage)
            {
                return all;
            }
        }
    }

    // An issue as a search item or the read by number gives it; the names of owner and repository as GitHub stores them.
    private static GitHubIssue Issue(JsonElement item, string what)
    {
        var (owner, repository) = FromApiUrl(Json.String(item, "repository_url", what), what);
        var assignees = item.TryGetProperty("assignees", out var list) && list.ValueKind != JsonValueKind.Null
            ? [.. Json.Array(list, what).EnumerateArray().Select(a => Json.String(a, "login", what))]
            : Array.Empty<string>();
        return new GitHubIssue(
            new GitHubPullRequestRef(owner, repository, Json.Int(item, "number", what)),
            Json.String(item, "title", what),
            User(item, what).Login,
            assignees,
            Json.String(item, "state", what),
            Json.OptionalString(item, "body", what) ?? "",
            Json.Time(item, "updated_at", what),
            item.TryGetProperty("pull_request", out var pr) && pr.ValueKind == JsonValueKind.Object);
    }

    // The author of a comment, review or PR. A deleted account comes back as a null user: GitHub shows it as "ghost".
    private static GitHubUser User(JsonElement e, string what)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Null)
        {
            return new GitHubUser(GhostLogin, IsBot: false);
        }

        var found = Json.Object(e, "user", what);
        return new GitHubUser(
            Json.String(found, "login", what),
            string.Equals(Json.OptionalString(found, "type", what), "Bot", StringComparison.Ordinal));
    }

    private static Uri Pull(GitHubPullRequestRef pr, string rest) =>
        Repo(pr.Owner, pr.Repository, "/pulls/" + pr.Number.ToString(CultureInfo.InvariantCulture) + rest);

    private static Uri Repo(string owner, string repository, string rest) =>
        new(Api, "repos/" + Uri.EscapeDataString(owner) + "/" + Uri.EscapeDataString(repository) + rest);

    // "https://api.github.com/repos/{owner}/{repo}": the names as GitHub stores them.
    private static (string Owner, string Repository) FromApiUrl(string url, string what) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsolutePath.Trim('/').Split('/') is ["repos", var owner, var repository]
            ? (Uri.UnescapeDataString(owner), Uri.UnescapeDataString(repository))
            : throw Json.NotUnderstood(what);

    /// <summary>
    /// One read, retried once on 429, 5xx and a rate-limit 403 after <c>Retry-After</c> or <c>x-ratelimit-reset</c> (at
    /// once without either, not at all when it asks for more than <see cref="LongestRetryAfter"/>).
    /// </summary>
    private async Task<JsonDocument> GetAsync(Uri uri, string what, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var sentAt = _time.GetUtcNow();
            using var response = await SendAsync(uri, what, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500 || IsRateLimit(response))
            {
                if (attempt > 1)
                {
                    throw new GitHubReadException(SourceFailureKind.Unreachable, $"GitHub answered {status} to the read of {what}, twice.");
                }

                var wait = RetryAfter(response, sentAt);
                if (wait > LongestRetryAfter)
                {
                    throw new GitHubReadException(
                        SourceFailureKind.Unreachable,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"GitHub answered {status} to the read of {what} and asked to wait {wait.TotalSeconds:0} seconds; the next poll tries again."));
                }

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // The detail names the setting, never the token.
                throw new GitHubReadException(
                    SourceFailureKind.Credentials,
                    $"GitHub refused the token (GitHubTokens:{_options.Owner} in secrets.json) for {what}, answering {status}: check that it has not expired and that it reaches the repositories of {_options.Owner} with Pull requests, Issues and Metadata (Read).");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new GitHubReadException(SourceFailureKind.NotFound, $"GitHub does not know {what} (404), or the token does not reach it.");
            }

            if (!response.IsSuccessStatusCode
                || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                throw new GitHubReadException(
                    SourceFailureKind.FormatNotUnderstood,
                    $"GitHub answered {status} to the read of {what} in a form loom does not expect: the service may have changed.");
            }

            try
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                {
                    return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
            catch (JsonException)
            {
                throw Json.NotUnderstood(what);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, string what, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("loom", "1"));
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new GitHubReadException(SourceFailureKind.Unreachable, $"GitHub cannot be reached for the read of {what}: {ex.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GitHubReadException(SourceFailureKind.Unreachable, $"GitHub did not answer the read of {what} in time.");
        }
    }

    // GitHub answers an exhausted primary rate limit with 403 (or 429) and x-ratelimit-remaining: 0.
    private static bool IsRateLimit(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.Forbidden
        && response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining)
        && remaining.FirstOrDefault() == "0";

    private TimeSpan RetryAfter(HttpResponseMessage response, DateTimeOffset sentAt)
    {
        var header = response.Headers.RetryAfter;
        var until = header?.Delta is { } delta ? sentAt + delta
            : header?.Date is { } date ? date
            : response.Headers.TryGetValues("x-ratelimit-reset", out var reset)
                && long.TryParse(reset.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : sentAt;
        var wait = until - _time.GetUtcNow();
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    /// <summary>Reads the few fields loom needs; a field missing or of another type is a shape loom does not know.</summary>
    private static class Json
    {
        public static string String(JsonElement e, string name, string what) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()!
                : throw NotUnderstood(what);

        public static int Int(JsonElement e, string name, string what) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
                ? n
                : throw NotUnderstood(what);

        public static JsonElement Object(JsonElement e, string name, string what) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
                ? v
                : throw NotUnderstood(what);

        public static JsonElement Array(JsonElement e, string what) =>
            e.ValueKind == JsonValueKind.Array ? e : throw NotUnderstood(what);

        public static JsonElement Array(JsonElement e, string name, string what) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v
                : throw NotUnderstood(what);

        public static long Long(JsonElement e, string name, string what) =>
            OptionalLong(e, name, what) ?? throw NotUnderstood(what);

        // Absent or null is null; any other type is a shape loom does not know.
        public static string? OptionalString(JsonElement e, string name, string what) =>
            Optional(e, name, what) is not { } v ? null
            : v.ValueKind == JsonValueKind.String ? v.GetString()
            : throw NotUnderstood(what);

        public static int? OptionalInt(JsonElement e, string name, string what) =>
            Optional(e, name, what) is not { } v ? null
            : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n
            : throw NotUnderstood(what);

        public static long? OptionalLong(JsonElement e, string name, string what) =>
            Optional(e, name, what) is not { } v ? null
            : v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n
            : throw NotUnderstood(what);

        public static DateTimeOffset Time(JsonElement e, string name, string what) =>
            OptionalTime(e, name, what) ?? throw NotUnderstood(what);

        // GitHub writes ISO 8601 in UTC ("2026-11-04T09:05:00Z"); compared as instants, never as strings.
        public static DateTimeOffset? OptionalTime(JsonElement e, string name, string what) =>
            OptionalString(e, name, what) is not { } text ? null
            : DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at
            : throw NotUnderstood(what);

        private static JsonElement? Optional(JsonElement e, string name, string what) =>
            e.ValueKind != JsonValueKind.Object ? throw NotUnderstood(what)
            : e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v
            : null;

        public static GitHubReadException NotUnderstood(string what) =>
            new(SourceFailureKind.FormatNotUnderstood, $"GitHub answered the read of {what} with JSON loom cannot read.");
    }
}

/// <summary>A failed read, of one of the failure kinds.</summary>
internal sealed class GitHubReadException(SourceFailureKind kind, string detail) : Exception(detail)
{
    public SourceFailureKind Kind { get; } = kind;
}

/// <summary>An issue or a PR, with owner and repository spelled as GitHub stores them.</summary>
internal sealed record GitHubItem(ReferenceKind Kind, string Owner, string Repository, int Number, string Title);

/// <summary>A PR named by owner, repository and number, as GitHub spells them.</summary>
internal sealed record GitHubPullRequestRef(string Owner, string Repository, int Number)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Owner}/{Repository}#{Number}");
}

/// <summary>What the PR feed reads of a PR itself.</summary>
/// <param name="Title">Its title.</param>
/// <param name="Author">Its author's login.</param>
/// <param name="Body">Its description, empty when it has none.</param>
internal sealed record GitHubPullRequest(string Title, string Author, string Body);

/// <summary>What the issue feed reads of an issue itself.</summary>
/// <param name="Ref">Its owner, repository and number, as GitHub spells them.</param>
/// <param name="Title">Its title.</param>
/// <param name="Author">Its author's login.</param>
/// <param name="Assignees">The logins it is assigned to.</param>
/// <param name="State"><c>open</c> or <c>closed</c>.</param>
/// <param name="Body">Its description, empty when it has none.</param>
/// <param name="Updated">Its <c>updated_at</c>, which GitHub moves for a comment as for any other change.</param>
/// <param name="IsPullRequest">Whether GitHub answered a PR's number.</param>
internal sealed record GitHubIssue(
    GitHubPullRequestRef Ref, string Title, string Author, IReadOnlyList<string> Assignees, string State, string Body, DateTimeOffset Updated, bool IsPullRequest);

/// <summary>The author of a comment or review: a login, and whether it is a <c>Bot</c> account.</summary>
internal sealed record GitHubUser(string Login, bool IsBot);

/// <summary>A conversation comment.</summary>
internal sealed record GitHubComment(long Id, GitHubUser User, string Body, DateTimeOffset Created, DateTimeOffset Updated);

/// <summary>A review comment: a thread's first comment, or a reply to it (<see cref="InReplyTo"/>).</summary>
internal sealed record GitHubReviewComment(
    long Id, long? InReplyTo, GitHubUser User, string Body, DateTimeOffset Created, DateTimeOffset Updated, string Path, int? Line, int? StartLine);

/// <summary>A review; <see cref="Submitted"/> is null while it is pending.</summary>
internal sealed record GitHubReview(long Id, GitHubUser User, string State, string Body, DateTimeOffset? Submitted);
