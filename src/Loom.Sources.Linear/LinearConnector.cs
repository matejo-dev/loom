using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Sources.Linear;

/// <summary>The connector route's settings.</summary>
/// <param name="Model">
/// The model every call is pinned to: <c>Operations:ReadLinear:Model</c>, by default the calendar read's.
/// </param>
/// <param name="ProjectsFolder">
/// Claude Code's projects folder, where it writes a tool result too large for the stream: loom reads such a file only
/// from the folder of its own call, and deletes it.
/// </param>
public sealed record LinearConnectorOptions(string Model, string ProjectsFolder);

/// <summary>
/// Linear through Claude Code's Linear connector: <c>claude -p</c> calls in stream
/// mode through the read-only connector every connector read shares, its three read tools alone allowed and every
/// other tool and server denied. One run per question; the watched issues are one run with one
/// <c>get_issue</c> call per issue. Every argument is loom's, and each run's calls are checked by code: the tool asked, with
/// exactly its arguments, each issue once, nothing else.
/// </summary>
[SuppressMessage("Reliability", "CA1001", Justification = "The semaphore's wait handle is never used, so it holds nothing to dispose.")]
public sealed class LinearConnector : ILinearAsker
{
    private readonly ReadOnlyConnector _connector;
    private readonly ReadOnlyConnector _feedConnector;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <summary>The connector's name as claude.ai gives it.</summary>
    public const string Server = "Linear";

    /// <summary>The prefix of the Linear connector's tools in Claude Code.</summary>
    public const string ServerPrefix = "mcp__claude_ai_Linear__";

    /// <summary>The tool that lists the workspace's teams.</summary>
    public const string ListTeamsTool = ServerPrefix + "list_teams";

    /// <summary>The tool that lists a team's states.</summary>
    public const string ListStatesTool = ServerPrefix + "list_issue_statuses";

    /// <summary>The tool that reads one issue.</summary>
    public const string GetIssueTool = ServerPrefix + "get_issue";

    /// <summary>The fields of an issue a lookup and a team's states ask for.</summary>
    public static readonly IReadOnlyList<string> IssueFields = ["id", "uuid", "title", "url", "status", "statusType", "teamId", "archivedAt"];

    /// <summary>The fields of a watched issue: those of a lookup and its state history.</summary>
    public static readonly IReadOnlyList<string> WatchedFields = [.. IssueFields, "stateHistory"];

    private const string GetUserTool = ServerPrefix + "get_user";
    private const string ListIssuesTool = ServerPrefix + "list_issues";
    private const string ListCommentsTool = ServerPrefix + "list_comments";
    private static readonly IReadOnlyList<string> FeedFields =
        ["id", "uuid", "title", "description", "status", "statusType", "assigneeId", "createdById", "updatedAt", "archivedAt"];
    private static readonly JsonElement MeInput = JsonSerializer.SerializeToElement(new { query = "me" });

    public LinearConnector(ClaudeCodeRunner runner, LinearConnectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(options);
        _connector = new ReadOnlyConnector(runner, options.Model, Server, [ListTeamsTool, ListStatesTool, GetIssueTool], options.ProjectsFolder);
        // The feed and tracker probe and keep their own allowed tools.
        _feedConnector = new ReadOnlyConnector(runner, options.Model, Server,
            [GetUserTool, ListIssuesTool, GetIssueTool, ListCommentsTool], options.ProjectsFolder);
    }

    public bool LookupsCostARun => true;

    // The tool's largest page, asked explicitly: asked with no arguments, the model fills in the tool's default limit of 50, and
    // the exact-arguments check then refuses the call.
    private static readonly JsonElement TeamsInput = JsonSerializer.SerializeToElement(new { limit = 250 });

    public Task<LinearAnswer<IReadOnlyList<LinearTeam>>> TeamsAsync(CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<LinearTeam>>(ListTeamsTool, [TeamsInput], answers =>
        {
            var value = answers[0];
            LinearJson.RequireLastPage(value);
            return [.. LinearJson.Rows(LinearJson.Property(value, "teams")).Select(LinearJson.Team)];
        }, cancellationToken);

    public Task<LinearAnswer<LinearIssue>> IssueAsync(string id, CancellationToken cancellationToken) =>
        AskAsync(GetIssueTool, [IssueInput(id, IssueFields)], answers =>
            answers[0].ValueKind == JsonValueKind.Null ? null : Issue(answers[0], id), cancellationToken);

    public Task<LinearAnswer<IReadOnlyList<LinearState>>> StatesAsync(string teamId, CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<LinearState>>(ListStatesTool, [JsonSerializer.SerializeToElement(new { team = teamId })],
            answers => [.. LinearJson.Rows(answers[0]).Select(LinearJson.State)], cancellationToken);

    public Task<LinearAnswer<IReadOnlyList<LinearIssueRead>>> IssuesAsync(IReadOnlyList<string> uuids, CancellationToken cancellationToken) =>
        uuids.Count == 0 ? Task.FromResult(LinearAnswer.Of<IReadOnlyList<LinearIssueRead>>([]))
            : AskAsync<IReadOnlyList<LinearIssueRead>>(GetIssueTool,
                uuids.Select(uuid => IssueInput(uuid, WatchedFields)).ToArray(),
                answers => [.. uuids.Select((uuid, index) => WatchedIssue(uuid, answers[index]))], cancellationToken);

    public async Task<LinearAnswer<LinearWatchedSet>> FeedSetAsync(
        DateTimeOffset? updatedAfter, IReadOnlyList<string> uuids, CancellationToken cancellationToken)
    {
        var first = await AskAsync(_feedConnector,
            [new(GetUserTool, MeInput), IssueList("assignee", updatedAfter, null), IssueList("creator", updatedAfter, null), .. IssueReads(uuids)],
            answers => new SetPage(LinearJson.User(answers[0]), ReadPage(answers[1], "issues", Row), ReadPage(answers[2], "issues", Row),
                ReadRows(uuids, answers, start: 3)), cancellationToken).ConfigureAwait(false);
        if (first.Failure is { } failure)
        {
            return new(null, failure, first.Calls);
        }

        var set = first.Value!;
        var calls = new List<ProviderCall>(first.Calls);
        failure = await FollowPagesAsync(set.Assigned, cursor => IssueList("assignee", updatedAfter, cursor), "issues", Row, calls, cancellationToken)
            .ConfigureAwait(false)
            ?? await FollowPagesAsync(set.Created, cursor => IssueList("creator", updatedAfter, cursor), "issues", Row, calls, cancellationToken)
                .ConfigureAwait(false);
        return failure is null ? new(new(set.Me, set.Assigned.Rows, set.Created.Rows, set.ByUuid), null, calls) : new(null, failure, calls);
    }

    public async Task<LinearAnswer<LinearThreads>> CommentsAsync(
        IReadOnlyList<string> commentsOf, IReadOnlyList<string> issuesOf, CancellationToken cancellationToken)
    {
        if (commentsOf.Count == 0 && issuesOf.Count == 0)
        {
            return LinearAnswer.Of(new LinearThreads([], []));
        }

        var requested = commentsOf.Distinct(StringComparer.Ordinal).ToArray();
        var first = await AskAsync(_feedConnector,
            [.. requested.Select(uuid => CommentList(uuid, null)), .. IssueReads(issuesOf)], answers =>
            {
                var issues = ReadRows(issuesOf, answers, requested.Length);
                // An issue deleted since the set was read has no comments: none, as on the key route, rather than a failure
                // of every moved issue. The next set read finds it gone.
                return new ThreadsPage([.. requested.Select((uuid, index) =>
                    answers[index].ValueKind == JsonValueKind.Null
                        ? new Page<LinearComment>([], null) : ReadPage(answers[index], "comments", Comment))], issues);
            }, cancellationToken, allowMissingComments: true).ConfigureAwait(false);
        if (first.Failure is { } failure)
        {
            return new(null, failure, first.Calls);
        }

        var threads = first.Value!;
        var calls = new List<ProviderCall>(first.Calls);
        var comments = new Dictionary<string, LinearIssueComments>(StringComparer.Ordinal);
        for (var index = 0; index < requested.Length; index++)
        {
            var uuid = requested[index];
            var page = threads.Comments[index];
            failure = await FollowPagesAsync(page, cursor => CommentList(uuid, cursor), "comments", Comment, calls, cancellationToken)
                .ConfigureAwait(false);
            if (failure is not null)
            {
                return new(null, failure, calls);
            }

            comments.Add(uuid, new(uuid, [.. page.Rows.OrderBy(comment => comment.CreatedAt)]));
        }

        return new(new([.. commentsOf.Select(uuid => comments[uuid])], threads.Issues), null, calls);
    }

    // Each continuation asks only the list with more rows.
    private async Task<SourceFailure?> FollowPagesAsync<T>(
        Page<T> first, Func<string, ToolRequest> request, string field, Func<JsonElement, T> read,
        List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = first.Next;
        while (cursor is not null)
        {
            if (!seen.Add(cursor))
            {
                return new(SourceFailureKind.FormatNotUnderstood, "Linear repeated a list cursor.");
            }

            var page = await AskAsync(_feedConnector, [request(cursor)], answers => ReadPage(answers[0], field, read), cancellationToken)
                .ConfigureAwait(false);
            calls.AddRange(page.Calls);
            if (page.Failure is { } failure)
            {
                return failure;
            }

            first.Rows.AddRange(page.Value!.Rows);
            cursor = page.Value.Next;
        }

        return null;
    }

    private Task<LinearAnswer<T>> AskAsync<T>(
        string tool, JsonElement[] inputs, Func<JsonElement[], T?> read, CancellationToken cancellationToken) where T : class =>
        AskAsync(_connector, [.. inputs.Select(input => new ToolRequest(tool, input))], read, cancellationToken);

    private async Task<LinearAnswer<T>> AskAsync<T>(
        ReadOnlyConnector connector, ToolRequest[] requests, Func<JsonElement[], T?> read, CancellationToken cancellationToken,
        bool allowMissingComments = false) where T : class
    {
        // A poll and a command can both ask. The probe, read and check share one deny list.
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await AskOnceAsync(connector, requests, read, allowMissingComments, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    // Check the whole set of tool calls before reading any result.
    private static async Task<LinearAnswer<T>> AskOnceAsync<T>(
        ReadOnlyConnector connector, ToolRequest[] requests, Func<JsonElement[], T?> read, bool allowMissingComments,
        CancellationToken cancellationToken) where T : class
    {
        if (await connector.EnsureProbedAsync(cancellationToken).ConfigureAwait(false) is { } probe)
        {
            return new(null, Failure(probe), []);
        }

        var prompt = string.Join("\n", requests.Select(request => $"Call {request.Tool} with exactly {request.Input.GetRawText()}."))
            + "\nWhen the requested calls are done, reply DONE.";
        var checkedCall = connector.Check(await connector.CallAsync(prompt, requests.Length, cancellationToken).ConfigureAwait(false));
        ProviderCall[] calls = checkedCall.Result is { } final ? [Cost(final)] : [];
        if (checkedCall.Failure is { } failure)
        {
            return new(null, Failure(failure), calls);
        }

        try
        {
            var used = Matches(requests, checkedCall.Events!.ToolCalls);
            foreach (var call in used)
            {
                if (call.Result!.IsError && !IssueNotFound(call, allowMissingComments))
                {
                    return new(null, Failure(connector.ToolError(call)), calls);
                }
            }

            return connector.Oversized.ReadBatch(
                used.Select(call => call.Result!.IsError ? [] : call.Result.Texts).ToArray(),
                results => LinearAnswer.Of(read([.. results.Select((texts, index) =>
                    used[index].Result!.IsError ? JsonSerializer.SerializeToElement<object?>(null) : ParseResult(texts))]), calls),
                reason => LinearAnswer.Failed<T>(SourceFailureKind.FormatNotUnderstood, reason, calls));
        }
        catch (JsonException ex)
        {
            return LinearAnswer.Failed<T>(SourceFailureKind.FormatNotUnderstood, ex.Message, calls);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LinearAnswer.Failed<T>(SourceFailureKind.Unreachable, "A saved Linear tool result could not be read.", calls);
        }
    }

    private static ClaudeCodeToolCall[] Matches(ToolRequest[] expected, IReadOnlyList<ClaudeCodeToolCall> used)
    {
        if (used.Count != expected.Length || used.Any(call => call.Result is null))
        {
            throw new JsonException("Claude Code did not return exactly the requested Linear tool calls.");
        }

        var ordered = new ClaudeCodeToolCall[expected.Length];
        foreach (var call in used)
        {
            using var input = JsonDocument.Parse(call.Input);
            var index = Array.FindIndex(expected, wanted => string.Equals(call.Name, wanted.Tool, StringComparison.Ordinal)
                && JsonElement.DeepEquals(wanted.Input, input.RootElement));
            if (index < 0 || ordered[index] is not null)
            {
                throw new JsonException("Claude Code used unexpected or repeated arguments for a Linear tool.");
            }

            ordered[index] = call;
        }

        return ordered;
    }

    // The connector answers a missing issue with an error whose message is "Could not find referenced Issue."; "not found" is kept for the wording of other Linear errors about a missing entity.
    private static bool IssueNotFound(ClaudeCodeToolCall call, bool allowMissingComments) =>
        (string.Equals(call.Name, GetIssueTool, StringComparison.Ordinal)
            || (allowMissingComments && string.Equals(call.Name, ListCommentsTool, StringComparison.Ordinal)))
        && call.Result!.Texts.Any(text => text.Contains("Could not find referenced Issue", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not found", StringComparison.OrdinalIgnoreCase));

    private static JsonElement IssueInput(string id, IReadOnlyList<string> fields) => JsonSerializer.SerializeToElement(new { id, fields });

    private static IEnumerable<ToolRequest> IssueReads(IReadOnlyList<string> uuids) =>
        uuids.Distinct(StringComparer.Ordinal).Select(uuid => new ToolRequest(GetIssueTool, IssueInput(uuid, FeedFields)));

    private static ToolRequest IssueList(string by, DateTimeOffset? after, string? cursor)
    {
        // Write every default the model might fill in.
        var input = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [by] = "me",
            ["fields"] = FeedFields,
            ["includeArchived"] = false,
            ["limit"] = 250,
            ["orderBy"] = "updatedAt",
        };
        if (after is { } instant)
        {
            input.Add("updatedAt", LinearJson.FeedInstant(instant));
        }

        if (cursor is not null)
        {
            input.Add("cursor", cursor);
        }

        return new(ListIssuesTool, JsonSerializer.SerializeToElement(input));
    }

    private static ToolRequest CommentList(string uuid, string? cursor) => new(ListCommentsTool, cursor is null
        ? JsonSerializer.SerializeToElement(new { issueId = uuid, limit = 250, orderBy = "createdAt" })
        : JsonSerializer.SerializeToElement(new { issueId = uuid, limit = 250, orderBy = "createdAt", cursor }));

    private static Page<T> ReadPage<T>(JsonElement answer, string field, Func<JsonElement, T> read) =>
        new([.. LinearJson.Rows(LinearJson.Property(answer, field)).Select(read)], LinearJson.NextCursor(answer, "cursor"));

    private static LinearRowRead[] ReadRows(IReadOnlyList<string> uuids, JsonElement[] answers, int start)
    {
        var rows = new Dictionary<string, LinearRowRead>(StringComparer.Ordinal);
        foreach (var uuid in uuids.Distinct(StringComparer.Ordinal))
        {
            var answer = answers[start++];
            var row = answer.ValueKind == JsonValueKind.Null ? null : Row(answer);
            if (row is not null && !string.Equals(row.Uuid, uuid, StringComparison.Ordinal))
            {
                throw new JsonException("Linear returned an issue with a different UUID from the one requested.");
            }

            rows.Add(uuid, new(uuid, row));
        }

        return [.. uuids.Select(uuid => rows[uuid])];
    }

    private static LinearIssueRow Row(JsonElement value) => new(
        LinearJson.RequiredText(value, "uuid"), LinearJson.RequiredText(value, "id"), LinearJson.RequiredText(value, "title"),
        LinearJson.Text(value, "description"), LinearJson.RequiredText(value, "status"), LinearJson.RequiredText(value, "statusType"),
        LinearJson.Text(value, "assigneeId"), LinearJson.Text(value, "createdById"), LinearJson.RequiredInstant(value, "updatedAt"),
        LinearJson.Instant(value, "archivedAt"));

    private static LinearComment Comment(JsonElement value) => LinearJson.Comment(value, LinearJson.Property(value, "author"));

    private sealed record ToolRequest(string Tool, JsonElement Input);

    private sealed record Page<T>(List<T> Rows, string? Next);

    private sealed record SetPage(LinearUser Me, Page<LinearIssueRow> Assigned, Page<LinearIssueRow> Created, LinearRowRead[] ByUuid);

    private sealed record ThreadsPage(Page<LinearComment>[] Comments, LinearRowRead[] Issues);

    private static JsonElement ParseResult(IReadOnlyList<string> texts)
    {
        using var document = JsonDocument.Parse(string.Concat(texts));
        return document.RootElement.Clone();
    }

    private static LinearIssue Issue(JsonElement issue, string requested)
    {
        var uuid = LinearJson.RequiredText(issue, "uuid");
        if (Guid.TryParse(requested, out _) && !string.Equals(uuid, requested, StringComparison.OrdinalIgnoreCase))
        {
            throw new JsonException("Linear returned an issue with a different UUID from the one requested.");
        }

        return new LinearIssue(uuid, LinearJson.RequiredText(issue, "id"), LinearJson.RequiredText(issue, "title"),
            LinearJson.RequiredText(issue, "url"), LinearJson.RequiredText(issue, "teamId"), LinearJson.RequiredText(issue, "status"),
            LinearJson.RequiredText(issue, "statusType"), LinearJson.Instant(issue, "archivedAt"));
    }

    private static LinearIssueRead WatchedIssue(string uuid, JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Null ? new LinearIssueRead(uuid, null, [])
            : new LinearIssueRead(uuid, Issue(answer, uuid),
                [.. LinearJson.Rows(LinearJson.Property(answer, "stateHistory")).Select(entry =>
                    new LinearHistoryEntry(LinearJson.RequiredText(LinearJson.Property(entry, "state"), "name"),
                        LinearJson.RequiredText(LinearJson.Property(entry, "state"), "type"),
                        LinearJson.HistoryStart(entry))).OrderBy(entry => entry.At)]);

    private static SourceFailure Failure(ConnectorFailure failure) => new(failure.Kind switch
    {
        ConnectorFailureKind.NotAvailable => SourceFailureKind.NotAvailable,
        ConnectorFailureKind.NotReadOnly => SourceFailureKind.NotReadOnly,
        _ => SourceFailureKind.Unreachable,
    }, failure.Detail);

    // Claude Code reports the plan's cost as its API equivalent.
    private static ProviderCall Cost(ClaudeCodeEnvelope result) => new(
        "ClaudeSubscription", ProviderBilling.Plan, result.IsError ? ExtractionStatus.Unavailable : ExtractionStatus.Ok,
        result.Models.Count == 0 ? null : string.Join(", ", result.Models), result.Usage?.InputTokens,
        result.Usage?.CacheReadTokens, result.Usage?.CacheWriteTokens, result.Usage?.OutputTokens, result.Usage?.CostUsd);
}
