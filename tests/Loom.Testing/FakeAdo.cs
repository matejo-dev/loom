using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Loom.Testing;

/// <summary>
/// Azure DevOps as the PR feed sees it, in memory: an <see cref="HttpMessageHandler"/> that answers the read calls of
/// the PR review threads with JSON in the shapes of the fixtures under
/// <c>Loom.Contracts.Tests/Ado/Fixtures</c>, which follow the service's responses. Pull requests, threads
/// and comments are added by the test; failures are injected per path.
/// </summary>
/// <remarks>
/// What it reproduces of the real service: the organisation-level listing by creator and by
/// reviewer, active PRs only unless asked otherwise; the description cut at 400 characters in a listing and whole by id;
/// <c>connectionData</c> refusing an <c>api-version</c> without <c>-preview</c>; a request without the right PAT answered
/// 203 with an HTML sign-in page, or 401 with JSON when it carries <c>X-TFS-FedAuthRedirect: Suppress</c>; threads of
/// system comments with no status. What it assumes: a listing page holds at most 101 PRs when <c>$top</c> is not given,
/// and the reviewer search returns a PR the user reviews only through a group when the test says so
/// (<see cref="FakePullRequest.GroupReviewer"/> with <c>userInGroup</c>), the worst case for the feed's own check.
/// The work item reads (a work item's revisions, a type's states) follow Microsoft Learn's documented
/// shapes: revisions oldest first after <c>$skip</c>, at most 200 in one answer, each with every
/// field. The other reads follow the service: the WIQL query, a <c>POST</c> at the
/// organisation's level that answers across projects, the one request the fake accepts that is not a <c>GET</c>; several
/// work items by id, at most 200 (201 is answered 500), failing whole with 404 on an unknown id unless
/// <c>errorPolicy=omit</c>, which leaves it out of the answer; the description as HTML and the assignee left out when
/// empty; a work item's comments only under its project and with a <c>-preview</c> api-version, newest first unless
/// <c>order=asc</c>, paged with <c>continuationToken</c>, each with its <c>mentions[]</c> and its format, HTML or markdown.
/// The fake understands one WIQL query only: the work items assigned to the user, created by the user, or both, as
/// <c>[System.AssignedTo] = @Me</c> and <c>[System.CreatedBy] = @Me</c> joined by <c>OR</c>; any other query is answered
/// 400, as the service answers a query it cannot read.
/// </remarks>
public sealed class FakeAdo : HttpMessageHandler
{
    /// <summary>The PAT the fake accepts unless a test sets another.</summary>
    public const string DefaultPat = "fake-ado-pat-0000000000000000000000000000000000000";

    private const int DefaultTop = 101;

    private static readonly string[] UserFields = ["authenticatedUser", "authorizedUser"];

    private readonly Lock _lock = new();
    private readonly List<FakePullRequest> _pullRequests = [];
    private readonly List<FakeWorkItem> _workItems = [];
    private readonly List<FakeAdoRequest> _requests = [];

    // The states of each work item type with their categories, as the Agile process template has them; a test may set others.
    private readonly Dictionary<string, IReadOnlyList<(string Name, string Category)>> _typeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Task"] = [("New", "Proposed"), ("Active", "InProgress"), ("Closed", "Completed"), ("Removed", "Removed")],
        ["Bug"] = [("New", "Proposed"), ("Active", "InProgress"), ("Resolved", "Resolved"), ("Closed", "Completed"), ("Removed", "Removed")],
        ["User Story"] = [("New", "Proposed"), ("Active", "InProgress"), ("Resolved", "Resolved"), ("Closed", "Completed"), ("Removed", "Removed")],
    };
    private readonly List<Override> _overrides = [];

    public FakeAdo(string organization = "example", AdoPerson? user = null)
    {
        Organization = organization;
        User = user ?? AdoPerson.Dario;
    }

    /// <summary>The organisation, the first segment of every path.</summary>
    public string Organization { get; }

    /// <summary>The authenticated user, whom <c>connectionData</c> names.</summary>
    public AdoPerson User { get; }

    /// <summary>The PAT a request must carry.</summary>
    public string Pat { get; set; } = DefaultPat;

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<FakeAdoRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Adds a pull request, active, with no reviewer and no thread.</summary>
    public FakePullRequest PullRequest(
        int id, string project, string repository, string title, AdoPerson author, DateTimeOffset created, string description = "")
    {
        var pr = new FakePullRequest(this, id, project, repository, title, author, created, description);
        lock (_lock)
        {
            _pullRequests.Add(pr);
        }

        return pr;
    }

    /// <summary>
    /// Adds a work item, created in <paramref name="state"/> at <paramref name="created"/> (by default 2026-10-01): its first
    /// revision. Unless the test says otherwise it is created by someone other than <see cref="User"/>, unassigned and with
    /// no description, so that the work item feed does not read it.
    /// </summary>
    public FakeWorkItem WorkItem(
        int id,
        string project,
        string title,
        string type = "Task",
        string state = "Active",
        DateTimeOffset? created = null,
        AdoPerson? createdBy = null,
        AdoPerson? assignedTo = null,
        string description = "")
    {
        var item = new FakeWorkItem(
            id,
            project,
            title,
            type,
            state,
            created ?? new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero),
            createdBy ?? (Same(User.Id, AdoPerson.Anna.Id) ? AdoPerson.Sara : AdoPerson.Anna),
            assignedTo,
            description);
        lock (_lock)
        {
            _workItems.Add(item);
        }

        return item;
    }

    /// <summary>The pull request added with <paramref name="id"/>.</summary>
    public FakePullRequest PullRequestById(int id)
    {
        lock (_lock)
        {
            return _pullRequests.Single(p => p.Id == id);
        }
    }

    /// <summary>The work item added with <paramref name="id"/>.</summary>
    public FakeWorkItem WorkItemById(int id)
    {
        lock (_lock)
        {
            return _workItems.Single(i => i.Id == id);
        }
    }

    /// <summary>Deletes the work item: from now on the service does not know it.</summary>
    public void DeleteWorkItem(int id)
    {
        lock (_lock)
        {
            _workItems.RemoveAll(i => i.Id == id);
        }
    }

    /// <summary>
    /// The most comments one page of a work item's comments holds, whatever <c>$top</c> asks; 200 unless a test lowers it to
    /// see the reader follow <c>continuationToken</c>.
    /// </summary>
    public int MaxCommentsPerPage { get; set; } = 200;

    /// <summary>The work item type <paramref name="type"/> has <paramref name="states"/>, each with its category, in this order.</summary>
    public FakeAdo TypeStates(string type, params (string Name, string Category)[] states)
    {
        lock (_lock)
        {
            _typeStates[type] = states;
        }

        return this;
    }

    /// <summary>
    /// The next <paramref name="times"/> requests whose path contains <paramref name="pathFragment"/> (ignoring case) are
    /// answered with <paramref name="status"/>, a JSON error body, and a <c>Retry-After</c> header when given.
    /// </summary>
    public FakeAdo Fail(string pathFragment, HttpStatusCode status, int times = int.MaxValue, string? retryAfter = null) =>
        Respond(pathFragment, times, () =>
        {
            var response = Json(status, ErrorBody($"TF400000: the fake answered {(int)status}."));
            if (retryAfter is not null)
            {
                response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            }

            return response;
        });

    /// <summary>
    /// The next <paramref name="times"/> requests whose path contains <paramref name="pathFragment"/> (ignoring case) are
    /// answered with this body, as JSON: a shape the feed may not know.
    /// </summary>
    public FakeAdo Answer(string pathFragment, string json, int times = int.MaxValue) =>
        Respond(pathFragment, times, () => Json(HttpStatusCode.OK, json));

    /// <summary>The next requests whose path contains <paramref name="pathFragment"/> are answered by <paramref name="response"/>.</summary>
    public FakeAdo Respond(string pathFragment, int times, Func<HttpResponseMessage> response)
    {
        lock (_lock)
        {
            _overrides.Add(new Override(pathFragment, times, response));
        }

        return this;
    }

    /// <summary>The requests whose path contains <paramref name="pathFragment"/>, ignoring case.</summary>
    public IReadOnlyList<FakeAdoRequest> RequestsTo(string pathFragment) =>
        [.. Requests.Where(r => r.Uri.AbsolutePath.Contains(pathFragment, StringComparison.OrdinalIgnoreCase))];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var recorded = new FakeAdoRequest(
            request.Method,
            request.RequestUri!,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-TFS-FedAuthRedirect", out var redirect) ? string.Join(",", redirect) : null,
            body);
        lock (_lock)
        {
            _requests.Add(recorded);
            return Answer(recorded);
        }
    }

    // Called under the lock.
    private HttpResponseMessage Answer(FakeAdoRequest request)
    {
        if (!Authorized(request.Authorization))
        {
            return string.Equals(request.FedAuthRedirect, "Suppress", StringComparison.OrdinalIgnoreCase)
                ? Json(HttpStatusCode.Unauthorized, ErrorBody("TF400813: The user is not authorized to access this resource."))
                : new HttpResponseMessage(HttpStatusCode.NonAuthoritativeInformation)
                {
                    Content = new StringContent("<html><head><title>Azure DevOps Services | Sign In</title></head><body></body></html>", Encoding.UTF8, "text/html"),
                };
        }

        var path = request.Uri.AbsolutePath;

        // The WIQL query only reads, but is a POST; every other request must be a GET.
        var wiql = path.TrimEnd('/').EndsWith("/_apis/wit/wiql", StringComparison.OrdinalIgnoreCase);
        if (request.Method != HttpMethod.Get && !(wiql && request.Method == HttpMethod.Post))
        {
            return Json(HttpStatusCode.MethodNotAllowed, ErrorBody("The fake answers reads only."));
        }

        var injected = _overrides.FirstOrDefault(o => o.Times > 0 && path.Contains(o.PathFragment, StringComparison.OrdinalIgnoreCase));
        if (injected is not null)
        {
            injected.Times--;
            return injected.Response();
        }

        var query = Query(request.Uri);
        if (!query.TryGetValue("api-version", out var version))
        {
            return Json(HttpStatusCode.BadRequest, ErrorBody("No api-version was supplied for the request."));
        }

        var segments = path.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (segments.Length < 3 || !Same(segments[0], Organization))
        {
            return NotFound("TF200016: The following project does not exist.");
        }

        // {org}/_apis/connectionData
        if (segments is [_, "_apis", var resource] && Same(resource, "connectionData"))
        {
            return version == "7.1-preview.1" || version == "7.1-preview"
                ? Json(HttpStatusCode.OK, ConnectionData())
                : Json(HttpStatusCode.BadRequest, ErrorBody(
                    $"The requested version \"{version}\" of the resource is under preview. The -preview flag must be supplied in the api-version for such requests."));
        }

        // {org}/_apis/wit/wiql: the WIQL query, a POST, at the organisation's level
        if (segments is [_, "_apis", var wiqlWit, var wiqlName] && Same(wiqlWit, "wit") && Same(wiqlName, "wiql"))
        {
            return request.Method == HttpMethod.Post
                ? Wiql(request.Body)
                : Json(HttpStatusCode.MethodNotAllowed, ErrorBody("The requested resource does not support http method 'GET'."));
        }

        // {org}/_apis/git/pullrequests
        if (segments is [_, "_apis", var git, var prs] && Same(git, "git") && Same(prs, "pullrequests"))
        {
            return Json(HttpStatusCode.OK, Listing(query));
        }

        // {org}/_apis/git/pullrequests/{id}: a PR by id in the organisation, whatever its status
        if (segments is [_, "_apis", var git2, var prs2, var byId] && Same(git2, "git") && Same(prs2, "pullrequests")
            && int.TryParse(byId, NumberStyles.None, CultureInfo.InvariantCulture, out var prId))
        {
            return _pullRequests.FirstOrDefault(p => p.Id == prId) is { } found
                ? Json(HttpStatusCode.OK, Write(w => found.WriteJson(w, Organization, whole: true)))
                : NotFound($"TF401180: The requested pull request was not found.");
        }

        // {org}/_apis/wit/workitems?ids=…: several work items at once
        if (segments is [_, "_apis", var witBatch, var workItemsBatch] && Same(witBatch, "wit") && Same(workItemsBatch, "workitems"))
        {
            return WorkItemsJson(query);
        }

        // {org}/{project}/_apis/wit/workItems/{id}/revisions
        if (segments is [_, var revProject, var revApis, var revWit, var revItems, var revId, var revisions]
            && Same(revApis, "_apis") && Same(revWit, "wit") && Same(revItems, "workitems") && Same(revisions, "revisions")
            && int.TryParse(revId, NumberStyles.None, CultureInfo.InvariantCulture, out var revisedId))
        {
            return _workItems.FirstOrDefault(i => i.Id == revisedId && Same(i.Project, revProject)) is { } revised
                ? Json(HttpStatusCode.OK, RevisionsJson(revised, query))
                : NotFound($"TF401232: Work item {revisedId.ToString(CultureInfo.InvariantCulture)} does not exist, or you do not have permissions to read it.");
        }

        // {org}/{project}/_apis/wit/workItems/{id}/comments: only under the project, and only with a -preview api-version
        if (segments is [_, var commentsProject, var commentsApis, var commentsWit, var commentsItems, var commentsId, var comments]
            && Same(commentsApis, "_apis") && Same(commentsWit, "wit") && Same(commentsItems, "workitems") && Same(comments, "comments")
            && int.TryParse(commentsId, NumberStyles.None, CultureInfo.InvariantCulture, out var commentedId))
        {
            if (!version.Contains("-preview", StringComparison.OrdinalIgnoreCase))
            {
                return Json(HttpStatusCode.BadRequest, ErrorBody(
                    $"The requested version \"{version}\" of the resource is under preview. The -preview flag must be supplied in the api-version for such requests. For example: \"{version}-preview\""));
            }

            return _workItems.FirstOrDefault(i => i.Id == commentedId && Same(i.Project, commentsProject)) is { } commented
                ? Json(HttpStatusCode.OK, CommentsJson(commented, query))
                : NotFound($"TF401231: Work item {commentedId.ToString(CultureInfo.InvariantCulture)} does not exist.");
        }

        // {org}/_apis/wit/workItems/{id}/comments: without the project the service answers an HTML page
        if (segments is [_, "_apis", var noProjectWit, var noProjectItems, _, var noProjectComments]
            && Same(noProjectWit, "wit") && Same(noProjectItems, "workitems") && Same(noProjectComments, "comments"))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("<html><head><title>The resource cannot be found.</title></head></html>", Encoding.UTF8, "text/html"),
            };
        }

        // {org}/{project}/_apis/wit/workitemtypes/{type}/states
        if (segments is [_, _, var typeApis, var typeWit, var types, var typeName, var states]
            && Same(typeApis, "_apis") && Same(typeWit, "wit") && Same(types, "workitemtypes") && Same(states, "states"))
        {
            return _typeStates.FirstOrDefault(t => Same(t.Key, typeName)) is { Value: { } known }
                ? Json(HttpStatusCode.OK, StatesJson(known))
                : NotFound($"VS402323: Work item type {typeName} does not exist.");
        }

        // {org}/_apis/wit/workitems/{id}
        if (segments is [_, "_apis", var wit, var workItems, var wiText] && Same(wit, "wit") && Same(workItems, "workitems")
            && int.TryParse(wiText, NumberStyles.None, CultureInfo.InvariantCulture, out var wiId))
        {
            return _workItems.FirstOrDefault(i => i.Id == wiId) is { } item
                ? Json(HttpStatusCode.OK, WorkItemJson(item, query))
                : NotFound($"TF401232: Work item {wiId.ToString(CultureInfo.InvariantCulture)} does not exist, or you do not have permissions to read it.");
        }

        // {org}/{project}/_apis/git/repositories/{repo}/pullrequests: a repository's PRs, by source branch and status
        if (segments.Length == 7 && Same(segments[2], "_apis") && Same(segments[3], "git") && Same(segments[4], "repositories")
            && Same(segments[6], "pullrequests"))
        {
            return Json(HttpStatusCode.OK, RepositoryListing(segments[1], segments[5], query));
        }

        // {org}/{project}/_apis/git/repositories/{repo}/pullRequests/{id}[/threads]
        if (segments.Length is 8 or 9 && Same(segments[2], "_apis") && Same(segments[3], "git") && Same(segments[4], "repositories")
            && Same(segments[6], "pullRequests") && int.TryParse(segments[7], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            var pr = _pullRequests.FirstOrDefault(p => p.Id == id && p.IsIn(segments[1], segments[5]));
            if (pr is null)
            {
                return NotFound("TF401180: The requested pull request was not found.");
            }

            if (segments.Length == 8)
            {
                return Json(HttpStatusCode.OK, Write(w => pr.WriteJson(w, Organization, whole: true)));
            }

            if (Same(segments[8], "threads"))
            {
                return Json(HttpStatusCode.OK, Write(w => pr.WriteThreads(w, Organization)));
            }
        }

        return NotFound("The fake does not know this resource.");
    }

    private bool Authorized(string? authorization) =>
        authorization is not null
        && authorization == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + Pat));

    private string ConnectionData() => Write(w =>
    {
        w.WriteStartObject();
        foreach (var name in UserFields)
        {
            w.WriteStartObject(name);
            w.WriteString("id", User.Id);
            w.WriteString("providerDisplayName", User.DisplayName);
            w.WriteBoolean("isActive", true);
            w.WriteNumber("metaTypeId", 0);
            w.WriteNumber("resourceVersion", 2);
            w.WriteEndObject();
        }

        w.WriteString("instanceId", "0c6a1d5e-4b7f-4e2a-9d3c-8f1b2a3c4d5e");
        w.WriteString("deploymentId", "7e8f9a0b-1c2d-4e3f-8a4b-5c6d7e8f9a0b");
        w.WriteString("deploymentType", "hosted");
        w.WriteEndObject();
    });

    private string Listing(Dictionary<string, string> query)
    {
        var status = query.GetValueOrDefault("searchCriteria.status", "active");
        var top = query.TryGetValue("$top", out var t) ? int.Parse(t, CultureInfo.InvariantCulture) : DefaultTop;
        var skip = query.TryGetValue("$skip", out var s) ? int.Parse(s, CultureInfo.InvariantCulture) : 0;
        IEnumerable<FakePullRequest> found = _pullRequests.Where(p => status == "all" || p.Status == status);
        if (query.TryGetValue("searchCriteria.creatorId", out var creator))
        {
            found = found.Where(p => Same(p.Author.Id, creator));
        }

        if (query.TryGetValue("searchCriteria.reviewerId", out var reviewer))
        {
            found = found.Where(p => p.Reviews(reviewer));
        }

        // ADO lists the newest first.
        var page = found.OrderByDescending(p => p.Id).Skip(skip).Take(top).ToList();
        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("value");
            foreach (var pr in page)
            {
                pr.WriteJson(w, Organization, whole: false);
            }

            w.WriteEndArray();
            w.WriteNumber("count", page.Count);
            w.WriteEndObject();
        });
    }

    private string RepositoryListing(string project, string repository, Dictionary<string, string> query)
    {
        var status = query.GetValueOrDefault("searchCriteria.status", "active");
        IEnumerable<FakePullRequest> found = _pullRequests.Where(p => p.IsIn(project, repository) && (status == "all" || p.Status == status));
        if (query.TryGetValue("searchCriteria.sourceRefName", out var source))
        {
            found = found.Where(p => string.Equals("refs/heads/" + p.SourceBranch, source, StringComparison.Ordinal));
        }

        var page = found.OrderByDescending(p => p.Id).ToList();
        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("value");
            foreach (var pr in page)
            {
                pr.WriteJson(w, Organization, whole: false);
            }

            w.WriteEndArray();
            w.WriteNumber("count", page.Count);
            w.WriteEndObject();
        });
    }

    // The shape of GET wit/workitems/{id} with a fields list: only the fields asked for, under "fields".
    private string WorkItemJson(FakeWorkItem item, Dictionary<string, string> query) => Write(w => WriteWorkItem(w, item, query));

    // Every field the fake knows, in the order the service writes them, each as it writes it; a field with no value (no
    // description, no assignee) is left out, as the service leaves it out.
    private IEnumerable<(string Name, Action<Utf8JsonWriter>? Write)> Fields(FakeWorkItem item) =>
    [
        ("System.Id", w => w.WriteNumber("System.Id", item.Id)),
        ("System.TeamProject", w => w.WriteString("System.TeamProject", item.Project)),
        ("System.Rev", w => w.WriteNumber("System.Rev", item.Rev)),
        ("System.WorkItemType", w => w.WriteString("System.WorkItemType", item.Type)),
        ("System.State", w => w.WriteString("System.State", item.State)),
        ("System.AssignedTo", item.AssignedTo is { } assignee
            ? w =>
            {
                w.WritePropertyName("System.AssignedTo");
                FakeWorkItem.WriteIdentity(w, assignee, Organization);
            }
            : null),
        ("System.CreatedBy", w =>
        {
            w.WritePropertyName("System.CreatedBy");
            FakeWorkItem.WriteIdentity(w, item.CreatedBy, Organization);
        }),
        ("System.ChangedDate", w => w.WriteString("System.ChangedDate", Date(item.ChangedDate))),
        ("System.CommentCount", w => w.WriteNumber("System.CommentCount", item.Comments.Count(c => !c.IsDeleted))),
        ("System.Title", w => w.WriteString("System.Title", item.Title)),
        ("System.Description", item.Description.Length > 0 ? w => w.WriteString("System.Description", item.Description) : null),
    ];

    private void WriteWorkItem(Utf8JsonWriter w, FakeWorkItem item, Dictionary<string, string> query)
    {
        // Only the fields asked for, or every field when none is named, but for the id and the revision: the service then
        // gives those beside the fields only.
        var asked = query.TryGetValue("fields", out var f) ? f.Split(',').Select(n => n.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        w.WriteStartObject();
        w.WriteNumber("id", item.Id);
        w.WriteNumber("rev", item.Rev);
        w.WriteStartObject("fields");
        foreach (var (name, write) in Fields(item))
        {
            if (write is not null && (asked is null ? name is not ("System.Id" or "System.Rev") : asked.Contains(name)))
            {
                write(w);
            }
        }

        w.WriteEndObject();
        // The service says the formats only when the request names no field.
        w.WriteStartObject("multilineFieldsFormat");
        if (asked is null && item.Description.Length > 0)
        {
            w.WriteString("System.Description", item.DescriptionFormat);
        }

        w.WriteEndObject();
        w.WriteString("url", $"https://dev.azure.com/{Organization}/_apis/wit/workItems/{item.Id.ToString(CultureInfo.InvariantCulture)}");
        w.WriteEndObject();
    }

    // The shape of GET wit/workitems?ids=…: one entry per id found, in the order asked. An id the
    // organisation does not have fails the whole call with 404, unless errorPolicy=omit leaves it out of the answer. At
    // most 200 ids: 201 is answered 500.
    private HttpResponseMessage WorkItemsJson(Dictionary<string, string> query)
    {
        var ids = query.GetValueOrDefault("ids", "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(i => int.Parse(i, NumberStyles.None, CultureInfo.InvariantCulture)).ToList();
        if (ids.Count == 0)
        {
            return Json(HttpStatusCode.BadRequest, ErrorBody("VS403474: The number of work item ids must be between 1 and 200."));
        }

        if (ids.Count > 200)
        {
            return Json(HttpStatusCode.InternalServerError, ErrorBody(
                $"VS403474: You requested {ids.Count.ToString(CultureInfo.InvariantCulture)} work items which exceeds the limit of 200"));
        }

        var found = ids.Select(id => _workItems.FirstOrDefault(i => i.Id == id)).ToList();
        var omit = string.Equals(query.GetValueOrDefault("errorPolicy"), "omit", StringComparison.OrdinalIgnoreCase);
        if (!omit && found.IndexOf(null) is var missing and >= 0)
        {
            return NotFound($"TF401232: Work item {ids[missing].ToString(CultureInfo.InvariantCulture)} does not exist, or you do not have permissions to read it.");
        }

        var answered = found.OfType<FakeWorkItem>().ToList();
        return Json(HttpStatusCode.OK, Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("count", answered.Count);
            w.WriteStartArray("value");
            foreach (var item in answered)
            {
                WriteWorkItem(w, item, query);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }));
    }

    // POST wit/wiql: the ids of the work items the query selects, across every project, each with
    // its URL. Only the user's own query is understood: assigned to the user, created by the user, or either.
    private HttpResponseMessage Wiql(string? body)
    {
        string? text = null;
        try
        {
            using var json = JsonDocument.Parse(body ?? "");
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("query", out var q)
                && q.ValueKind == JsonValueKind.String)
            {
                text = q.GetString();
            }
        }
        catch (JsonException)
        {
            text = null;
        }

        var query = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
        var assigned = query.Contains("[System.AssignedTo] = @Me", StringComparison.OrdinalIgnoreCase);
        var created = query.Contains("[System.CreatedBy] = @Me", StringComparison.OrdinalIgnoreCase);
        var either = query.Contains("[System.AssignedTo] = @Me OR [System.CreatedBy] = @Me", StringComparison.OrdinalIgnoreCase)
            || query.Contains("[System.CreatedBy] = @Me OR [System.AssignedTo] = @Me", StringComparison.OrdinalIgnoreCase);
        if (!query.StartsWith("SELECT [System.Id] FROM WorkItems WHERE ", StringComparison.OrdinalIgnoreCase)
            || !(assigned || created) || (assigned && created && !either))
        {
            return Json(HttpStatusCode.BadRequest, ErrorBody("The query object must provide valid WIQL."));
        }

        var selected = _workItems
            .Where(i => (assigned && i.AssignedTo is { } a && Same(a.Id, User.Id)) || (created && Same(i.CreatedBy.Id, User.Id)))
            .OrderBy(i => i.Id)
            .ToList();
        return Json(HttpStatusCode.OK, Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("queryType", "flat");
            w.WriteString("queryResultType", "workItem");
            w.WriteString("asOf", "2026-11-04T12:00:00.000Z");
            w.WriteStartArray("columns");
            w.WriteStartObject();
            w.WriteString("referenceName", "System.Id");
            w.WriteString("name", "ID");
            w.WriteString("url", $"https://dev.azure.com/{Organization}/_apis/wit/fields/System.Id");
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteStartArray("workItems");
            foreach (var item in selected)
            {
                w.WriteStartObject();
                w.WriteNumber("id", item.Id);
                w.WriteString("url", $"https://dev.azure.com/{Organization}/_apis/wit/workItems/{item.Id.ToString(CultureInfo.InvariantCulture)}");
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }));
    }

    // GET {project}/_apis/wit/workItems/{id}/comments: newest first unless order=asc; at most
    // $top (and MaxCommentsPerPage) on a page, the next page named by a continuationToken, the createdDate of its first
    // comment, and its nextPage URL; deleted comments only with includeDeleted=true.
    private string CommentsJson(FakeWorkItem item, Dictionary<string, string> query)
    {
        var ascending = string.Equals(query.GetValueOrDefault("order"), "asc", StringComparison.OrdinalIgnoreCase);
        var deleted = string.Equals(query.GetValueOrDefault("includeDeleted"), "true", StringComparison.OrdinalIgnoreCase);
        var all = item.Comments.Where(c => deleted || !c.IsDeleted).ToList();
        var ordered = ascending
            ? all.OrderBy(c => c.At).ThenBy(c => c.Id).ToList()
            : all.OrderByDescending(c => c.At).ThenByDescending(c => c.Id).ToList();
        if (query.TryGetValue("continuationToken", out var token)
            && DateTimeOffset.TryParse(token, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var from))
        {
            ordered = [.. ordered.Where(c => ascending ? c.At >= from : c.At <= from)];
        }

        var top = Math.Min(
            query.TryGetValue("$top", out var t) ? int.Parse(t, NumberStyles.None, CultureInfo.InvariantCulture) : 200,
            MaxCommentsPerPage);
        var page = ordered.Take(top).ToList();
        var next = ordered.Count > top ? ordered[top] : null;
        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("totalCount", all.Count);
            w.WriteNumber("count", page.Count);
            w.WriteStartArray("comments");
            foreach (var comment in page)
            {
                item.WriteComment(w, comment, Organization);
            }

            w.WriteEndArray();
            if (next is not null)
            {
                var nextToken = next.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
                w.WriteString(
                    "nextPage",
                    $"https://dev.azure.com:443/{Organization}/{item.ProjectId}/_apis/wit/workItems/{item.Id.ToString(CultureInfo.InvariantCulture)}/comments?continuationToken={Uri.EscapeDataString(nextToken)}&%24top={top.ToString(CultureInfo.InvariantCulture)}");
                w.WriteString("continuationToken", nextToken);
            }

            w.WriteEndObject();
        });
    }

    // The shape of GET wit/workItems/{id}/revisions (Learn, "Revisions - List"): every field of each revision, oldest first,
    // after the first $skip revisions; at most 200 in one answer.
    private string RevisionsJson(FakeWorkItem item, Dictionary<string, string> query)
    {
        var skip = query.TryGetValue("$skip", out var s) ? int.Parse(s, CultureInfo.InvariantCulture) : 0;
        var page = item.Revisions.Skip(skip).Take(200).ToList();
        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("count", page.Count);
            w.WriteStartArray("value");
            foreach (var revision in page)
            {
                w.WriteStartObject();
                w.WriteNumber("id", item.Id);
                w.WriteNumber("rev", revision.Rev);
                w.WriteStartObject("fields");
                w.WriteNumber("System.Id", item.Id);
                w.WriteString("System.TeamProject", item.Project);
                w.WriteNumber("System.Rev", revision.Rev);
                w.WriteString("System.WorkItemType", item.Type);
                w.WriteString("System.State", revision.State);
                w.WriteString("System.ChangedDate", Date(revision.ChangedAt));
                w.WriteString("System.Title", item.Title);
                w.WriteEndObject();
                w.WriteString("url", $"https://dev.azure.com/{Organization}/_apis/wit/workItems/{item.Id.ToString(CultureInfo.InvariantCulture)}/revisions/{revision.Rev.ToString(CultureInfo.InvariantCulture)}");
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    // The shape of GET wit/workitemtypes/{type}/states (Learn, "Work Item Type States - List").
    private static string StatesJson(IReadOnlyList<(string Name, string Category)> states) => Write(w =>
    {
        w.WriteStartObject();
        w.WriteNumber("count", states.Count);
        w.WriteStartArray("value");
        foreach (var (name, category) in states)
        {
            w.WriteStartObject();
            w.WriteString("name", name);
            w.WriteString("color", "b2b2b2");
            w.WriteString("category", category);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    });

    private static Dictionary<string, string> Query(Uri uri)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = pair.IndexOf('=', StringComparison.Ordinal);
            var key = Uri.UnescapeDataString(at < 0 ? pair : pair[..at]);
            query[key] = at < 0 ? "" : Uri.UnescapeDataString(pair[(at + 1)..]);
        }

        return query;
    }

    internal static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static string Date(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFF'Z'", CultureInfo.InvariantCulture);

    internal static string Write(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static HttpResponseMessage NotFound(string message) => Json(HttpStatusCode.NotFound, ErrorBody(message));

    private static string ErrorBody(string message) => Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("$id", "1");
        w.WriteNull("innerException");
        w.WriteString("message", message);
        w.WriteString("typeName", "Microsoft.TeamFoundation.Fake.FakeException, Microsoft.TeamFoundation.Fake");
        w.WriteString("typeKey", "FakeException");
        w.WriteNumber("errorCode", 0);
        w.WriteNumber("eventId", 3000);
        w.WriteEndObject();
    });

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Override(string pathFragment, int times, Func<HttpResponseMessage> response)
    {
        public string PathFragment { get; } = pathFragment;

        public int Times { get; set; } = times;

        public Func<HttpResponseMessage> Response { get; } = response;
    }
}

/// <summary>One request the fake received.</summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Uri">The full address.</param>
/// <param name="Authorization">The <c>Authorization</c> header, or null.</param>
/// <param name="FedAuthRedirect">The <c>X-TFS-FedAuthRedirect</c> header, or null.</param>
/// <param name="Body">The body, or null.</param>
public sealed record FakeAdoRequest(HttpMethod Method, Uri Uri, string? Authorization, string? FedAuthRedirect, string? Body);

/// <summary>A person or group as ADO names it: an id, a display name and a unique name.</summary>
public sealed record AdoPerson(string Id, string DisplayName, string UniqueName, bool IsGroup = false)
{
    /// <summary>The user of every fake: the name the daemon's tests give as <c>UserName</c>.</summary>
    public static readonly AdoPerson Dario = new("5d1e6f7a-2b3c-4d4e-8f5a-6b7c8d9e0f1a", "Dario Conti", "dario.conti@example.com");

    public static readonly AdoPerson Anna = new("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", "Anna Ferri", "anna.ferri@example.com");

    public static readonly AdoPerson Luca = new("b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e", "Luca Moretti", "luca.moretti@example.com");

    public static readonly AdoPerson Sara = new("c3d4e5f6-a7b8-4c9d-8e1f-2a3b4c5d6e7f", "Sara Galli", "sara.galli@example.com");

    public static readonly AdoPerson Marco = new("d4e5f6a7-b8c9-4d0e-9f2a-3b4c5d6e7f80", "Marco Bianchi", "marco.bianchi@example.com");

    /// <summary>A group of reviewers, as ADO names a project's group.</summary>
    public static AdoPerson Group(string project, string name) =>
        new(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(project + "\\" + name))[..16]).ToString(),
            $"[{project}]\\{name}", $"vstfs:///Classification/TeamProject/{project}\\{name}", IsGroup: true);
}
