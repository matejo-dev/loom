using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using Loom.Core.Intake;

namespace Loom.Sources.Linear;

/// <summary>The key route's settings: the personal API key, <c>LinearApiKey</c> in <c>secrets.json</c>, or null when none is set.</summary>
public sealed record LinearKeyOptions(string? Key)
{
    // The key stays out of logs and messages that print the options.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Key = ").Append(string.IsNullOrEmpty(Key) ? "(none)" : "***");
        return true;
    }
}

/// <summary>
/// Linear over its GraphQL API with a personal API key: one <c>POST</c> per
/// question to <see cref="Endpoint"/>, the key sent as the <c>Authorization</c> header with no <c>Bearer</c> prefix, and only
/// the read queries this class holds, including the feed's; never a mutation. With no key, every question answers
/// "not available" without a request. A refused key is "credentials"; a rate limit or a 5xx is retried once, then
/// "unreachable". The shapes follow Linear's documentation.
/// </summary>
public sealed class LinearGraphQl(LinearKeyOptions options, Func<HttpClient> http, TimeProvider time) : ILinearAsker
{
    /// <summary>Linear's GraphQL endpoint (from its documentation).</summary>
    public const string Endpoint = "https://api.linear.app/graphql";

    // Every connection is asked for its largest page, 250: Linear's default is 50 (its published schema).
    private const string TeamsQuery = """
        query Teams {
          teams(first: 250) { nodes { id key name } pageInfo { hasNextPage } }
        }
        """;

    private const string IssueFields = "id identifier title url archivedAt team { id } state { name type }";

    private const string IssueQuery = "query Issue($id: String!) { issue(id: $id) { " + IssueFields + " } }";

    // Both scopes use the same States document. The issue's current team and its states come back in one request.
    private const string TeamStates = "states(first: 250) { nodes { id name type } pageInfo { hasNextPage } }";

    private const string StatesQuery = "query States($id: String!, $byIssue: Boolean!) { "
        + "team(id: $id) @skip(if: $byIssue) { " + TeamStates + " } "
        + "issue(id: $id) @include(if: $byIssue) { team { " + TeamStates + " } } }";

    // An archived issue is read too, so that the key route answers "was archived" as the connector route does: the issues
    // list leaves archived ones out unless asked (Linear's published schema). The state history is read from its newest end,
    // the only end the watermark needs.
    // NOTE: more than 250 waiting Linear issues make a second page, which is a format failure on every poll; one person's
    // waiting steps are far fewer, so the read is not split into batches.
    private const string WatchedQuery = "query Watched($ids: [ID!]!) { issues(filter: { id: { in: $ids } }, first: 250, includeArchived: true) { nodes { "
        + IssueFields + " stateHistory(last: 250) { nodes { startedAt state { name type } } }"
        + " } pageInfo { hasNextPage } } }";

    private const string FeedFields = "id identifier title description updatedAt archivedAt state { name type } assignee { id } creator { id }";
    private const string CommentFields = "id body createdAt parentId quotedText issue { id } user { id name }";
    private const string PageInfo = "pageInfo { hasNextPage endCursor }";
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly TimeSpan LongestRetryAfter = TimeSpan.FromMinutes(1);
    private readonly LinearKeyOptions _options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly Func<HttpClient> _http = http ?? throw new ArgumentNullException(nameof(http));
    private readonly TimeProvider _time = time ?? throw new ArgumentNullException(nameof(time));

    public Task<LinearAnswer<IReadOnlyList<LinearTeam>>> TeamsAsync(CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<LinearTeam>>(TeamsQuery, new { }, data =>
            [.. Nodes(LinearJson.Property(data, "teams")).Select(LinearJson.Team)], cancellationToken);

    public Task<LinearAnswer<LinearIssue>> IssueAsync(string id, CancellationToken cancellationToken) =>
        AskAsync(IssueQuery, new { id }, data =>
        {
            var issue = LinearJson.Property(data, "issue");
            return issue.ValueKind == JsonValueKind.Null ? null : Issue(issue);
        }, cancellationToken, issueMayBeMissing: true);

    public Task<LinearAnswer<IReadOnlyList<LinearState>>> StatesAsync(string teamId, CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<LinearState>>(StatesQuery, new { id = teamId, byIssue = false },
            data => States(LinearJson.Property(data, "team")), cancellationToken);

    public Task<LinearAnswer<IReadOnlyList<LinearState>>> StatesOfIssueAsync(string uuid, CancellationToken cancellationToken) =>
        AskAsync(StatesQuery, new { id = uuid, byIssue = true }, data =>
        {
            var issue = LinearJson.Property(data, "issue");
            return issue.ValueKind == JsonValueKind.Null ? null : States(LinearJson.Property(issue, "team"));
        }, cancellationToken, issueMayBeMissing: true);

    public Task<LinearAnswer<IReadOnlyList<LinearIssueRead>>> IssuesAsync(IReadOnlyList<string> uuids, CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<LinearIssueRead>>(WatchedQuery, new { ids = uuids }, data =>
        {
            var issues = new Dictionary<string, LinearIssueRead>(StringComparer.Ordinal);
            var requested = uuids.ToHashSet(StringComparer.Ordinal);
            foreach (var node in Nodes(LinearJson.Property(data, "issues")))
            {
                var issue = Issue(node);
                var history = LinearJson.Rows(LinearJson.Property(LinearJson.Property(node, "stateHistory"), "nodes")).Select(HistoryEntry).OrderBy(entry => entry.At).ToArray();
                if (!requested.Contains(issue.Uuid) || !issues.TryAdd(issue.Uuid, new LinearIssueRead(issue.Uuid, issue, history)))
                {
                    throw new JsonException("Linear returned an unexpected or repeated watched issue.");
                }
            }

            return [.. uuids.Select(uuid => issues.GetValueOrDefault(uuid) ?? new LinearIssueRead(uuid, null, []))];
        }, cancellationToken);

    public async Task<LinearAnswer<LinearWatchedSet>> FeedSetAsync(
        DateTimeOffset? updatedAfter, IReadOnlyList<string> uuids, CancellationToken cancellationToken)
    {
        var dateFilter = updatedAfter is { } instant ? $", updatedAt: {{ gt: \"{LinearJson.FeedInstant(instant)}\" }}" : "";
        var ids = uuids.Count == 0 ? "" : "($ids: [ID!]!)";
        var byId = uuids.Count == 0 ? "" : IssuesById("byId: ", "");
        var assigned = IssueList("assigned", "assignee", dateFilter, "");
        var created = IssueList("created", "creator", dateFilter, "");
        var first = await AskAsync($"query FeedSet{ids} {{ viewer {{ id name displayName }} {assigned} {created} {byId} }}",
            uuids.Count > 0 ? new { ids = uuids } : new object(),
            data => new SetPage(LinearJson.User(LinearJson.Property(data, "viewer")), ReadPage(data, "assigned", Row),
                ReadPage(data, "created", Row), uuids.Count > 0 ? ReadPage(data, "byId", Row) : new([], null)), cancellationToken)
            .ConfigureAwait(false);
        if (first.Failure is { } failure)
        {
            return new(null, failure, []);
        }

        var set = first.Value!;
        failure = await FollowPagesAsync(set.Assigned, "FeedSet", "assigned", "$after: String!", IssueList("assigned", "assignee", dateFilter, ", after: $after"),
            cursor => new { after = cursor }, Row, cancellationToken).ConfigureAwait(false)
            ?? await FollowPagesAsync(set.Created, "FeedSet", "created", "$after: String!", IssueList("created", "creator", dateFilter, ", after: $after"),
                cursor => new { after = cursor }, Row, cancellationToken).ConfigureAwait(false)
            ?? await FollowPagesAsync(set.ById, "FeedSet", "byId", "$ids: [ID!]!, $after: String!", IssuesById("byId: ", ", after: $after"),
                cursor => new { ids = uuids, after = cursor }, Row, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return new(null, failure, []);
        }

        var rows = OrderedRows(set.ById.Rows, uuids);
        return rows is null
            ? LinearAnswer.Failed<LinearWatchedSet>(SourceFailureKind.FormatNotUnderstood, "Linear returned an unexpected or repeated issue.")
            : LinearAnswer.Of(new LinearWatchedSet(set.Me, set.Assigned.Rows, set.Created.Rows, rows));
    }

    public async Task<LinearAnswer<LinearThreads>> CommentsAsync(
        IReadOnlyList<string> commentsOf, IReadOnlyList<string> issuesOf, CancellationToken cancellationToken)
    {
        if (commentsOf.Count == 0 && issuesOf.Count == 0)
        {
            return LinearAnswer.Of(new LinearThreads([], []));
        }

        var variables = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var declarations = new List<string>();
        if (commentsOf.Count > 0)
        {
            declarations.Add("$commentIds: [ID!]!");
            variables.Add("commentIds", commentsOf);
        }

        if (issuesOf.Count > 0)
        {
            declarations.Add("$ids: [ID!]!");
            variables.Add("ids", issuesOf);
        }

        var comments = commentsOf.Count > 0 ? CommentList("") : "";
        var issues = issuesOf.Count > 0 ? IssuesById("", "") : "";
        var query = $"query Comments({string.Join(", ", declarations)}) {{ {comments} {issues} }}";
        var first = await AskAsync(query, variables, data => new ThreadsPage(
            commentsOf.Count > 0 ? ReadPage(data, "comments", Comment) : new([], null),
            issuesOf.Count > 0 ? ReadPage(data, "issues", Row) : new([], null)), cancellationToken).ConfigureAwait(false);
        if (first.Failure is { } failure)
        {
            return new(null, failure, []);
        }

        var threads = first.Value!;
        failure = await FollowPagesAsync(threads.Comments, "Comments", "comments", "$commentIds: [ID!]!, $after: String!", CommentList(", after: $after"),
            cursor => new { commentIds = commentsOf, after = cursor }, Comment, cancellationToken).ConfigureAwait(false)
            ?? await FollowPagesAsync(threads.Issues, "Comments", "issues", "$ids: [ID!]!, $after: String!", IssuesById("", ", after: $after"),
                cursor => new { ids = issuesOf, after = cursor }, Row, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return new(null, failure, []);
        }

        var rows = OrderedRows(threads.Issues.Rows, issuesOf);
        if (rows is null)
        {
            return LinearAnswer.Failed<LinearThreads>(SourceFailureKind.FormatNotUnderstood, "Linear returned an unexpected or repeated issue.");
        }

        var grouped = threads.Comments.Rows.ToLookup(row => row.Uuid, row => row.Comment, StringComparer.Ordinal);
        var requested = commentsOf.ToHashSet(StringComparer.Ordinal);
        if (grouped.Any(group => !requested.Contains(group.Key)))
        {
            return LinearAnswer.Failed<LinearThreads>(SourceFailureKind.FormatNotUnderstood, "Linear returned comments for an issue loom did not ask about.");
        }

        return LinearAnswer.Of(new LinearThreads(
            [.. commentsOf.Select(uuid => new LinearIssueComments(uuid, [.. grouped[uuid].OrderBy(comment => comment.CreatedAt)]))], rows));
    }

    private async Task<SourceFailure?> FollowPagesAsync<T>(
        Page<T> first, string operation, string field, string declarations, string selection,
        Func<string, object> variables, Func<JsonElement, T> read, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = first.Next;
        while (cursor is not null)
        {
            if (!seen.Add(cursor))
            {
                return new(SourceFailureKind.FormatNotUnderstood, "Linear repeated a GraphQL cursor.");
            }

            var page = await AskAsync($"query {operation}({declarations}) {{ {selection} }}", variables(cursor),
                data => ReadPage(data, field, read), cancellationToken).ConfigureAwait(false);
            if (page.Failure is { } failure)
            {
                return failure;
            }

            first.Rows.AddRange(page.Value!.Rows);
            cursor = page.Value.Next;
        }

        return null;
    }

    // The selection and operation are loom's. Only the cutoff is a literal, formatted from a typed instant.
    private static string IssueList(string alias, string role, string dateFilter, string cursor) =>
        $"{alias}: issues(filter: {{ {role}: {{ isMe: {{ eq: true }} }}{dateFilter} }}, first: 250{cursor}) {{ nodes {{ {FeedFields} }} {PageInfo} }}";

    private static string IssuesById(string alias, string cursor) =>
        $"{alias}issues(filter: {{ id: {{ in: $ids }} }}, first: 250, includeArchived: true{cursor}) {{ nodes {{ {FeedFields} }} {PageInfo} }}";

    // Archived comments too, as the issues asked by uuid: an archived issue's last read, or one a plan references, keeps them.
    private static string CommentList(string cursor) =>
        $"comments(filter: {{ issue: {{ id: {{ in: $commentIds }} }} }}, first: 250, includeArchived: true, orderBy: createdAt{cursor}) {{ nodes {{ {CommentFields} }} {PageInfo} }}";

    private static Page<T> ReadPage<T>(JsonElement data, string field, Func<JsonElement, T> read)
    {
        var connection = LinearJson.Property(data, field);
        return new([.. LinearJson.Rows(LinearJson.Property(connection, "nodes")).Select(read)],
            LinearJson.NextCursor(LinearJson.Property(connection, "pageInfo"), "endCursor"));
    }

    private static LinearRowRead[]? OrderedRows(List<LinearIssueRow> rows, IReadOnlyList<string> uuids)
    {
        var indexed = new Dictionary<string, LinearIssueRow>(StringComparer.Ordinal);
        var requested = uuids.ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!requested.Contains(row.Uuid) || !indexed.TryAdd(row.Uuid, row))
            {
                return null;
            }
        }

        return [.. uuids.Select(uuid => new LinearRowRead(uuid, indexed.GetValueOrDefault(uuid)))];
    }

    private static LinearIssueRow Row(JsonElement value)
    {
        var state = LinearJson.Property(value, "state");
        return new(LinearJson.RequiredText(value, "id"), LinearJson.RequiredText(value, "identifier"), LinearJson.RequiredText(value, "title"),
            LinearJson.Text(value, "description"), LinearJson.RequiredText(state, "name"), LinearJson.RequiredText(state, "type"),
            LinearJson.Text(LinearJson.Property(value, "assignee"), "id"), LinearJson.Text(LinearJson.Property(value, "creator"), "id"),
            LinearJson.RequiredInstant(value, "updatedAt"), LinearJson.Instant(value, "archivedAt"));
    }

    private static CommentRow Comment(JsonElement value) => new(
        LinearJson.RequiredText(LinearJson.Property(value, "issue"), "id"), LinearJson.Comment(value, LinearJson.Property(value, "user")));

    private sealed record Page<T>(List<T> Rows, string? Next);

    private sealed record SetPage(LinearUser Me, Page<LinearIssueRow> Assigned, Page<LinearIssueRow> Created, Page<LinearIssueRow> ById);

    private sealed record CommentRow(string Uuid, LinearComment Comment);

    private sealed record ThreadsPage(Page<CommentRow> Comments, Page<LinearIssueRow> Issues);

    private async Task<LinearAnswer<T>> AskAsync<T>(
        string query, object variables, Func<JsonElement, T?> read, CancellationToken cancellationToken, bool issueMayBeMissing = false)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(_options.Key))
        {
            return LinearAnswer.Failed<T>(SourceFailureKind.NotAvailable, "Create a Linear API key with the Read permission and set LinearApiKey in secrets.json.");
        }

        using var client = _http();
        try
        {
            // Only loom's read queries are sent. No response text is copied into
            // diagnostics, since authentication failures could include what was sent.
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
                {
                    Content = JsonContent.Create(new { query, variables }, options: RequestJson),
                };
                if (!_options.Key.All(c => c is > ' ' and <= '~')
                    || !request.Headers.TryAddWithoutValidation("Authorization", _options.Key))
                {
                    return Credentials<T>();
                }

                using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    return Credentials<T>();
                }

                using var document = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                var root = document?.RootElement ?? default;
                var errors = LinearJson.Property(root, "errors") is { ValueKind: JsonValueKind.Array } array
                    ? array.EnumerateArray().ToArray()
                    : [];
                if (errors.Any(error => HasCode(error, "AUTHENTICATION_ERROR")))
                {
                    return Credentials<T>();
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                    || errors.Any(error => HasCode(error, "RATELIMITED")))
                {
                    var retry = response.Headers.RetryAfter;
                    var wait = retry?.Delta ?? (retry?.Date is { } date ? date - _time.GetUtcNow() : TimeSpan.Zero);
                    if (attempt > 0 || wait > LongestRetryAfter)
                    {
                        return Unreachable<T>(response.StatusCode);
                    }

                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                if (issueMayBeMissing && errors.Length > 0 && errors.All(error =>
                    LinearJson.Text(error, "message")?.StartsWith("Entity not found", StringComparison.OrdinalIgnoreCase) == true))
                {
                    return LinearAnswer.Of<T>(null);
                }

                // A query Linear refuses as written is a shape loom does not match, not a network failure.
                if (response.StatusCode == HttpStatusCode.BadRequest)
                {
                    return LinearAnswer.Failed<T>(SourceFailureKind.FormatNotUnderstood, "Linear refused the GraphQL query (HTTP 400).");
                }

                if (!response.IsSuccessStatusCode)
                {
                    return Unreachable<T>(response.StatusCode);
                }

                if (errors.Length > 0 || LinearJson.Property(root, "data") is not { ValueKind: JsonValueKind.Object } data)
                {
                    return LinearAnswer.Failed<T>(SourceFailureKind.FormatNotUnderstood, "The Linear GraphQL query did not return the requested data.");
                }

                return LinearAnswer.Of(read(data));
            }
        }
        catch (JsonException ex)
        {
            // The shape reader's errors name only the expected fields.
            return LinearAnswer.Failed<T>(SourceFailureKind.FormatNotUnderstood, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return LinearAnswer.Failed<T>(SourceFailureKind.Unreachable, "The Linear GraphQL request could not be completed.");
        }
    }

    private static async Task<JsonDocument?> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            // An HTTP failure can have an empty or non-JSON body.
            return null;
        }
    }

    private static bool HasCode(JsonElement error, string code) =>
        string.Equals(LinearJson.Text(LinearJson.Property(error, "extensions"), "code"), code, StringComparison.Ordinal);

    private static LinearAnswer<T> Credentials<T>() where T : class =>
        LinearAnswer.Failed<T>(SourceFailureKind.Credentials, "Linear refused LinearApiKey. Check the key in secrets.json.");

    private static LinearAnswer<T> Unreachable<T>(HttpStatusCode status) where T : class =>
        LinearAnswer.Failed<T>(SourceFailureKind.Unreachable, $"The Linear GraphQL request failed (HTTP {((int)status).ToString(CultureInfo.InvariantCulture)}).");

    private static JsonElement.ArrayEnumerator Nodes(JsonElement connection)
    {
        LinearJson.RequireLastPage(LinearJson.Property(connection, "pageInfo"));
        return LinearJson.Rows(LinearJson.Property(connection, "nodes"));
    }

    private static LinearIssue Issue(JsonElement issue)
    {
        var state = LinearJson.Property(issue, "state");
        return new LinearIssue(
            LinearJson.RequiredText(issue, "id"), LinearJson.RequiredText(issue, "identifier"), LinearJson.RequiredText(issue, "title"),
            LinearJson.RequiredText(issue, "url"), LinearJson.RequiredText(LinearJson.Property(issue, "team"), "id"),
            LinearJson.RequiredText(state, "name"), LinearJson.RequiredText(state, "type"), LinearJson.Instant(issue, "archivedAt"));
    }

    private static IReadOnlyList<LinearState> States(JsonElement team) =>
        [.. Nodes(LinearJson.Property(team, "states")).Select(LinearJson.State)];

    private static LinearHistoryEntry HistoryEntry(JsonElement entry)
    {
        var state = LinearJson.Property(entry, "state");
        return new LinearHistoryEntry(LinearJson.RequiredText(state, "name"), LinearJson.RequiredText(state, "type"), LinearJson.HistoryStart(entry));
    }
}
