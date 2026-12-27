using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Sources.Ado;

/// <summary>
/// The read calls of the Azure DevOps feeds and work tracker, on one
/// poll's <see cref="HttpClient"/>: every request a <c>GET</c> but the WIQL query, a <c>POST</c> that only reads, each with
/// the PAT as Basic authentication and <c>X-TFS-FedAuthRedirect: Suppress</c>, every answer parsed into the few fields
/// the callers read, every failure turned into an <see cref="AdoReadException"/> of its own kinds.
/// </summary>
internal sealed class AdoApi
{
    private const string ApiVersion = "7.1";

    // connectionData refuses api-version=7.1 and answers 7.1-preview.1.
    private const string ConnectionDataApiVersion = "7.1-preview.1";

    // A work item's comments refuse api-version=7.1 without -preview.
    private const string CommentsApiVersion = "7.1-preview.4";

    // The most comments one page asks for; the service may answer fewer, and names the next page with a continuation token.
    private const int CommentsPageSize = 200;

    // The work item feed's one query: the work items assigned to or created by the user, in any project and any state.
    // No state filter: WIQL has no state category, and a closed item's comment can still mention the user.
    private const string WatchedQuery = "SELECT [System.Id] FROM WorkItems WHERE [System.AssignedTo] = @Me OR [System.CreatedBy] = @Me";

    private readonly HttpClient _client;
    private readonly AdoPullRequestOptions _options;
    private readonly TimeProvider _time;
    private readonly string _organization;

    public AdoApi(HttpClient client, AdoPullRequestOptions options, TimeProvider time)
    {
        _client = client;
        _options = options;
        _time = time;
        _organization = "https://dev.azure.com/" + Uri.EscapeDataString(options.Organization);
    }

    /// <summary>The authenticated user: whose PRs are read, and the "you" of the context.</summary>
    public async Task<AdoIdentity> UserAsync(CancellationToken cancellationToken)
    {
        const string What = "the connection data (who the PAT belongs to)";
        using var json = await GetAsync(new Uri($"{_organization}/_apis/connectionData?api-version={ConnectionDataApiVersion}"), What, cancellationToken)
            .ConfigureAwait(false);
        var user = Json.Required(json.RootElement, "authenticatedUser", What);
        return new AdoIdentity(Json.String(user, "id", What), Json.OptionalString(user, "providerDisplayName") ?? "");
    }

    /// <summary>
    /// The active PRs the user created, then those on which the user is a reviewer in person (a PR the user reviews only
    /// through a group is left out), each once, in the order ADO lists them.
    /// </summary>
    public async Task<IReadOnlyList<PrRef>> ActivePullRequestsAsync(AdoIdentity user, CancellationToken cancellationToken)
    {
        var found = new List<PrRef>();
        await ListAsync("searchCriteria.creatorId", user, found, inPerson: false, cancellationToken).ConfigureAwait(false);
        await ListAsync("searchCriteria.reviewerId", user, found, inPerson: true, cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <summary>One PR by id: its title, author, reviewers and whole description (a listing cuts it at 400 characters).</summary>
    public async Task<AdoPullRequest> PullRequestAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var what = $"pull request {pr}";
        using var json = await GetAsync(PullRequestUri(pr, ""), what, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        var reviewers = new List<AdoIdentity>();
        if (Json.OptionalArray(root, "reviewers", what) is { } listed)
        {
            foreach (var reviewer in listed.EnumerateArray())
            {
                reviewers.Add(new AdoIdentity(Json.String(reviewer, "id", what), Json.OptionalString(reviewer, "displayName") ?? ""));
            }
        }

        var author = Json.Required(root, "createdBy", what);
        return new AdoPullRequest(
            Json.String(root, "title", what),
            new AdoIdentity(Json.String(author, "id", what), Json.String(author, "displayName", what)),
            // ADO leaves the field out when the PR has no description.
            Json.OptionalString(root, "description") ?? "",
            reviewers);
    }

    /// <summary>
    /// Every thread of a PR (there is no server-side "since"), with only the comments a person wrote and did not delete,
    /// in the order they were published.
    /// </summary>
    public async Task<IReadOnlyList<AdoThread>> ThreadsAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var what = $"the threads of pull request {pr}";
        using var json = await GetAsync(PullRequestUri(pr, "/threads"), what, cancellationToken).ConfigureAwait(false);
        var threads = new List<AdoThread>();
        foreach (var thread in Json.Array(json.RootElement, "value", what).EnumerateArray())
        {
            threads.Add(Thread(thread, what));
        }

        return threads;
    }

    /// <summary>A PR by id in the organisation, whatever its project and status (work tracker reads).</summary>
    public async Task<AdoWorkReference> PullRequestByIdAsync(int id, CancellationToken cancellationToken)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"pull request {id}");
        using var json = await GetAsync(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"{_organization}/_apis/git/pullrequests/{id}?api-version={ApiVersion}")),
            what,
            cancellationToken).ConfigureAwait(false);
        return Reference(json.RootElement, what);
    }

    /// <summary>A work item by id in the organisation, with its project and title (work tracker reads).</summary>
    public async Task<AdoWorkReference> WorkItemAsync(int id, CancellationToken cancellationToken)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"work item {id}");
        using var json = await GetAsync(
            new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/_apis/wit/workitems/{id}?fields=System.Title,System.TeamProject&api-version={ApiVersion}")),
            what,
            cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        var fields = Json.Required(root, "fields", what);
        return new AdoWorkReference(
            ReferenceKind.WorkItem,
            Json.String(fields, "System.TeamProject", what),
            null,
            Json.Int(root, "id", what),
            Json.String(fields, "System.Title", what));
    }

    /// <summary>The active PRs of a repository whose source branch is <paramref name="branch"/> (work tracker reads).</summary>
    public async Task<IReadOnlyList<AdoWorkReference>> ActivePullRequestsFromBranchAsync(
        string project, string repository, string branch, CancellationToken cancellationToken)
    {
        var what = $"the active pull requests from {branch} in {project}/{repository}";
        using var json = await GetAsync(
            new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/{Uri.EscapeDataString(project)}/_apis/git/repositories/{Uri.EscapeDataString(repository)}/pullrequests?searchCriteria.sourceRefName={Uri.EscapeDataString("refs/heads/" + branch)}&searchCriteria.status=active&api-version={ApiVersion}")),
            what,
            cancellationToken).ConfigureAwait(false);
        return [.. Json.Array(json.RootElement, "value", what).EnumerateArray().Select(pr => Reference(pr, what))];
    }

    /// <summary>The status of a PR (<c>active</c>, <c>completed</c>, <c>abandoned</c>), read by its repository route.</summary>
    public async Task<string> PullRequestStatusAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var what = $"pull request {pr}";
        using var json = await GetAsync(PullRequestUri(pr, ""), what, cancellationToken).ConfigureAwait(false);
        return Json.String(json.RootElement, "status", what);
    }

    /// <summary>
    /// The revision and state of each of at most 200 work items, in one call; an id the organisation
    /// does not have is absent from the answer (<c>errorPolicy=omit</c> answers null in its place).
    /// </summary>
    public async Task<IReadOnlyDictionary<int, (int Rev, string State)>> WorkItemStatesAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"{ids.Count} work items");
        using var json = await GetAsync(
            new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/_apis/wit/workitems?ids={string.Join(',', ids.Select(i => i.ToString(CultureInfo.InvariantCulture)))}&fields=System.State,System.Rev&errorPolicy=omit&api-version={ApiVersion}")),
            what,
            cancellationToken).ConfigureAwait(false);
        var found = new Dictionary<int, (int, string)>();
        foreach (var item in Json.Array(json.RootElement, "value", what).EnumerateArray().Where(i => i.ValueKind != JsonValueKind.Null))
        {
            var fields = Json.Required(item, "fields", what);
            found[Json.Int(item, "id", what)] = (Json.Int(fields, "System.Rev", what), Json.String(fields, "System.State", what));
        }

        return found;
    }

    /// <summary>
    /// The revisions of a work item after its first <paramref name="skip"/>, oldest first, each with its state and when it
    /// was made; one answer, which may hold fewer than all of them.
    /// </summary>
    public async Task<IReadOnlyList<(int Rev, string State, DateTimeOffset Changed)>> RevisionsAsync(
        string project, int id, int skip, CancellationToken cancellationToken)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"the revisions of work item {id}");
        using var json = await GetAsync(
            new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/{Uri.EscapeDataString(project)}/_apis/wit/workItems/{id}/revisions?$skip={skip}&api-version={ApiVersion}")),
            what,
            cancellationToken).ConfigureAwait(false);
        return
        [
            .. Json.Array(json.RootElement, "value", what).EnumerateArray().Select(revision =>
            {
                var fields = Json.Required(revision, "fields", what);
                return (Json.Int(revision, "rev", what), Json.String(fields, "System.State", what), Json.Date(fields, "System.ChangedDate", what));
            }),
        ];
    }

    /// <summary>The project and type of a work item.</summary>
    public async Task<(string Project, string Type)> WorkItemTypeAsync(int id, CancellationToken cancellationToken)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"work item {id}");
        using var json = await GetAsync(
            new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/_apis/wit/workitems/{id}?fields=System.TeamProject,System.WorkItemType&api-version={ApiVersion}")),
            what,
            cancellationToken).ConfigureAwait(false);
        var fields = Json.Required(json.RootElement, "fields", what);
        return (Json.String(fields, "System.TeamProject", what), Json.String(fields, "System.WorkItemType", what));
    }

    /// <summary>The states of a work item type, in the type's order, each with its category.</summary>
    public async Task<IReadOnlyList<WorkItemTypeState>> TypeStatesAsync(string project, string type, CancellationToken cancellationToken)
    {
        var what = $"the states of the work item type {type} in {project}";
        using var json = await GetAsync(
            new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/{Uri.EscapeDataString(project)}/_apis/wit/workitemtypes/{Uri.EscapeDataString(type)}/states?api-version={ApiVersion}")),
            what,
            cancellationToken).ConfigureAwait(false);
        return
        [
            .. Json.Array(json.RootElement, "value", what).EnumerateArray()
                .Select(state => new WorkItemTypeState(Json.String(state, "name", what), Json.String(state, "category", what))),
        ];
    }

    /// <summary>
    /// The ids of the work items assigned to the user or created by the user, in every project of the organisation, by one
    /// WIQL query posted at the organisation's level. The query is loom's own, so the answer
    /// the service gives to a query it cannot read (400) is <see cref="SourceFailureKind.FormatNotUnderstood"/>.
    /// </summary>
    public async Task<IReadOnlyList<int>> WatchedWorkItemIdsAsync(CancellationToken cancellationToken)
    {
        const string What = "the query of the work items assigned to or created by the user";
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["query"] = WatchedQuery });
        using var json = await ReadAsync(
            HttpMethod.Post, new Uri($"{_organization}/_apis/wit/wiql?api-version={ApiVersion}"), body, What, cancellationToken).ConfigureAwait(false);
        return [.. Json.Array(json.RootElement, "workItems", What).EnumerateArray().Select(item => Json.Int(item, "id", What)).Distinct()];
    }

    /// <summary>
    /// At most <see cref="AdoWorkItemFeed.MaxIdsPerRead"/> work items by id, with the fields the work item feed reads, in one
    /// call. With <c>errorPolicy=omit</c> an id the PAT cannot read (deleted, moved out of reach, never there) is absent
    /// from the answer rather than failing the whole call.
    /// </summary>
    public async Task<IReadOnlyList<AdoWatchedWorkItem>> WatchedWorkItemsAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"{ids.Count} work items");

        // NOTE: no fields= here. With it the service answers multilineFieldsFormat empty, whatever the formats are (seen on
        // 7.1 and 7.2-preview.3), and a markdown description could not be told from an HTML one.
        // Without it the id and the revision are beside the fields, not among them.
        using var json = await GetAsync(
            new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/_apis/wit/workitems?ids={string.Join(',', ids.Select(i => i.ToString(CultureInfo.InvariantCulture)))}&errorPolicy=omit&api-version={ApiVersion}")),
            what,
            cancellationToken).ConfigureAwait(false);
        var found = new List<AdoWatchedWorkItem>();
        foreach (var item in Json.Array(json.RootElement, "value", what).EnumerateArray().Where(i => i.ValueKind != JsonValueKind.Null))
        {
            var fields = Json.Required(item, "fields", what);

            // The service leaves out a field with no value: no description, no assignee.
            found.Add(new AdoWatchedWorkItem(
                Json.Int(item, "id", what),
                Json.String(fields, "System.TeamProject", what),
                Json.Int(item, "rev", what),
                Json.Date(fields, "System.ChangedDate", what),
                Json.String(fields, "System.Title", what),
                Json.String(fields, "System.WorkItemType", what),
                Json.String(fields, "System.State", what),
                Json.OptionalString(fields, "System.Description") ?? "",
                !(item.TryGetProperty("multilineFieldsFormat", out var formats) && formats.ValueKind == JsonValueKind.Object
                    && string.Equals(Json.OptionalString(formats, "System.Description"), "markdown", StringComparison.OrdinalIgnoreCase)),
                Json.OptionalObject(fields, "System.AssignedTo", what) is { } assignee ? Identity(assignee, what) : null,
                Identity(Json.Required(fields, "System.CreatedBy", what), what)));
        }

        return found;
    }

    /// <summary>
    /// Every comment of a work item that is not deleted, oldest first, read page after page while the service gives a
    /// continuation token. The route needs the project and a <c>-preview</c> api-version.
    /// </summary>
    public async Task<IReadOnlyList<AdoWorkItemComment>> WorkItemCommentsAsync(string project, int id, CancellationToken cancellationToken)
    {
        var what = string.Create(CultureInfo.InvariantCulture, $"the comments of work item {id} in {project}");
        var comments = new Dictionary<int, AdoWorkItemComment>();
        var listed = new HashSet<int>();
        string? token = null;
        do
        {
            var page = token is null ? "" : "&continuationToken=" + Uri.EscapeDataString(token);
            var uri = new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/{Uri.EscapeDataString(project)}/_apis/wit/workItems/{id}/comments?$top={CommentsPageSize}&order=asc{page}&api-version={CommentsApiVersion}"));
            using var json = await GetAsync(uri, what, cancellationToken).ConfigureAwait(false);
            var listedNew = false;
            foreach (var comment in Json.Array(json.RootElement, "comments", what).EnumerateArray())
            {
                listedNew |= listed.Add(Json.Int(comment, "id", what));
                if (WorkItemComment(comment, what) is { } read)
                {
                    comments.TryAdd(read.Id, read);
                }
            }

            // A page none of whose comments is new, counted before any is left out, means the service ignored the token:
            // stop rather than ask for ever. A page of comments left out is not that.
            var next = Json.OptionalString(json.RootElement, "continuationToken");
            token = listedNew && !string.IsNullOrEmpty(next) ? next : null;
        }
        while (token is not null);

        return [.. comments.Values.OrderBy(c => c.Created).ThenBy(c => c.Id)];
    }

    // One comment as the feed reads it; null for a deleted one or one with no text (deleted comments are not asked for,
    // and one returned all the same is dropped).
    private static AdoWorkItemComment? WorkItemComment(JsonElement comment, string what)
    {
        var text = Json.OptionalString(comment, "text");
        if (Json.OptionalBool(comment, "isDeleted") || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var mentioned = new List<string>();
        if (Json.OptionalArray(comment, "mentions", what) is { } mentions)
        {
            foreach (var mention in mentions.EnumerateArray())
            {
                if (Json.OptionalString(mention, "targetId") is { Length: > 0 } target)
                {
                    mentioned.Add(target);
                }
            }
        }

        return new AdoWorkItemComment(
            Json.Int(comment, "id", what),
            Identity(Json.Required(comment, "createdBy", what), what),
            Json.Date(comment, "createdDate", what),
            text,
            string.Equals(Json.OptionalString(comment, "format"), "html", StringComparison.OrdinalIgnoreCase),
            mentioned);
    }

    private static AdoIdentity Identity(JsonElement identity, string what) =>
        new(Json.OptionalString(identity, "id") ?? "", Json.String(identity, "displayName", what));

    private static AdoWorkReference Reference(JsonElement pr, string what)
    {
        var repository = Json.Required(pr, "repository", what);
        return new AdoWorkReference(
            ReferenceKind.PullRequest,
            Json.String(Json.Required(repository, "project", what), "name", what),
            Json.String(repository, "name", what),
            Json.Int(pr, "pullRequestId", what),
            Json.String(pr, "title", what));
    }

    private static AdoThread Thread(JsonElement thread, string what)
    {
        var comments = new List<AdoComment>();
        foreach (var comment in Json.Array(thread, "comments", what).EnumerateArray())
        {
            if (Json.OptionalBool(comment, "isDeleted")
                || string.Equals(Json.OptionalString(comment, "commentType"), "system", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A comment with no text has nothing to analyse.
            var content = Json.OptionalString(comment, "content");
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var author = Json.Required(comment, "author", what);
            comments.Add(new AdoComment(
                Json.Int(comment, "id", what),
                new AdoIdentity(Json.OptionalString(author, "id") ?? "", Json.String(author, "displayName", what)),
                Json.Date(comment, "publishedDate", what),
                content));
        }

        string? file = null;
        int? line = null;
        int? endLine = null;
        if (thread.TryGetProperty("threadContext", out var context) && context.ValueKind == JsonValueKind.Object)
        {
            file = Json.OptionalString(context, "filePath");

            // The right side is the PR's version of the file; the left side only for lines the PR deleted.
            var right = Json.OptionalLine(context, "rightFileStart", what);
            line = right ?? Json.OptionalLine(context, "leftFileStart", what);
            endLine = right is not null ? Json.OptionalLine(context, "rightFileEnd", what) : Json.OptionalLine(context, "leftFileEnd", what);
        }

        return new AdoThread(
            Json.Int(thread, "id", what),
            Json.Date(thread, "lastUpdatedDate", what),
            Json.OptionalBool(thread, "isDeleted"),
            Json.OptionalString(thread, "status"),
            file,
            line,
            endLine,
            [.. comments.OrderBy(c => c.Published)]);
    }

    private async Task ListAsync(
        string criterion, AdoIdentity user, List<PrRef> found, bool inPerson, CancellationToken cancellationToken)
    {
        var what = $"the list of the active pull requests by {(inPerson ? "reviewer" : "creator")}";
        var listedHere = new HashSet<PrRef>();
        for (var skip = 0; ; skip += AdoPullRequestFeed.PageSize)
        {
            var uri = new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"{_organization}/_apis/git/pullrequests?{criterion}={Uri.EscapeDataString(user.Id)}&searchCriteria.status=active&$top={AdoPullRequestFeed.PageSize}&$skip={skip}&api-version={ApiVersion}"));
            using var json = await GetAsync(uri, what, cancellationToken).ConfigureAwait(false);
            var page = Json.Array(json.RootElement, "value", what);
            var listedNew = false;
            foreach (var listed in page.EnumerateArray())
            {
                var repository = Json.Required(listed, "repository", what);
                var pr = new PrRef(
                    Json.String(Json.Required(repository, "project", what), "name", what),
                    Json.String(repository, "name", what),
                    Json.Int(listed, "pullRequestId", what));
                listedNew |= listedHere.Add(pr);

                // The reviewer search may expand groups: a PR is kept only when the user is among its reviewers in person.
                if (inPerson && !Reviewers(listed, what).Contains(user.Id, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!found.Contains(pr))
                {
                    found.Add(pr);
                }
            }

            // A short page is the last one. A full page none of whose PRs is new to this listing, counted before any
            // filter, means ADO ignored $skip: stop rather than ask for the same page for ever. A full page the filters
            // emptied is not that, and the next one is read.
            if (page.GetArrayLength() < AdoPullRequestFeed.PageSize || !listedNew)
            {
                return;
            }
        }
    }

    private static IEnumerable<string> Reviewers(JsonElement listed, string what) =>
        Json.OptionalArray(listed, "reviewers", what) is { } reviewers
            ? [.. reviewers.EnumerateArray().Select(r => Json.String(r, "id", what))]
            : [];

    private Uri PullRequestUri(PrRef pr, string rest) => new(string.Create(
        CultureInfo.InvariantCulture,
        $"{_organization}/{Uri.EscapeDataString(pr.Project)}/_apis/git/repositories/{Uri.EscapeDataString(pr.Repository)}/pullRequests/{pr.Id}{rest}?api-version={ApiVersion}"));

    private Task<JsonDocument> GetAsync(Uri uri, string what, CancellationToken cancellationToken) =>
        ReadAsync(HttpMethod.Get, uri, null, what, cancellationToken);

    /// <summary>
    /// One read, retried once on 429 and 5xx after <c>Retry-After</c> (at once without one, not at all when it asks for more
    /// than <see cref="AdoPullRequestFeed.LongestRetryAfter"/>): a <c>GET</c>, or the <c>POST</c> of a query with its JSON
    /// <paramref name="body"/>.
    /// </summary>
    private async Task<JsonDocument> ReadAsync(HttpMethod method, Uri uri, string? body, string what, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            // The wait is counted from when the request left, so that it does not depend on how long the answer took to
            // be handled; the difference is the request's round trip.
            var sentAt = _time.GetUtcNow();
            using var response = await SendAsync(method, uri, body, what, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500)
            {
                var wait = RetryAfter(response, sentAt);
                if (attempt > 1)
                {
                    throw new AdoReadException(SourceFailureKind.Unreachable, $"Azure DevOps answered {status} to the read of {what}, twice.");
                }

                if (wait > AdoPullRequestFeed.LongestRetryAfter)
                {
                    throw new AdoReadException(
                        SourceFailureKind.Unreachable,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Azure DevOps answered {status} to the read of {what} and asked to wait {wait.TotalSeconds:0} seconds; the next poll tries again."));
                }

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NonAuthoritativeInformation)
            {
                throw Refused(what, status.ToString(CultureInfo.InvariantCulture));
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new AdoReadException(SourceFailureKind.NotFound, $"Azure DevOps does not know {what} (404) in the organisation {_options.Organization}.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new AdoReadException(
                    SourceFailureKind.FormatNotUnderstood,
                    $"Azure DevOps answered {status} to the read of {what}, which loom does not expect: the service may have changed.");
            }

            // Without a valid PAT, ADO may answer a sign-in page instead of JSON.
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                throw Refused(what, "a page that is not JSON");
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
                throw new AdoReadException(SourceFailureKind.FormatNotUnderstood, $"Azure DevOps answered the read of {what} with JSON loom cannot parse.");
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, string? body, string what, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + _options.Pat)));
        request.Headers.Add("X-TFS-FedAuthRedirect", "Suppress");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new AdoReadException(SourceFailureKind.Unreachable, $"Azure DevOps cannot be reached for the read of {what}: {ex.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AdoReadException(SourceFailureKind.Unreachable, $"Azure DevOps did not answer the read of {what} in time.");
        }
    }

    private TimeSpan RetryAfter(HttpResponseMessage response, DateTimeOffset sentAt)
    {
        var header = response.Headers.RetryAfter;
        var until = header?.Delta is { } delta ? sentAt + delta
            : header?.Date is { } date ? date
            : sentAt;
        var wait = until - _time.GetUtcNow();
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    // The detail names the setting, never the PAT.
    private AdoReadException Refused(string what, string answer) => new(
        SourceFailureKind.Credentials,
        $"Azure DevOps refused the PAT (AdoPat in secrets.json) for {what}, answering {answer}: check that it has not expired and that it is scoped to the organisation {_options.Organization} with Code (Read) and Work Items (Read).");

    /// <summary>Reads the few fields the feed needs; a field missing or of another type is a shape loom does not know.</summary>
    private static class Json
    {
        public static JsonElement Required(JsonElement element, string name, string what) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
                ? value
                : throw Unknown(what, name, "present");

        public static string String(JsonElement element, string name, string what) =>
            Required(element, name, what) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : throw Unknown(what, name, "a string");

        public static int Int(JsonElement element, string name, string what) =>
            Required(element, name, what) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number)
                ? number
                : throw Unknown(what, name, "a number");

        public static DateTimeOffset Date(JsonElement element, string name, string what) =>
            Required(element, name, what) is { ValueKind: JsonValueKind.String } value && value.TryGetDateTimeOffset(out var date)
                ? date
                : throw Unknown(what, name, "a date");

        public static JsonElement Array(JsonElement element, string name, string what) =>
            Required(element, name, what) is { ValueKind: JsonValueKind.Array } value ? value : throw Unknown(what, name, "a list");

        public static JsonElement? OptionalArray(JsonElement element, string name, string what) =>
            element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
                ? value.ValueKind == JsonValueKind.Array ? value : throw Unknown(what, name, "a list")
                : null;

        public static JsonElement? OptionalObject(JsonElement element, string name, string what) =>
            element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
                ? value.ValueKind == JsonValueKind.Object ? value : throw Unknown(what, name, "an object")
                : null;

        public static string? OptionalString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        public static bool OptionalBool(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        public static int? OptionalLine(JsonElement context, string name, string what) =>
            context.TryGetProperty(name, out var position) && position.ValueKind == JsonValueKind.Object ? Int(position, "line", what) : null;

        private static AdoReadException Unknown(string what, string field, string expected) => new(
            SourceFailureKind.FormatNotUnderstood,
            $"Azure DevOps answered the read of {what} in a shape loom does not know: '{field}' is not {expected}. The service may have changed.");
    }
}

/// <summary>A read of Azure DevOps that failed, with its kind and a detail that never holds the PAT.</summary>
internal sealed class AdoReadException(SourceFailureKind kind, string detail) : Exception(detail)
{
    public SourceFailureKind Kind { get; } = kind;
}

/// <summary>Where a pull request is: the names ADO gives its project and repository, and its id.</summary>
internal sealed record PrRef(string Project, string Repository, int Id)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Id} in {Project}/{Repository}");
}

/// <summary>
/// A PR or work item a work tracker lookup found, as ADO names it: its project, its repository for a PR (null
/// for a work item), its id and its title.
/// </summary>
internal sealed record AdoWorkReference(ReferenceKind Kind, string Project, string? Repository, int Id, string Title);

/// <summary>A person, or a group, as ADO names it.</summary>
internal sealed record AdoIdentity(string Id, string DisplayName);

/// <summary>A PR read by id.</summary>
internal sealed record AdoPullRequest(string Title, AdoIdentity Author, string Description, IReadOnlyList<AdoIdentity> Reviewers);

/// <summary>A thread, with only the comments a person wrote and did not delete.</summary>
internal sealed record AdoThread(
    int Id, DateTimeOffset LastUpdated, bool IsDeleted, string? Status, string? File, int? Line, int? EndLine, IReadOnlyList<AdoComment> Comments);

/// <summary>A comment a person wrote, with its id within its thread.</summary>
internal sealed record AdoComment(int Id, AdoIdentity Author, DateTimeOffset Published, string Content);

/// <summary>A work item of the work item feed's set, read by id with the fields the feed reads.</summary>
/// <param name="Description">Its description as stored: HTML when <paramref name="DescriptionIsHtml"/>, markdown otherwise; empty when it has none.</param>
/// <param name="DescriptionIsHtml">False when the service says the description is markdown.</param>
/// <param name="AssignedTo">Who it is assigned to; null when it is unassigned.</param>
internal sealed record AdoWatchedWorkItem(
    int Id,
    string Project,
    int Rev,
    DateTimeOffset Changed,
    string Title,
    string Type,
    string State,
    string Description,
    bool DescriptionIsHtml,
    AdoIdentity? AssignedTo,
    AdoIdentity CreatedBy);

/// <summary>A work item's comment that is not deleted, with the ids of the people it mentions as the service lists them.</summary>
/// <param name="Text">Its text as stored: HTML when <paramref name="IsHtml"/>, markdown otherwise.</param>
internal sealed record AdoWorkItemComment(int Id, AdoIdentity Author, DateTimeOffset Created, string Text, bool IsHtml, IReadOnlyList<string> Mentioned);
