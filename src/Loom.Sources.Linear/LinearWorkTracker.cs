using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Sources.Linear;

/// <summary>
/// The work tracker over one Linear workspace: its
/// tracker id <c>linear:{workspace}</c>, the forms it claims (<c>KEY-n</c> for the team keys of its workspace, and an issue URL
/// of the workspace), the lookup of an issue, a team's states with their categories, and the watched read of the issues steps
/// wait on, from their state history. One tracker whatever the route: the route is the <see cref="ILinearAsker"/> it is given.
/// Linear has no repositories, so it is never a home tracker.
/// </summary>
public sealed partial class LinearWorkTracker : IWorkTracker, ITeamKeys
{
    private const string Identifier = @"[A-Z0-9]+-[1-9][0-9]*";
    private static readonly string[] Workflow = ["triage", "backlog", "unstarted", "started", "completed", "canceled", "duplicate"];

    private readonly string _workspace;
    private readonly ILinearAsker _asker;
    private volatile HashSet<string> _teamKeys = new(StringComparer.Ordinal);

    /// <param name="workspace">The workspace's URL key, as in <c>linear.app/{workspace}</c> (<c>Sources:Linear:Workspace</c>).</param>
    /// <param name="asker">The route: the key over GraphQL, or the connector.</param>
    public LinearWorkTracker(string workspace, ILinearAsker asker)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentNullException.ThrowIfNull(asker);
        _workspace = workspace.Trim();
        _asker = asker;
    }

    public string Id => "linear:" + _workspace;

    /// <summary>The tracker in plain words, "Linear (&lt;workspace&gt;)".</summary>
    public string DisplayName => $"Linear ({_workspace})";

    /// <summary>True on the connector route, where each lookup is a Claude Code run; false on the key route.</summary>
    public bool LookupsCostARun => _asker.LookupsCostARun;

    /// <summary>Always false: Linear has no repositories.</summary>
    public bool Tracks(string remoteUrl) => false;

    public string? WebUrl(ResolvedReference reference) =>
        reference.Kind == ReferenceKind.WorkItem && string.Equals(reference.Tracker, Id, StringComparison.Ordinal)
            ? $"https://linear.app/{Uri.EscapeDataString(_workspace)}/issue/{Uri.EscapeDataString(reference.Display)}"
            : null;

    public WorkClaim? Claim(string text, GitOrigin? origin)
    {
        var keys = _teamKeys;
        var issues = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in References().Matches(text))
        {
            var identifier = match.Groups["id"].Value;
            var workspace = match.Groups["workspace"];
            if (workspace.Success
                ? string.Equals(workspace.Value, _workspace, StringComparison.OrdinalIgnoreCase)
                : keys.Contains(identifier[..identifier.IndexOf('-', StringComparison.Ordinal)]))
            {
                issues.Add(identifier);
            }
        }

        return issues.Count == 1 ? new WorkClaim(issues.Single()) : null;
    }

    public async Task<WorkLookup> LookUpAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        var answer = await _asker.IssueAsync(claim.Key, cancellationToken).ConfigureAwait(false);
        return new WorkLookup(
            answer.Value is { } issue
                ? [Resolved(issue.Uuid, issue.Identifier, issue.Title)]
                : [],
            answer.Failure?.Detail)
        { Calls = answer.Calls };
    }

    public async Task<StatesLookup> StatesAsync(ResolvedReference workItem, CancellationToken cancellationToken)
    {
        if (workItem.Kind != ReferenceKind.WorkItem || !string.Equals(workItem.Tracker, Id, StringComparison.Ordinal)
            || Uuid(workItem.Locator) is not { } uuid)
        {
            return StatesLookup.CouldNotAsk("The Linear issue's locator could not be read.");
        }

        var answer = await _asker.StatesOfIssueAsync(uuid, cancellationToken).ConfigureAwait(false);
        return answer.Value is { } states
            ? new StatesLookup([.. states.OrderBy(s => WorkflowOrder(s.Type)).Select(s => new WorkItemTypeState(s.Name, Category(s.Type)))], null)
                { Calls = answer.Calls }
            : StatesLookup.CouldNotAsk(answer.Failure?.Detail ?? $"{workItem.Display} was not found in Linear.") with { Calls = answer.Calls };
    }

    public async Task<WatchedRead> ReadWatchedAsync(IReadOnlyList<WatchedItem> items, CancellationToken cancellationToken)
    {
        var uuids = items.Select(item => item.Kind == ReferenceKind.WorkItem ? Uuid(item.Locator) : null).ToArray();
        var wanted = uuids.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var answer = wanted.Length == 0
            ? LinearAnswer.Of<IReadOnlyList<LinearIssueRead>>([])
            : await _asker.IssuesAsync(wanted, cancellationToken).ConfigureAwait(false);
        if (answer.Failure is { } failure)
        {
            return new WatchedRead([], failure) { Calls = answer.Calls };
        }

        var byUuid = answer.Value!.ToDictionary(read => read.Uuid, StringComparer.Ordinal);
        return new WatchedRead(
            [.. items.Select((item, index) => WatchedState(item, uuids[index] is { } uuid ? byUuid.GetValueOrDefault(uuid) : null))],
            null)
        { Calls = answer.Calls };
    }

    public async Task<TeamKeysRead> ReadTeamKeysAsync(CancellationToken cancellationToken)
    {
        var answer = await _asker.TeamsAsync(cancellationToken).ConfigureAwait(false);
        return new TeamKeysRead(answer.Value is { } teams ? [.. teams.Select(t => t.Key)] : [], answer.Failure, answer.Calls);
    }

    public void UseTeamKeys(IReadOnlyList<string> keys) => _teamKeys = new HashSet<string>(keys, StringComparer.Ordinal);

    /// <summary>
    /// The feed of the watched issues of this tracker's workspace: on the
    /// same route as the tracker, so that both ask Linear one question at a time, and resolving each issue as this tracker does.
    /// </summary>
    /// <param name="userZone">The user's time zone, in which each comment's time is written.</param>
    /// <param name="time">The clock of the poll.</param>
    public LinearIssueFeed CreateIssueFeed(TimeZoneInfo userZone, TimeProvider time) => new(_workspace, _asker, this, userZone, time);

    private static WatchedItemState WatchedState(WatchedItem item, LinearIssueRead? read)
    {
        if (read?.Issue is not { } issue)
        {
            return new WatchedItemState(false, [], "The Linear issue was not found.", item.Watermark);
        }

        // The same issue can be watched from several source timestamps or watermarks.
        var since = item.Watermark is { } watermark
            && DateTimeOffset.TryParseExact(watermark.Value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var previous)
            ? previous
            : item.Since;
        var history = read.History.OrderBy(entry => entry.At).ToArray();
        var reached = history.Where(entry => entry.At > since).Select(entry => entry.State).ToArray();
        if (item.Watermark is null && reached.Length == 0)
        {
            reached = [issue.State];
        }

        var blocked = issue.StateType switch
        {
            "canceled" => $"{issue.Identifier} was canceled.",
            "duplicate" => $"{issue.Identifier} was marked a duplicate.",
            _ when issue.ArchivedAt is not null => $"{issue.Identifier} was archived.",
            _ => null,
        };
        // An empty history still needs a watermark to distinguish the first read from subsequent polls.
        var latest = history.Length > 0 ? history[^1].At : since;
        return new WatchedItemState(false, reached, blocked, new Watermark(latest.ToString("O", CultureInfo.InvariantCulture)));
    }

    internal ResolvedReference Resolved(string uuid, string identifier, string title) =>
        new(Id, ReferenceKind.WorkItem, JsonSerializer.Serialize(new { uuid }), identifier, title);

    internal static string? Uuid(string locator)
    {
        try
        {
            using var json = JsonDocument.Parse(locator);
            return LinearJson.Text(json.RootElement, "uuid");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int WorkflowOrder(string type)
    {
        var order = Array.IndexOf(Workflow, type);
        return order < 0 ? Workflow.Length : order;
    }

    private static string Category(string type) => type switch
    {
        "triage" or "backlog" or "unstarted" => "Proposed",
        "started" => "InProgress",
        "completed" => "Completed",
        "canceled" or "duplicate" => "Removed",
        _ => type,
    };

    [GeneratedRegex(@"(?<![\p{L}\p{N}./-])(?i:https://linear\.app)/(?<workspace>[^/\s?#]+)/issue/(?<id>" + Identifier
        + @")(?=[/?#\s.,;:!)\]}>""']|$)(?:[/?#][^\s<>()\[\]{}""']*)?|(?<![\p{L}\p{N}/-])(?<id>" + Identifier + @")(?!\p{Nd})",
        RegexOptions.CultureInvariant)]
    private static partial Regex References();
}
