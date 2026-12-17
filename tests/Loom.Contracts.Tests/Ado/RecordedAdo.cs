using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The recorded mode of the PR feed's contract suite: answers each read with the fixture file of its route, under
/// <c>Ado/Fixtures</c>. A test can swap a file for another, which is how a PR grows between two polls.
/// </summary>
/// <remarks>
/// The fixtures of the work item reads (<c>work-items.json</c>, <c>work-item-4512*.json</c>,
/// <c>work-item-type-bug-states.json</c>) and <c>pull-request-1301-completed.json</c> were written from Microsoft Learn's
/// documented shapes. The fixtures of the work item feed
/// (<c>wiql.json</c>, <c>work-items-watched*.json</c>, <c>work-item-46*-comments*.json</c>) are hand-written in the service's
/// shapes, with invented content (<see cref="AdoWorkItemSample"/>). The WIQL query is the one
/// <c>POST</c> answered; a read of several work items that names one of the work item fixture's ids is answered from it with only
/// the ids asked, as <c>errorPolicy=omit</c> answers; a work item's comments asked with a <c>continuationToken</c> are
/// answered with its <c>-page2</c> file.
/// </remarks>
internal sealed partial class RecordedAdo : HttpMessageHandler
{
    /// <summary>The ids of <c>work-items-watched.json</c>: a read naming one of them is the work item feed's.</summary>
    private static readonly HashSet<int> WatchedSetIds = [4620, 4630, 4640, 4650];

    private readonly Dictionary<string, string> _swapped = new(StringComparer.Ordinal);
    private readonly List<Uri> _requests = [];
    private readonly Lock _lock = new();

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Ado", "Fixtures");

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

    /// <summary>From now on, the route that answers <paramref name="file"/> answers <paramref name="instead"/>.</summary>
    public RecordedAdo Use(string file, string instead)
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
            file = FileOf(uri);
            if (file is not null && _swapped.TryGetValue(file, out var instead))
            {
                file = instead;
            }
        }

        var path = file is null ? null : Path.Combine(Folder, file);
        var method = string.Equals(file, "wiql.json", StringComparison.Ordinal) ? HttpMethod.Post : HttpMethod.Get;
        return Task.FromResult(path is not null && File.Exists(path) && request.Method == method
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Answer(File.ReadAllText(path, Encoding.UTF8), uri), Encoding.UTF8, "application/json"),
            }
            : new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"$id":"1","innerException":null,"message":"TF401180: The requested pull request was not found.","typeKey":"GitPullRequestNotFoundException","errorCode":0,"eventId":3000}""", Encoding.UTF8, "application/json"),
            });
    }

    // The batch read answers only the ids asked, as the service does with errorPolicy=omit.
    private static string Answer(string json, Uri uri)
    {
        if (!uri.AbsolutePath.EndsWith("/_apis/wit/workitems", StringComparison.OrdinalIgnoreCase) || !json.Contains("System.Description", StringComparison.Ordinal))
        {
            return json;
        }

        var asked = Ids(uri);
        var root = JsonNode.Parse(json)!.AsObject();
        var kept = root["value"]!.AsArray().Where(i => asked.Contains(i!["id"]!.GetValue<int>())).Select(i => i!.DeepClone()).ToArray();
        root["value"] = new JsonArray(kept);
        root["count"] = kept.Length;
        return root.ToJsonString();
    }

    private static HashSet<int> Ids(Uri uri)
    {
        var query = Uri.UnescapeDataString(uri.Query);
        var ids = Regex.Match(query, @"[?&]ids=(?<ids>[0-9,]+)");
        return ids.Success
            ? [.. ids.Groups["ids"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(i => int.Parse(i, CultureInfo.InvariantCulture))]
            : [];
    }

    private static string? FileOf(Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (path.EndsWith("/_apis/connectionData", StringComparison.OrdinalIgnoreCase))
        {
            return "connection-data.json";
        }

        if (path.EndsWith("/_apis/wit/wiql", StringComparison.OrdinalIgnoreCase))
        {
            return "wiql.json";
        }

        if (CommentsRoute().Match(path) is { Success: true } comments)
        {
            var commented = int.Parse(comments.Groups["id"].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            return Uri.UnescapeDataString(uri.Query).Contains("continuationToken=", StringComparison.OrdinalIgnoreCase)
                ? $"work-item-{commented}-comments-page2.json"
                : $"work-item-{commented}-comments.json";
        }

        if (path.EndsWith("/_apis/git/pullrequests", StringComparison.OrdinalIgnoreCase))
        {
            var query = Uri.UnescapeDataString(uri.Query);
            return query.Contains("searchCriteria.creatorId=", StringComparison.OrdinalIgnoreCase) ? "pull-requests-created.json"
                : query.Contains("searchCriteria.reviewerId=", StringComparison.OrdinalIgnoreCase) ? "pull-requests-reviewer.json"
                : null;
        }

        // The work item reads: several by id, one by id, its revisions, its type's states. A file answers
        // whatever page or ids are asked: these fixtures serve first reads only.
        if (path.EndsWith("/_apis/wit/workitems", StringComparison.OrdinalIgnoreCase))
        {
            return Ids(uri).Overlaps(WatchedSetIds) ? "work-items-watched.json" : "work-items.json";
        }

        if (WorkItemRoute().Match(path) is { Success: true } item)
        {
            var itemId = int.Parse(item.Groups["id"].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            return item.Groups["revisions"].Success ? $"work-item-{itemId}-revisions.json" : $"work-item-{itemId}.json";
        }

        if (TypeStatesRoute().Match(path) is { Success: true } type)
        {
            return $"work-item-type-{type.Groups["type"].Value.ToLowerInvariant().Replace(' ', '-')}-states.json";
        }

        var match = PullRequestRoute().Match(path);
        if (!match.Success)
        {
            return null;
        }

        var id = int.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        return match.Groups["threads"].Success ? $"threads-{id}.json" : $"pull-request-{id}.json";
    }

    [GeneratedRegex(@"/[^/]+/_apis/wit/workItems/(?<id>\d+)/comments$", RegexOptions.IgnoreCase)]
    private static partial Regex CommentsRoute();

    [GeneratedRegex(@"/_apis/git/repositories/[^/]+/pullRequests/(?<id>\d+)(?<threads>/threads)?$", RegexOptions.IgnoreCase)]
    private static partial Regex PullRequestRoute();

    [GeneratedRegex(@"/_apis/wit/workitems/(?<id>\d+)(?<revisions>/revisions)?$", RegexOptions.IgnoreCase)]
    private static partial Regex WorkItemRoute();

    [GeneratedRegex(@"/_apis/wit/workitemtypes/(?<type>[^/]+)/states$", RegexOptions.IgnoreCase)]
    private static partial Regex TypeStatesRoute();
}
