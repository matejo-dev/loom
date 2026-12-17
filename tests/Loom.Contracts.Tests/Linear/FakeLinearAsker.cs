using System.Globalization;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Sources.Linear;

namespace Loom.Contracts.Tests.Linear;

/// <summary>
/// The port at the level of its meaning, for the tracker's own rules: the test scripts the
/// teams, the issues (asked by identifier or by uuid), each team's states and each issue's state history, and can make any
/// question fail. Every answer carries <see cref="CallsPerAnswer"/>. It records the questions asked.
/// </summary>
/// <remarks>
/// For the feed's rules, it also holds the user, the issues as the feed reads them and their comments.
/// As Linear is assumed to, an issue's last change moves when a comment is
/// written on it or when the test changes it through <see cref="Change"/>, never otherwise.
/// </remarks>
internal sealed class FakeLinearAsker : ILinearAsker
{
    private readonly List<LinearTeam> _teams = [];
    private readonly Dictionary<string, LinearIssue> _issues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _identifiers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<LinearHistoryEntry>> _history = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<LinearState>> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinearIssueRow> _rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LinearComment>> _comments = new(StringComparer.Ordinal);

    /// <summary>The calls every answer carries, failed or not.</summary>
    public IReadOnlyList<ProviderCall> CallsPerAnswer { get; set; } = [];

    /// <summary>When set, every question answers "could not ask" with this failure.</summary>
    public SourceFailure? Failing { get; set; }

    /// <summary>When set, the comments' question alone answers "could not ask" with this failure.</summary>
    public SourceFailure? CommentsFailing { get; set; }

    /// <summary>The user the route reads Linear as.</summary>
    public LinearUser Me { get; set; } = new("0d1a0000-0000-4000-8000-0000000000d1", "dario@example.com", "dario");

    /// <summary>
    /// Every question asked, in order: <c>teams</c>, <c>issue {id}</c>, <c>states {team}</c>, <c>issues {uuid,…}</c>,
    /// <c>set after={instant|none} uuids={uuid,…}</c> and <c>comments of={uuid,…} issues={uuid,…}</c>, the instant written "O".
    /// </summary>
    public List<string> Asked { get; } = [];

    public FakeLinearAsker HasTeam(string id, string key, string name)
    {
        _teams.Add(new LinearTeam(id, key, name));
        return this;
    }

    /// <summary>Linear holds <paramref name="issue"/>, found by its identifier and its uuid, with the state history given.</summary>
    public FakeLinearAsker Has(LinearIssue issue, params LinearHistoryEntry[] history)
    {
        _issues[issue.Uuid] = issue;
        _identifiers[issue.Identifier] = issue.Uuid;
        _history[issue.Uuid] = history;
        return this;
    }

    /// <summary>The identifier <paramref name="identifier"/> names the issue <paramref name="uuid"/> (an issue that moved keeps its old identifier).</summary>
    public FakeLinearAsker Names(string identifier, string uuid)
    {
        _identifiers[identifier] = uuid;
        return this;
    }

    public FakeLinearAsker HasStates(string teamId, params LinearState[] states)
    {
        _states[teamId] = states;
        return this;
    }

    public Task<LinearAnswer<IReadOnlyList<LinearTeam>>> TeamsAsync(CancellationToken cancellationToken)
    {
        Asked.Add("teams");
        return Task.FromResult(Answer<IReadOnlyList<LinearTeam>>([.. _teams]));
    }

    public Task<LinearAnswer<LinearIssue>> IssueAsync(string id, CancellationToken cancellationToken)
    {
        Asked.Add("issue " + id);
        return Task.FromResult(Answer(_issues.GetValueOrDefault(_identifiers.GetValueOrDefault(id) ?? id)));
    }

    public Task<LinearAnswer<IReadOnlyList<LinearState>>> StatesAsync(string teamId, CancellationToken cancellationToken)
    {
        Asked.Add("states " + teamId);
        return Task.FromResult(Answer(_states.GetValueOrDefault(teamId) ?? []));
    }

    public Task<LinearAnswer<IReadOnlyList<LinearIssueRead>>> IssuesAsync(IReadOnlyList<string> uuids, CancellationToken cancellationToken)
    {
        Asked.Add("issues " + string.Join(",", uuids));
        return Task.FromResult(Answer<IReadOnlyList<LinearIssueRead>>(
            [.. uuids.Select(u => _issues.GetValueOrDefault(u) is { } issue
                ? new LinearIssueRead(u, issue, _history.GetValueOrDefault(u) ?? [])
                : new LinearIssueRead(u, null, []))]));
    }

    /// <summary>Linear holds <paramref name="row"/>, as the feed reads it, with the comments given (oldest first).</summary>
    public FakeLinearAsker HasRow(LinearIssueRow row, params LinearComment[] comments)
    {
        _rows[row.Uuid] = row;
        _comments[row.Uuid] = [.. comments];
        return this;
    }

    /// <summary>Linear no longer has the issue <paramref name="uuid"/> (deleted).</summary>
    public FakeLinearAsker Deletes(string uuid)
    {
        _rows.Remove(uuid);
        _comments.Remove(uuid);
        return this;
    }

    /// <summary>The issue now reads <paramref name="change"/> of what it was, and its last change is <paramref name="at"/>.</summary>
    public FakeLinearAsker Change(string uuid, Func<LinearIssueRow, LinearIssueRow> change, DateTimeOffset at)
    {
        _rows[uuid] = change(_rows[uuid]) with { UpdatedAt = at };
        return this;
    }

    /// <summary>A comment is written on the issue, which moves its last change to the comment's time.</summary>
    public FakeLinearAsker Comments(string uuid, LinearComment comment)
    {
        _comments[uuid].Add(comment);
        _rows[uuid] = _rows[uuid] with { UpdatedAt = comment.CreatedAt };
        return this;
    }

    public Task<LinearAnswer<LinearWatchedSet>> FeedSetAsync(DateTimeOffset? updatedAfter, IReadOnlyList<string> uuids, CancellationToken cancellationToken)
    {
        Asked.Add($"set after={(updatedAfter is { } after ? after.ToString("O", CultureInfo.InvariantCulture) : "none")} uuids={string.Join(",", uuids)}");
        IReadOnlyList<LinearIssueRow> Listed(Func<LinearIssueRow, string?> who) =>
            [.. _rows.Values.Where(r => r.ArchivedAt is null && who(r) == Me.Id && (updatedAfter is not { } t || r.UpdatedAt > t))
                .OrderByDescending(r => r.UpdatedAt)];
        return Task.FromResult(Answer(new LinearWatchedSet(
            Me, Listed(r => r.AssigneeId), Listed(r => r.CreatorId), [.. uuids.Select(u => new LinearRowRead(u, _rows.GetValueOrDefault(u)))])));
    }

    public Task<LinearAnswer<LinearThreads>> CommentsAsync(IReadOnlyList<string> commentsOf, IReadOnlyList<string> issuesOf, CancellationToken cancellationToken)
    {
        Asked.Add($"comments of={string.Join(",", commentsOf)} issues={string.Join(",", issuesOf)}");
        if (CommentsFailing is { } failure)
        {
            return Task.FromResult(new LinearAnswer<LinearThreads>(null, failure, CallsPerAnswer));
        }

        return Task.FromResult(Answer(new LinearThreads(
            [.. commentsOf.Select(u => new LinearIssueComments(u, [.. (_comments.GetValueOrDefault(u) ?? []).OrderBy(c => c.CreatedAt)]))],
            [.. issuesOf.Select(u => new LinearRowRead(u, _rows.GetValueOrDefault(u)))])));
    }

    private LinearAnswer<T> Answer<T>(T? value)
        where T : class =>
        Failing is { } failure ? new LinearAnswer<T>(null, failure, CallsPerAnswer) : new LinearAnswer<T>(value, null, CallsPerAnswer);
}
