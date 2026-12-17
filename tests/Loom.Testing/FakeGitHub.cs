using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Loom.Testing;

/// <summary>
/// GitHub's REST API as loom's GitHub adapter sees it, in memory: an <see cref="HttpMessageHandler"/> that answers the
/// read calls of the adapter and the PR feed in the shapes GitHub documents. Repositories, issues, PRs, their
/// comments and reviews are added by the test; failures are injected per path.
/// </summary>
/// <remarks>
/// <para>
/// What it reproduces of the real service: issues and PRs share one number space per repository, and
/// <c>/repos/{owner}/{repo}/issues/{n}</c> answers for both, a PR carrying a <c>pull_request</c> object (GitHub's
/// documentation, and the PR the contract suite's fixtures hold); <c>repository_url</c> spells owner
/// and repository as GitHub stores them, whatever the case of the request; a repository the token does not reach answers
/// 404, as a missing one does; a request without the right token answers 401 with JSON.
/// </para>
/// <para>
/// The PR feed's calls, from GitHub's documentation: <c>/user</c>;
/// the issue search with the qualifiers <c>is:pr</c>, <c>is:issue</c>, <c>is:open</c>, <c>is:closed</c>, <c>org:</c>,
/// <c>user:</c>, <c>author:</c>, <c>user-review-requested:</c>, <c>review-requested:</c> and <c>reviewed-by:</c> (any
/// other is answered 422), sorted by <c>updated_at</c> when asked with <c>sort=updated</c> (newest first unless
/// <c>order=asc</c>) and serving the first 1,000 results of a query only, a page that starts past them answered 422
/// (GitHub's documentation); a PR by number, with <c>body</c> null when it has none; its review
/// comments, a reply carrying the <c>in_reply_to_id</c> of its thread's first comment; its conversation comments,
/// filtered by <c>since</c> on <c>updated_at</c>, the given time included; its reviews, a pending one with no
/// <c>submitted_at</c>. A submitted review removes its author's review request, as GitHub does. Lists are paged by
/// <c>per_page</c> (30 unless given, at most 100) and <c>page</c>; times are written to the second, in UTC.
/// </para>
/// <para>
/// What it assumes: a listing of PRs by <c>head</c> holds every match in one page; <c>review-requested:@me</c> also
/// returns a PR whose review is requested only from a team (GitHub's blog says so, which is why the feed must not use
/// it), as if the user were in every team; a login ending in <c>[bot]</c> is a <c>Bot</c> account.
/// </para>
/// <para>
/// An issue's <c>state_reason</c> follows GitHub's documentation: null, <c>completed</c>,
/// <c>not_planned</c>, <c>duplicate</c> or <c>reopened</c>, as the test sets it.
/// </para>
/// <para>
/// The issue feed's calls, from GitHub's documentation: the
/// search qualifier <c>assignee:</c>; an issue, in a search answer and by number, carries <c>assignee</c> and
/// <c>assignees</c>, <c>comments</c>, <c>created_at</c>, <c>updated_at</c> and <c>closed_at</c>, and a null <c>body</c>
/// when it has none. An issue's <c>updated_at</c> moves when a comment is written on it (GitHub's documentation), and
/// when the test says something else about it changed (<see cref="FakeGitHubItem.Describe"/>,
/// <see cref="FakeGitHubItem.AssignTo"/>, <see cref="FakeGitHubItem.Unassign"/>, <see cref="FakeGitHubItem.Close"/>,
/// <see cref="FakeGitHubItem.Changed"/>); setting <see cref="FakeGitHubItem.State"/> or <see cref="FakeGitHubItem.Body"/>
/// directly, as earlier tests do, does not move it.
/// </para>
/// </remarks>
public sealed class FakeGitHub : HttpMessageHandler
{
    /// <summary>The token the fake accepts unless a test sets another.</summary>
    public const string DefaultToken = "github_pat_fake0000000000000000000000000000000000000000";

    /// <summary>The login of the user the token belongs to, unless a test gives another.</summary>
    public const string DefaultUser = "dario-conti";

    private const int DefaultPerPage = 30;
    private const int MostPerPage = 100;

    // The issue search serves the first 1,000 results of a query and answers 422 to a page that starts past them.
    private const int SearchCeiling = 1000;

    private readonly Lock _lock = new();
    private readonly List<FakeGitHubRepository> _repositories = [];
    private readonly List<FakeGitHubRequest> _requests = [];
    private readonly List<(string PathFragment, int Times, Func<HttpResponseMessage> Response)> _overrides = [];

    /// <param name="user">The login of the user the token belongs to, whom <c>/user</c> and <c>@me</c> name.</param>
    public FakeGitHub(string user = DefaultUser)
    {
        User = user;
    }

    /// <summary>The login of the user the token belongs to.</summary>
    public string User { get; }

    /// <summary>The token a request must carry, as a bearer token.</summary>
    public string Token { get; set; } = DefaultToken;

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<FakeGitHubRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>The requests whose path contains <paramref name="pathFragment"/>, ignoring case.</summary>
    public IReadOnlyList<FakeGitHubRequest> RequestsTo(string pathFragment) =>
        [.. Requests.Where(r => Uri.UnescapeDataString(r.Uri.AbsolutePath).Contains(pathFragment, StringComparison.OrdinalIgnoreCase))];

    /// <summary>Adds a repository the token reaches, with no issue and no PR.</summary>
    public FakeGitHubRepository Repository(string owner, string name)
    {
        var repository = new FakeGitHubRepository(owner, name);
        lock (_lock)
        {
            _repositories.Add(repository);
        }

        return repository;
    }

    /// <summary>
    /// The next <paramref name="times"/> requests whose path contains <paramref name="pathFragment"/> (ignoring case) are
    /// answered with <paramref name="status"/>, GitHub's JSON error body, and the given headers.
    /// </summary>
    public FakeGitHub Fail(string pathFragment, HttpStatusCode status, int times = int.MaxValue, params (string Name, string Value)[] headers) =>
        Respond(pathFragment, times, () =>
        {
            var response = Json(status, $$"""{"message":"The fake answered {{(int)status}}.","documentation_url":"https://docs.github.com/rest","status":"{{(int)status}}"}""");
            foreach (var (name, value) in headers)
            {
                response.Headers.TryAddWithoutValidation(name, value);
            }

            return response;
        });

    /// <summary>
    /// The next <paramref name="times"/> requests whose path contains <paramref name="pathFragment"/> (ignoring case) are
    /// answered with this body, as JSON: a shape the adapter may not know.
    /// </summary>
    public FakeGitHub Answer(string pathFragment, string json, int times = int.MaxValue) =>
        Respond(pathFragment, times, () => Json(HttpStatusCode.OK, json));

    /// <summary>The next requests whose path contains <paramref name="pathFragment"/> are answered by <paramref name="response"/>.</summary>
    public FakeGitHub Respond(string pathFragment, int times, Func<HttpResponseMessage> response)
    {
        lock (_lock)
        {
            _overrides.Add((pathFragment, times, response));
        }

        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var uri = request.RequestUri!;
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        lock (_lock)
        {
            _requests.Add(new FakeGitHubRequest(
                request.Method,
                uri,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-GitHub-Api-Version", out var versions) ? string.Join(",", versions) : null));

            var i = _overrides.FindIndex(o => path.Contains(o.PathFragment, StringComparison.OrdinalIgnoreCase));
            if (i >= 0)
            {
                var (fragment, times, response) = _overrides[i];
                if (times <= 1)
                {
                    _overrides.RemoveAt(i);
                }
                else
                {
                    _overrides[i] = (fragment, times - 1, response);
                }

                return Task.FromResult(response());
            }

            if (request.Headers.Authorization is not { Scheme: "Bearer" } auth || auth.Parameter != Token)
            {
                return Task.FromResult(Json(HttpStatusCode.Unauthorized, """{"message":"Bad credentials","documentation_url":"https://docs.github.com/rest","status":"401"}"""));
            }

            if (request.Method != HttpMethod.Get)
            {
                return Task.FromResult(Json(HttpStatusCode.MethodNotAllowed, """{"message":"Not allowed by the fake: loom only reads."}"""));
            }

            return Task.FromResult(Serve(path, Query(uri.Query)));
        }
    }

    // Called under the lock.
    private HttpResponseMessage Serve(string path, Dictionary<string, string> query)
    {
        var segments = path.Trim('/').Split('/');
        switch (segments)
        {
            case ["user"]:
                return Json(HttpStatusCode.OK, UserJson(User));
            case ["search", "issues"]:
                return Search(query);
            case ["repos", _, _, ..]:
                break;
            default:
                return NotFound();
        }

        var repository = _repositories.FirstOrDefault(r => Same(r.Owner, segments[1]) && Same(r.Name, segments[2]));
        if (repository is null)
        {
            return NotFound();
        }

        switch (segments[3..])
        {
            case []:
                return Json(HttpStatusCode.OK, RepositoryJson(repository));
            case ["issues", var number] when Number(number) is { } n:
                return repository.Item(n) is { } item ? Json(HttpStatusCode.OK, IssueJson(repository, item)) : NotFound();
            case ["issues", var number, "comments"] when Number(number) is { } n:
                return repository.Item(n) is { } commented
                    ? Page(query, commented.Conversation
                        .Where(c => !query.TryGetValue("since", out var since) || c.Updated >= Instant(since))
                        .OrderBy(c => c.Id)
                        .Select(c => IssueCommentJson(repository, commented, c)))
                    : NotFound();
            case ["pulls"]:
                return Json(HttpStatusCode.OK, PullsFromHead(repository, query));
            case ["pulls", var number] when Number(number) is { } n:
                return repository.Item(n) is { IsPullRequest: true } pr ? Json(HttpStatusCode.OK, PullJson(repository, pr)) : NotFound();
            case ["pulls", var number, "comments"] when Number(number) is { } n:
                return repository.Item(n) is { IsPullRequest: true } reviewed
                    ? Page(query, reviewed.ReviewThreads
                        .SelectMany(t => t.Comments.Select((c, index) => (Thread: t, Comment: c, Root: index == 0 ? (long?)null : t.Comments[0].Id)))
                        .OrderBy(x => x.Comment.Id)
                        .Select(x => ReviewCommentJson(repository, reviewed, x.Thread, x.Comment, x.Root)))
                    : NotFound();
            case ["pulls", var number, "reviews"] when Number(number) is { } n:
                return repository.Item(n) is { IsPullRequest: true } withReviews
                    ? Page(query, withReviews.Reviews.OrderBy(r => r.Id).Select(r => ReviewJson(repository, withReviews, r)))
                    : NotFound();
            default:
                return NotFound();
        }
    }

    // GET /search/issues?q=...: the qualifiers the PR feed sends, and the ones near them it must not send.
    private HttpResponseMessage Search(Dictionary<string, string> query)
    {
        var terms = query.GetValueOrDefault("q", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<(FakeGitHubRepository Repository, FakeGitHubItem Item)> found =
            [.. _repositories.SelectMany(r => r.Items.Select(i => (Repository: r, Item: i)))];
        foreach (var term in terms)
        {
            var (qualifier, value) = term.Split(':', 2) is [var q, var v] ? (q.ToLowerInvariant(), v) : ("", term);
            var who = value == "@me" ? User : value;
            Func<(FakeGitHubRepository Repository, FakeGitHubItem Item), bool>? keep = (qualifier, value.ToLowerInvariant()) switch
            {
                ("is", "pr") => x => x.Item.IsPullRequest,
                ("is", "issue") => x => !x.Item.IsPullRequest,
                ("is", "open") => x => x.Item.State == "open",
                ("is", "closed") => x => x.Item.State == "closed",
                ("org", _) or ("user", _) => x => Same(x.Repository.Owner, value),
                ("author", _) => x => Same(x.Item.Author, who),
                ("assignee", _) => x => x.Item.Assignees.Any(a => Same(a, who)),
                ("user-review-requested", _) => x => x.Item.RequestedReviewers.Any(r => Same(r, who)),
                ("review-requested", _) => x => x.Item.RequestedReviewers.Any(r => Same(r, who)) || x.Item.RequestedTeams.Count > 0,
                ("reviewed-by", _) => x => x.Item.Reviews.Any(r => Same(r.Login, who) && r.Submitted is not null),
                _ => null,
            };
            if (keep is null)
            {
                return Json(HttpStatusCode.UnprocessableEntity, $$"""{"message":"Validation Failed","errors":[{"message":"The fake does not know the qualifier '{{term}}'.","resource":"Search","field":"q","code":"invalid"}],"documentation_url":"https://docs.github.com/rest","status":"422"}""");
            }

            found = found.Where(keep);
        }

        // Sorted by updated_at when asked (newest first unless order=asc); otherwise, and between equal times, in the
        // fake's fixed order, which stands for GitHub's best match.
        var ordered = query.GetValueOrDefault("sort") == "updated"
            ? query.GetValueOrDefault("order") == "asc"
                ? found.OrderBy(x => x.Item.UpdatedAt)
                : found.OrderByDescending(x => x.Item.UpdatedAt)
            : found.OrderBy(_ => 0);
        var all = ordered.ThenBy(x => x.Repository.Owner, StringComparer.Ordinal).ThenBy(x => x.Repository.Name, StringComparer.Ordinal)
            .ThenByDescending(x => x.Item.Number)
            .ToList();
        var (perPage, page) = Paging(query);
        if ((page - 1) * perPage >= SearchCeiling)
        {
            return Json(HttpStatusCode.UnprocessableEntity, """{"message":"Only the first 1000 search results are available","documentation_url":"https://docs.github.com/v3/search/","status":"422"}""");
        }

        var items = all.Skip((page - 1) * perPage).Take(Math.Min(perPage, SearchCeiling - ((page - 1) * perPage))).Select(x => IssueJson(x.Repository, x.Item, score: true));
        return Json(HttpStatusCode.OK, $$"""{"total_count":{{all.Count}},"incomplete_results":false,"items":[{{string.Join(",", items)}}]}""");
    }

    private static HttpResponseMessage Page(Dictionary<string, string> query, IEnumerable<string> items)
    {
        var (perPage, page) = Paging(query);
        return Json(HttpStatusCode.OK, "[" + string.Join(",", items.Skip((page - 1) * perPage).Take(perPage)) + "]");
    }

    private static (int PerPage, int Page) Paging(Dictionary<string, string> query)
    {
        var perPage = query.TryGetValue("per_page", out var p) && Number(p) is { } pp ? Math.Clamp(pp, 1, MostPerPage) : DefaultPerPage;
        var page = query.TryGetValue("page", out var g) && Number(g) is { } pg && pg > 0 ? pg : 1;
        return (perPage, page);
    }

    private static string PullsFromHead(FakeGitHubRepository repository, Dictionary<string, string> query)
    {
        var state = query.GetValueOrDefault("state", "open");
        var head = query.GetValueOrDefault("head");
        var pulls = repository.Items
            .Where(i => i.IsPullRequest)
            .Where(i => state == "all" || i.State == state)
            .Where(i => head is null || string.Equals(head, repository.Owner + ":" + i.HeadBranch, StringComparison.OrdinalIgnoreCase))
            .Select(i => PullJson(repository, i));
        return "[" + string.Join(",", pulls) + "]";
    }

    private static Dictionary<string, string> Query(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .GroupBy(p => Uri.UnescapeDataString(p[0]), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last() is { Length: > 1 } kv ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "", StringComparer.Ordinal);

    private static int? Number(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static DateTimeOffset Instant(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static int UserId(string login) => 100000 + ((StringComparer.Ordinal.GetHashCode(login) & 0x7FFFFFFF) % 900000);

    private static object UserObject(string login) => new
    {
        login,
        id = UserId(login),
        type = login.EndsWith("[bot]", StringComparison.Ordinal) ? "Bot" : "User",
        site_admin = false,
    };

    private static string UserJson(string login) => JsonSerializer.Serialize(new
    {
        login,
        id = UserId(login),
        type = "User",
        name = (string?)null,
        html_url = $"https://github.com/{login}",
    });

    private static string RepositoryJson(FakeGitHubRepository r) => JsonSerializer.Serialize(new
    {
        id = r.Id,
        name = r.Name,
        full_name = r.Owner + "/" + r.Name,
        @private = true,
        owner = new { login = r.Owner, type = "User" },
        html_url = $"https://github.com/{r.Owner}/{r.Name}",
        url = $"https://api.github.com/repos/{r.Owner}/{r.Name}",
    });

    private static string IssueJson(FakeGitHubRepository r, FakeGitHubItem i, bool score = false)
    {
        var json = new Dictionary<string, object?>
        {
            ["url"] = $"https://api.github.com/repos/{r.Owner}/{r.Name}/issues/{i.Number}",
            ["repository_url"] = $"https://api.github.com/repos/{r.Owner}/{r.Name}",
            ["html_url"] = $"https://github.com/{r.Owner}/{r.Name}/{(i.IsPullRequest ? "pull" : "issues")}/{i.Number}",
            ["id"] = 3000000000L + i.Number,
            ["number"] = i.Number,
            ["title"] = i.Title,
            ["user"] = UserObject(i.Author),
            ["state"] = i.State,
            ["assignee"] = i.Assignees.Count > 0 ? UserObject(i.Assignees[0]) : null,
            ["assignees"] = i.Assignees.Select(UserObject).ToList(),
            ["comments"] = i.Conversation.Count,
            ["created_at"] = Time(i.CreatedAt),
            ["updated_at"] = Time(i.UpdatedAt),
            ["closed_at"] = i.ClosedAt is { } closed ? Time(closed) : null,
            ["state_reason"] = i.StateReason,
            ["body"] = i.Body.Length == 0 ? null : i.Body,
        };
        if (i.IsPullRequest)
        {
            json["pull_request"] = new
            {
                url = $"https://api.github.com/repos/{r.Owner}/{r.Name}/pulls/{i.Number}",
                html_url = $"https://github.com/{r.Owner}/{r.Name}/pull/{i.Number}",
                merged_at = i.MergedAt is { } merged ? Time(merged) : null,
            };
        }

        if (score)
        {
            json["score"] = 1.0;
        }

        return JsonSerializer.Serialize(json);
    }

    private static string PullJson(FakeGitHubRepository r, FakeGitHubItem i) => JsonSerializer.Serialize(new
    {
        url = $"https://api.github.com/repos/{r.Owner}/{r.Name}/pulls/{i.Number}",
        html_url = $"https://github.com/{r.Owner}/{r.Name}/pull/{i.Number}",
        id = 2000000000L + i.Number,
        number = i.Number,
        state = i.State,
        title = i.Title,
        user = UserObject(i.Author),
        body = i.Body.Length == 0 ? null : i.Body,
        merged_at = i.MergedAt is { } merged ? Time(merged) : null,
        requested_reviewers = i.RequestedReviewers.Select(UserObject),
        requested_teams = i.RequestedTeams.Select(t => new { name = t, slug = t }),
        head = new { label = r.Owner + ":" + i.HeadBranch, @ref = i.HeadBranch },
        @base = new { label = r.Owner + ":main", @ref = "main", repo = new { name = r.Name, full_name = r.Owner + "/" + r.Name, owner = new { login = r.Owner } } },
    });

    private static string ReviewCommentJson(
        FakeGitHubRepository r, FakeGitHubItem pr, FakeGitHubReviewThread thread, FakeGitHubComment c, long? inReplyTo)
    {
        var json = new Dictionary<string, object?>
        {
            ["url"] = $"https://api.github.com/repos/{r.Owner}/{r.Name}/pulls/comments/{c.Id}",
            ["pull_request_review_id"] = 4000000000L + c.Id,
            ["id"] = c.Id,
            ["diff_hunk"] = "@@ -1,3 +1,3 @@",
            ["path"] = thread.Path,
            ["commit_id"] = "0123456789abcdef0123456789abcdef01234567",
            ["original_commit_id"] = "0123456789abcdef0123456789abcdef01234567",
            ["user"] = UserObject(c.Login),
            ["body"] = c.Body,
            ["created_at"] = Time(c.Created),
            ["updated_at"] = Time(c.Updated),
            ["html_url"] = $"https://github.com/{r.Owner}/{r.Name}/pull/{pr.Number}#discussion_r{c.Id}",
            ["pull_request_url"] = $"https://api.github.com/repos/{r.Owner}/{r.Name}/pulls/{pr.Number}",
            ["author_association"] = "MEMBER",
            ["start_line"] = thread.StartLine,
            ["original_start_line"] = thread.StartLine,
            ["start_side"] = thread.StartLine is null ? null : "RIGHT",
            ["line"] = thread.Line,
            ["original_line"] = thread.Line,
            ["side"] = "RIGHT",
            ["subject_type"] = thread.Line is null ? "file" : "line",
        };
        if (inReplyTo is { } root)
        {
            json["in_reply_to_id"] = root;
        }

        return JsonSerializer.Serialize(json);
    }

    private static string IssueCommentJson(FakeGitHubRepository r, FakeGitHubItem i, FakeGitHubComment c) => JsonSerializer.Serialize(new
    {
        url = $"https://api.github.com/repos/{r.Owner}/{r.Name}/issues/comments/{c.Id}",
        html_url = $"https://github.com/{r.Owner}/{r.Name}/{(i.IsPullRequest ? "pull" : "issues")}/{i.Number}#issuecomment-{c.Id}",
        issue_url = $"https://api.github.com/repos/{r.Owner}/{r.Name}/issues/{i.Number}",
        id = c.Id,
        user = UserObject(c.Login),
        created_at = Time(c.Created),
        updated_at = Time(c.Updated),
        author_association = "MEMBER",
        body = c.Body,
    });

    private static string ReviewJson(FakeGitHubRepository r, FakeGitHubItem i, FakeGitHubReview review)
    {
        var json = new Dictionary<string, object?>
        {
            ["id"] = review.Id,
            ["user"] = UserObject(review.Login),
            ["body"] = review.Body,
            ["state"] = review.State,
            ["html_url"] = $"https://github.com/{r.Owner}/{r.Name}/pull/{i.Number}#pullrequestreview-{review.Id}",
            ["pull_request_url"] = $"https://api.github.com/repos/{r.Owner}/{r.Name}/pulls/{i.Number}",
            ["commit_id"] = "0123456789abcdef0123456789abcdef01234567",
            ["author_association"] = "MEMBER",
        };
        if (review.Submitted is { } submitted)
        {
            json["submitted_at"] = Time(submitted);
        }

        return JsonSerializer.Serialize(json);
    }

    private static HttpResponseMessage NotFound() =>
        Json(HttpStatusCode.NotFound, """{"message":"Not Found","documentation_url":"https://docs.github.com/rest","status":"404"}""");

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>A repository of the fake GitHub: its issues and PRs, one number space.</summary>
public sealed class FakeGitHubRepository(string owner, string name)
{
    private readonly List<FakeGitHubItem> _items = [];

    public string Owner { get; } = owner;

    public string Name { get; } = name;

    public long Id { get; } = Math.Abs((long)StringComparer.OrdinalIgnoreCase.GetHashCode(owner + "/" + name));

    internal IReadOnlyList<FakeGitHubItem> Items => _items;

    /// <summary>The source key the GitHub PR feed gives PR <paramref name="number"/> of this repository.</summary>
    public string SourceKeyOf(int number) => $"github-pr:{Owner}/{Name}/{number.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The source key the GitHub issue feed gives issue <paramref name="number"/> of this repository.</summary>
    public string IssueSourceKeyOf(int number) => $"github-issue:{Owner}/{Name}/{number.ToString(CultureInfo.InvariantCulture)}";

    internal FakeGitHubItem? Item(int number) => _items.FirstOrDefault(i => i.Number == number);

    /// <summary>Adds an open issue, created at <paramref name="created"/> (<see cref="FakeGitHubItem.DefaultCreated"/> unless given).</summary>
    public FakeGitHubItem Issue(int number, string title, string author = "dario-conti", DateTimeOffset? created = null) =>
        Add(new FakeGitHubItem(number, title, author, IsPullRequest: false) { CreatedAt = created ?? FakeGitHubItem.DefaultCreated });

    /// <summary>Removes an issue or a PR: GitHub then answers 404 for it, as for a deleted issue or one moved out of reach.</summary>
    public void Remove(int number) => _items.RemoveAll(i => i.Number == number);

    /// <summary>Adds an open PR from <paramref name="headBranch"/>.</summary>
    public FakeGitHubItem PullRequest(int number, string title, string headBranch, string author = "dario-conti") =>
        Add(new FakeGitHubItem(number, title, author, IsPullRequest: true) { HeadBranch = headBranch });

    private FakeGitHubItem Add(FakeGitHubItem item)
    {
        if (_items.Any(i => i.Number == item.Number))
        {
            throw new InvalidOperationException($"{Owner}/{Name} already has a #{item.Number}: issues and PRs share one number space.");
        }

        _items.Add(item);
        return item;
    }
}

/// <summary>An issue or a PR of the fake GitHub, with its conversation, its review threads and its reviews.</summary>
public sealed record FakeGitHubItem(int Number, string Title, string Author, bool IsPullRequest)
{
    private static long _nextId = 1_000_000;

    private readonly List<string> _requestedReviewers = [];
    private readonly List<string> _requestedTeams = [];
    private readonly List<string> _assignees = [];
    private readonly List<FakeGitHubComment> _conversation = [];
    private readonly List<FakeGitHubReviewThread> _reviewThreads = [];
    private readonly List<FakeGitHubReview> _reviews = [];
    private DateTimeOffset? _updated;

    /// <summary>When an item is created unless a test says otherwise: before every time the tests write.</summary>
    public static readonly DateTimeOffset DefaultCreated = new(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);

    /// <summary><c>open</c> or <c>closed</c>.</summary>
    public string State { get; set; } = "open";

    /// <summary>When it was created, GitHub's <c>created_at</c>.</summary>
    public DateTimeOffset CreatedAt { get; init; } = DefaultCreated;

    /// <summary>
    /// GitHub's <c>updated_at</c>: its creation, moved forward by every comment written on it and by every change the test
    /// makes through <see cref="Describe"/>, <see cref="AssignTo"/>, <see cref="Unassign"/>, <see cref="Close"/> or
    /// <see cref="Changed"/>.
    /// </summary>
    public DateTimeOffset UpdatedAt => _updated ?? CreatedAt;

    /// <summary>When an issue was closed through <see cref="Close"/>; null while it is open.</summary>
    public DateTimeOffset? ClosedAt { get; private set; }

    /// <summary>The logins an issue is assigned to, the first one being GitHub's <c>assignee</c>.</summary>
    public IReadOnlyList<string> Assignees => _assignees;

    /// <summary>
    /// Why an issue was closed or reopened, as GitHub writes <c>state_reason</c> (<c>completed</c>, <c>not_planned</c>,
    /// <c>duplicate</c>, <c>reopened</c>), or null, as for an issue never closed or closed before GitHub recorded a reason.
    /// </summary>
    public string? StateReason { get; set; }

    /// <summary>The description; empty when it has none, which GitHub writes as a null <c>body</c> for a PR.</summary>
    public string Body { get; set; } = "";

    /// <summary>When a PR was merged; null while it is not.</summary>
    public DateTimeOffset? MergedAt { get; set; }

    /// <summary>The branch a PR comes from; null for an issue.</summary>
    public string? HeadBranch { get; init; }

    /// <summary>The logins whose review is requested in person, until they submit a review.</summary>
    public IReadOnlyList<string> RequestedReviewers => _requestedReviewers;

    /// <summary>The teams whose review is requested, by slug.</summary>
    public IReadOnlyList<string> RequestedTeams => _requestedTeams;

    /// <summary>Its conversation comments, in the order they were written.</summary>
    public IReadOnlyList<FakeGitHubComment> Conversation => _conversation;

    /// <summary>Its review threads, each a first comment on a file and its replies.</summary>
    public IReadOnlyList<FakeGitHubReviewThread> ReviewThreads => _reviewThreads;

    /// <summary>Its reviews, pending ones included.</summary>
    public IReadOnlyList<FakeGitHubReview> Reviews => _reviews;

    /// <summary>Requests the review of <paramref name="login"/> in person.</summary>
    public FakeGitHubItem RequestReview(string login)
    {
        _requestedReviewers.Add(login);
        return this;
    }

    /// <summary>Requests the review of a team, by its slug.</summary>
    public FakeGitHubItem RequestTeamReview(string team)
    {
        _requestedTeams.Add(team);
        return this;
    }

    /// <summary>Withdraws the review request of <paramref name="login"/>.</summary>
    public FakeGitHubItem RemoveReviewRequest(string login)
    {
        _requestedReviewers.RemoveAll(r => string.Equals(r, login, StringComparison.OrdinalIgnoreCase));
        return this;
    }

    /// <summary>Adds a conversation comment, on the PR or issue as a whole; its time moves <see cref="UpdatedAt"/>.</summary>
    public FakeGitHubComment Comment(string login, DateTimeOffset at, string text)
    {
        var comment = new FakeGitHubComment(NextId(), login, at, text);
        _conversation.Add(comment);
        Changed(at);
        return comment;
    }

    /// <summary>Rewrites the description, as its author does, at <paramref name="at"/>.</summary>
    public FakeGitHubItem Describe(string body, DateTimeOffset at)
    {
        Body = body;
        return Changed(at);
    }

    /// <summary>Assigns the issue to <paramref name="login"/> as well, at <paramref name="at"/>.</summary>
    public FakeGitHubItem AssignTo(string login, DateTimeOffset at)
    {
        _assignees.Add(login);
        return Changed(at);
    }

    /// <summary>Takes <paramref name="login"/> off the issue's assignees, at <paramref name="at"/>.</summary>
    public FakeGitHubItem Unassign(string login, DateTimeOffset at)
    {
        _assignees.RemoveAll(a => string.Equals(a, login, StringComparison.OrdinalIgnoreCase));
        return Changed(at);
    }

    /// <summary>Closes the issue at <paramref name="at"/>, for <paramref name="reason"/> as GitHub writes <c>state_reason</c>.</summary>
    public FakeGitHubItem Close(DateTimeOffset at, string reason = "completed")
    {
        State = "closed";
        StateReason = reason;
        ClosedAt = at;
        return Changed(at);
    }

    /// <summary>Reopens the issue at <paramref name="at"/>.</summary>
    public FakeGitHubItem Reopen(DateTimeOffset at)
    {
        State = "open";
        StateReason = "reopened";
        ClosedAt = null;
        return Changed(at);
    }

    /// <summary>Something else about it changed at <paramref name="at"/> (a label, a milestone, an edited comment): <see cref="UpdatedAt"/> moves.</summary>
    public FakeGitHubItem Changed(DateTimeOffset at)
    {
        if (at > UpdatedAt)
        {
            _updated = at;
        }

        return this;
    }

    /// <summary>
    /// Starts a review thread on <paramref name="path"/>: on <paramref name="line"/>, on the lines from
    /// <paramref name="startLine"/> to <paramref name="line"/>, or on the file when <paramref name="line"/> is null.
    /// </summary>
    public FakeGitHubReviewThread ReviewThread(string path, int? line = null, int? startLine = null)
    {
        var thread = new FakeGitHubReviewThread(path, line, startLine);
        _reviewThreads.Add(thread);
        return thread;
    }

    /// <summary>
    /// Adds a review. <paramref name="state"/> as GitHub writes it (<c>APPROVED</c>, <c>CHANGES_REQUESTED</c>,
    /// <c>COMMENTED</c>, <c>DISMISSED</c>, or <c>PENDING</c>, which has no submission time); a submitted review removes
    /// its author's review request, as GitHub does.
    /// </summary>
    public FakeGitHubReview Review(string login, string state, DateTimeOffset at, string body = "")
    {
        var pending = state == "PENDING";
        var review = new FakeGitHubReview(NextId(), login, state, body, pending ? null : at);
        _reviews.Add(review);
        if (!pending)
        {
            RemoveReviewRequest(login);
        }

        return review;
    }

    // Ids grow in the order things are written, as GitHub's do; unique across every fake of the test run.
    internal static long NextId() => Interlocked.Increment(ref _nextId);
}

/// <summary>A review thread of a PR of the fake GitHub: its first comment and the replies to it.</summary>
public sealed class FakeGitHubReviewThread
{
    private readonly List<FakeGitHubComment> _comments = [];

    internal FakeGitHubReviewThread(string path, int? line, int? startLine)
    {
        Path = path;
        Line = line;
        StartLine = startLine;
    }

    public string Path { get; }

    public int? Line { get; }

    public int? StartLine { get; }

    /// <summary>The first comment, then the replies, in the order written.</summary>
    public IReadOnlyList<FakeGitHubComment> Comments => _comments;

    /// <summary>Adds a comment: the first starts the thread, the next ones reply to it.</summary>
    public FakeGitHubReviewThread Comment(string login, DateTimeOffset at, string text)
    {
        _comments.Add(new FakeGitHubComment(FakeGitHubItem.NextId(), login, at, text));
        return this;
    }
}

/// <summary>A comment of the fake GitHub, in a conversation or in a review thread.</summary>
public sealed class FakeGitHubComment
{
    internal FakeGitHubComment(long id, string login, DateTimeOffset at, string body)
    {
        Id = id;
        Login = login;
        Created = at;
        Updated = at;
        Body = body;
    }

    public long Id { get; }

    public string Login { get; }

    public DateTimeOffset Created { get; }

    /// <summary>When it was written, or last edited.</summary>
    public DateTimeOffset Updated { get; private set; }

    public string Body { get; private set; }

    /// <summary>Edits the comment, as its author does.</summary>
    public FakeGitHubComment Edit(string body, DateTimeOffset at)
    {
        Body = body;
        Updated = at;
        return this;
    }
}

/// <summary>A review of a PR of the fake GitHub.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Login">Its author.</param>
/// <param name="State">As GitHub writes it, <c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, ...</param>
/// <param name="Body">Its summary; empty for a bare approval.</param>
/// <param name="Submitted">When it was submitted; null while it is pending.</param>
public sealed record FakeGitHubReview(long Id, string Login, string State, string Body, DateTimeOffset? Submitted);

/// <summary>One request the fake received: method, URL, the <c>Authorization</c> header and the API version asked for.</summary>
public sealed record FakeGitHubRequest(HttpMethod Method, Uri Uri, string? Authorization, string? ApiVersion);
