using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Sources.Linear;

/// <summary>
/// How the Linear tracker asks Linear: the four questions both routes answer, the key route
/// over Linear's GraphQL API (<see cref="LinearGraphQl"/>) and the connector route through Claude Code's Linear connector
/// (<see cref="LinearConnector"/>). Everything the routes share (the forms claimed, the locator, the display form, the states'
/// categories, the reading of a state history, the failures' words) is the tracker's, written and tested once over this port.
/// Every answer is read-only and carries the provider calls it cost: one per Claude Code run on the connector route, none on
/// the key route.
/// </summary>
public interface ILinearAsker
{
    /// <summary>Whether each lookup costs a Claude Code run.</summary>
    bool LookupsCostARun => false;

    /// <summary>The workspace's teams, each with its id, key and name.</summary>
    Task<LinearAnswer<IReadOnlyList<LinearTeam>>> TeamsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The issue Linear holds under <paramref name="id"/>, its identifier (<c>ABC-12</c>) or its uuid; a null value with no
    /// failure when Linear has none.
    /// </summary>
    Task<LinearAnswer<LinearIssue>> IssueAsync(string id, CancellationToken cancellationToken);

    /// <summary>The states of the team whose id is <paramref name="teamId"/>, in the order Linear lists them.</summary>
    Task<LinearAnswer<IReadOnlyList<LinearState>>> StatesAsync(string teamId, CancellationToken cancellationToken);

    /// <summary>The states of the issue's current team.</summary>
    async Task<LinearAnswer<IReadOnlyList<LinearState>>> StatesOfIssueAsync(string uuid, CancellationToken cancellationToken)
    {
        var issue = await IssueAsync(uuid, cancellationToken).ConfigureAwait(false);
        if (issue.Value is null)
        {
            return new(null, issue.Failure, issue.Calls);
        }

        var states = await StatesAsync(issue.Value.TeamId, cancellationToken).ConfigureAwait(false);
        return states with { Calls = [.. issue.Calls, .. states.Calls] };
    }

    /// <summary>
    /// The issues of <paramref name="uuids"/>, each with its state now and its state history, one per uuid in the order given;
    /// an issue Linear does not have is answered not found, which fails nothing.
    /// </summary>
    Task<LinearAnswer<IReadOnlyList<LinearIssueRead>>> IssuesAsync(IReadOnlyList<string> uuids, CancellationToken cancellationToken);

    /// <summary>
    /// The watched set's read of one poll: the user Linear
    /// knows the route by, the issues assigned to the user and those created by the user, archived ones left out, changed
    /// after <paramref name="updatedAfter"/> (every one when null), each list read to its last page, and the issues of
    /// <paramref name="uuids"/> read one by one whatever their state, archived included, one per uuid in the order given. One
    /// Claude Code run on the connector route (and one per further page), one request on the key route (and one per further
    /// page).
    /// </summary>
    Task<LinearAnswer<LinearWatchedSet>> FeedSetAsync(DateTimeOffset? updatedAfter, IReadOnlyList<string> uuids, CancellationToken cancellationToken);

    /// <summary>
    /// The comments of the issues of <paramref name="commentsOf"/>, each list read to its last page and answered oldest first,
    /// one per uuid in the order given, and the issues of <paramref name="issuesOf"/> read one by one as
    /// <see cref="FeedSetAsync"/> reads them. One Claude Code run on
    /// the connector route (and one per further page), one request on the key route (and one per further page).
    /// </summary>
    Task<LinearAnswer<LinearThreads>> CommentsAsync(IReadOnlyList<string> commentsOf, IReadOnlyList<string> issuesOf, CancellationToken cancellationToken);
}

/// <summary>One answer of <see cref="ILinearAsker"/>: the value, or why Linear could not be asked, with the calls it cost.</summary>
/// <param name="Value">What Linear answered; null when the question failed, and for an issue Linear does not have.</param>
/// <param name="Failure">Why Linear could not be asked, or null when it answered.</param>
/// <param name="Calls">The provider calls the answer cost: one per Claude Code run, none over GraphQL.</param>
public sealed record LinearAnswer<T>(T? Value, SourceFailure? Failure, IReadOnlyList<ProviderCall> Calls)
    where T : class;

/// <summary>Builds the answers of <see cref="ILinearAsker"/>.</summary>
public static class LinearAnswer
{
    /// <summary>Linear answered <paramref name="value"/> (null: it has no such issue).</summary>
    public static LinearAnswer<T> Of<T>(T? value, params ProviderCall[] calls)
        where T : class => new(value, null, calls);

    /// <summary>Linear could not be asked.</summary>
    public static LinearAnswer<T> Failed<T>(SourceFailureKind kind, string detail, params ProviderCall[] calls)
        where T : class => new(null, new SourceFailure(kind, detail), calls);
}

/// <summary>One team of the workspace.</summary>
/// <param name="Id">Its uuid.</param>
/// <param name="Key">Its key, the prefix of its issues' identifiers, <c>ABC</c>.</param>
/// <param name="Name">Its name.</param>
public sealed record LinearTeam(string Id, string Key, string Name);

/// <summary>One state of a team's workflow.</summary>
/// <param name="Id">Its uuid.</param>
/// <param name="Name">Its name, chosen by the team.</param>
/// <param name="Type">
/// Its type, as Linear writes it: <c>triage</c>, <c>backlog</c>, <c>unstarted</c>, <c>started</c>, <c>completed</c>,
/// <c>canceled</c> or <c>duplicate</c>.
/// </param>
public sealed record LinearState(string Id, string Name, string Type);

/// <summary>One issue as Linear gives it: what the tracker reads of it.</summary>
/// <param name="Uuid">Its uuid, which stays when the issue moves to another team.</param>
/// <param name="Identifier">Its identifier now, <c>ABC-12</c>, which changes when it moves.</param>
/// <param name="Title">Its title.</param>
/// <param name="Url">Its page.</param>
/// <param name="TeamId">The uuid of its team now.</param>
/// <param name="State">The name of its state now.</param>
/// <param name="StateType">The type of its state now.</param>
/// <param name="ArchivedAt">When it was archived, or null.</param>
public sealed record LinearIssue(
    string Uuid, string Identifier, string Title, string Url, string TeamId, string State, string StateType, DateTimeOffset? ArchivedAt);

/// <summary>One entry of an issue's state history: a state the issue entered, and when.</summary>
/// <param name="State">The state's name.</param>
/// <param name="StateType">The state's type.</param>
/// <param name="At">When the issue entered it.</param>
public sealed record LinearHistoryEntry(string State, string StateType, DateTimeOffset At);

/// <summary>One watched issue as <see cref="ILinearAsker.IssuesAsync"/> reads it.</summary>
/// <param name="Uuid">The uuid asked.</param>
/// <param name="Issue">The issue now, or null when Linear does not have it.</param>
/// <param name="History">The states it entered, oldest first; empty when it is not found.</param>
public sealed record LinearIssueRead(string Uuid, LinearIssue? Issue, IReadOnlyList<LinearHistoryEntry> History);

/// <summary>The user as Linear knows the route by.</summary>
/// <param name="Id">The user's uuid, which tells the user's own comments and issues apart.</param>
/// <param name="Name">The user's name, as Linear gives it beside a comment the user wrote.</param>
/// <param name="Username">The user's display name, unique in the workspace, the last part of the user's profile link.</param>
public sealed record LinearUser(string Id, string Name, string Username);

/// <summary>One issue as the feed reads it.</summary>
/// <param name="Uuid">Its uuid.</param>
/// <param name="Identifier">Its identifier now, <c>ABC-12</c>.</param>
/// <param name="Title">Its title.</param>
/// <param name="Description">Its description, markdown as written; null when it has none.</param>
/// <param name="State">The name of its state now.</param>
/// <param name="StateType">The type of its state now.</param>
/// <param name="AssigneeId">The uuid of its assignee, or null.</param>
/// <param name="CreatorId">The uuid of the user who created it, or null.</param>
/// <param name="UpdatedAt">When it last changed, as Linear counts a change.</param>
/// <param name="ArchivedAt">When it was archived, or null.</param>
public sealed record LinearIssueRow(
    string Uuid,
    string Identifier,
    string Title,
    string? Description,
    string State,
    string StateType,
    string? AssigneeId,
    string? CreatorId,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ArchivedAt);

/// <summary>One issue asked by uuid: its row, or null when Linear does not have it.</summary>
public sealed record LinearRowRead(string Uuid, LinearIssueRow? Row);

/// <summary>What <see cref="ILinearAsker.FeedSetAsync"/> answers.</summary>
/// <param name="Me">The user.</param>
/// <param name="Assigned">The issues assigned to the user, in the order Linear lists them.</param>
/// <param name="Created">The issues created by the user, in the order Linear lists them.</param>
/// <param name="ByUuid">The issues asked by uuid, one per uuid in the order asked.</param>
public sealed record LinearWatchedSet(
    LinearUser Me, IReadOnlyList<LinearIssueRow> Assigned, IReadOnlyList<LinearIssueRow> Created, IReadOnlyList<LinearRowRead> ByUuid);

/// <summary>One comment of an issue.</summary>
/// <param name="Id">Its uuid.</param>
/// <param name="Body">Its text, markdown as written.</param>
/// <param name="CreatedAt">When it was written; an edit does not change it.</param>
/// <param name="AuthorId">The uuid of its author, or null when Linear records none.</param>
/// <param name="AuthorName">Its author's name as Linear gives it, or null.</param>
/// <param name="ParentId">For a reply, the uuid of the comment that starts its thread; null otherwise.</param>
/// <param name="QuotedText">For an inline comment, the passage of the description it is written on; null otherwise.</param>
public sealed record LinearComment(
    string Id, string Body, DateTimeOffset CreatedAt, string? AuthorId, string? AuthorName, string? ParentId, string? QuotedText);

/// <summary>The comments of one issue, oldest first.</summary>
public sealed record LinearIssueComments(string Uuid, IReadOnlyList<LinearComment> Comments);

/// <summary>What <see cref="ILinearAsker.CommentsAsync"/> answers.</summary>
/// <param name="Comments">The comments of each issue asked, one per uuid in the order asked.</param>
/// <param name="Issues">The issues asked by uuid, one per uuid in the order asked.</param>
public sealed record LinearThreads(IReadOnlyList<LinearIssueComments> Comments, IReadOnlyList<LinearRowRead> Issues);
