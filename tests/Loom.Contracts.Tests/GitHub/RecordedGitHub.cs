using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The recorded mode of the GitHub PR feed's, issue feed's and tracker's contract suite: answers each read of the
/// test PR, and of the issues, with the fixture file of its route, under <c>GitHub/Fixtures</c>,
/// any other read 404 with GitHub's error body.
/// </summary>
/// <remarks>
/// <para>
/// The files are fixtures in the shape of GitHub's answers, one <c>GET</c> per route, for one PR, PR 1, on a repository
/// of the user's own account (one added file, one review line comment, one conversation comment, one review with a
/// summary body). Every id, time and body is invented. The user's login, which is also the owner (a user account), is
/// <see cref="Owner"/> and its account id 1001; every URL host is under <c>example.com</c>, which the adapter never
/// compares, as it reads only the path of <c>repository_url</c>; <c>author_association</c> and <c>user_view_type</c> are
/// left out, and the profile fields of <c>/user</c> are empty.
/// </para>
/// <para>
/// A search is answered only for the exact query the feed sends; the conversation is answered whole whatever its
/// <c>since</c>, because the recording holds first reads only and the feed filters on <c>updated_at</c> itself.
/// </para>
/// <para>
/// The issues (<see cref="GitHubIssueSample"/>) are written the same way. Their files, <c>search-issues-*.json</c>, <c>issue-2-comments*.json</c>, <c>issue-3-comments.json</c> and
/// <c>issue-4*.json</c>, are written in the shape GitHub documents, with the URL hosts under <c>example.com</c> and no
/// <c>author_association</c>, as above. <see cref="Use"/> answers a route with another file, as a later read would.
/// </para>
/// </remarks>
internal sealed partial class RecordedGitHub : HttpMessageHandler
{
    /// <summary>The owner as the fixtures write it: the user's own account, so also the user's login.</summary>
    public const string Owner = "example-gh";

    /// <summary>The repository of the test PR.</summary>
    public const string Repository = "bar";

    private static readonly Dictionary<string, string> Searches = new(StringComparer.Ordinal)
    {
        [$"is:pr is:open org:{Owner} author:@me"] = "search-author.json",
        [$"is:pr is:open org:{Owner} user-review-requested:@me"] = "search-user-review-requested.json",
        [$"is:pr is:open org:{Owner} reviewed-by:@me"] = "search-reviewed-by.json",
        [$"is:issue is:open org:{Owner} assignee:@me"] = "search-issues-assignee.json",
        [$"is:issue is:open org:{Owner} author:@me"] = "search-issues-author.json",
    };

    private readonly List<Uri> _requests = [];
    private readonly Dictionary<string, string> _swapped = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "GitHub", "Fixtures");

    public IReadOnlyList<Uri> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>From now on, the route answered by <paramref name="file"/> is answered by <paramref name="instead"/>.</summary>
    public RecordedGitHub Use(string file, string instead)
    {
        lock (_lock)
        {
            _swapped[file] = instead;
        }

        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var uri = request.RequestUri!;
        string? file;
        lock (_lock)
        {
            _requests.Add(uri);
            file = request.Method == HttpMethod.Get ? FileOf(uri) : null;
            if (file is not null && _swapped.TryGetValue(file, out var instead))
            {
                file = instead;
            }
        }

        return Task.FromResult(file is not null
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(File.ReadAllText(Path.Combine(Folder, file), Encoding.UTF8), Encoding.UTF8, "application/json"),
            }
            : new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"message":"Not Found","documentation_url":"https://docs.example.com/rest","status":"404"}""", Encoding.UTF8, "application/json"),
            });
    }

    private static string? FileOf(Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (path == "/user")
        {
            return "user.json";
        }

        if (path == "/search/issues")
        {
            return Searches.GetValueOrDefault(Parameter(uri, "q") ?? "");
        }

        var match = RepositoryRoute().Match(path);
        if (!match.Success)
        {
            return null;
        }

        return match.Groups["rest"].Value switch
        {
            "/pulls/1" => "pull-1.json",
            "/pulls/1/comments" => "pull-1-comments.json",
            "/pulls/1/reviews" => "pull-1-reviews.json",
            "/issues/1" => "issue-1.json",
            "/issues/1/comments" => "issue-1-comments.json",
            "/issues/2/comments" => "issue-2-comments.json",
            "/issues/3/comments" => "issue-3-comments.json",
            "/issues/4" => "issue-4.json",
            "/issues/4/comments" => "issue-4-comments.json",
            "/pulls" when string.Equals(Parameter(uri, "head"), Owner + ":test-pr", StringComparison.OrdinalIgnoreCase)
                && Parameter(uri, "state") == "open" => "pulls-head-test-pr.json",
            _ => null,
        };
    }

    private static string? Parameter(Uri uri, string name)
    {
        var found = Regex.Match(uri.Query, $"[?&]{Regex.Escape(name)}=([^&]*)");
        return found.Success ? Uri.UnescapeDataString(found.Groups[1].Value.Replace('+', ' ')) : null;
    }

    // GitHub's names ignore case.
    [GeneratedRegex(@"^/repos/example-gh/bar(?<rest>/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryRoute();
}
