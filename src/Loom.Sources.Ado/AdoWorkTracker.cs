using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Sources.Ado;

/// <summary>
/// The work tracker over Azure DevOps: its
/// tracker id <c>ado:{organisation}</c>, whether a remote is a repository of the organisation, the reference forms it
/// claims, and the lookups of a PR or a work item by id and of the active PRs from a branch, a work
/// item type's states and the poll's read of the watched PRs and work items. Only <c>GET</c>
/// calls, through the same client, PAT, headers and retries as the PR feed; 404 answers "not found", every other failure
/// "could not ask".
/// </summary>
/// <remarks>
/// The forms it claims, each with exactly one number in the text: <c>PR 123</c>, <c>PR #123</c>,
/// <c>pull request 123</c>, <c>!123</c> name a PR; <c>work item 123</c>, <c>WI 123</c>, <c>#123</c>, <c>AB#123</c>,
/// <c>bug</c>/<c>task</c>/<c>user story</c>/<c>feature</c>/<c>epic</c> <c>123</c> name a work item; a PR form wins. At
/// an origin outside the organisation (GitHub, another organisation) the bare <c>#123</c> is someone else's and is not
/// claimed; text with no origin is read as the organisation's. A PR named without a number is claimed as the active PR
/// of the origin's branch, only at an origin in the organisation with a branch. The locator of a PR is
/// <c>{"project":…,"repository":…,"id":…}</c>, of a work item <c>{"project":…,"id":…}</c>: compact JSON in that key
/// order, the same whichever route found it.
/// </remarks>
public sealed partial class AdoWorkTracker : IWorkTracker
{
    private const string PullRequestKey = "pr";
    private const string WorkItemKey = "wi";
    private const string BranchKey = "branch";

    // The most ids one read of several work items takes (Learn, "Work Items - List").
    private const int MaxIdsPerRead = 200;

    private readonly AdoPullRequestOptions _options;
    private readonly Func<HttpClient> _http;
    private readonly TimeProvider _time;

    /// <param name="options">The organisation and the PAT; the user's zone is not used.</param>
    /// <param name="http">Gives the client of one lookup: the host's named client, a test's fake handler.</param>
    /// <param name="time">The clock of the wait before a retry.</param>
    public AdoWorkTracker(AdoPullRequestOptions options, Func<HttpClient> http, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _http = http;
        _time = time;
    }

    public string Id => IdOf(_options.Organization);

    /// <summary>The tracker in plain words, "Azure DevOps (&lt;organisation&gt;)".</summary>
    public string DisplayName => $"Azure DevOps ({_options.Organization})";

    /// <summary>False: a lookup is an HTTP request.</summary>
    public bool LookupsCostARun => false;

    public bool Tracks(string remoteUrl) => Repository(remoteUrl) is not null;

    /// <summary>The page of a PR or a work item this tracker resolved, from its locator.</summary>
    public string? WebUrl(ResolvedReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.Kind == ReferenceKind.PullRequest)
        {
            var pr = PullRequestAt(reference.Locator);
            return AdoPages.PullRequest(_options.Organization, pr.Project, pr.Repository, pr.Id);
        }

        var (project, id) = WorkItemAt(reference.Locator);
        return AdoPages.WorkItem(_options.Organization, project, id);
    }

    public WorkClaim? Claim(string text, GitOrigin? origin)
    {
        ArgumentNullException.ThrowIfNull(text);

        // Outside a repository of the organisation (GitHub, another organisation), a bare "#12" is someone else's 12 and
        // the branch names no PR of the organisation. A PR or work item named in full ("PR 7001", "work item 4512",
        // "AB#4512") is the organisation's wherever it is written: the sessions that discuss its work most run in a
        // planning folder hosted elsewhere (user decision). Text with no origin at all (pasted text, a PR
        // thread) is read as the organisation's.
        var repository = origin is null ? null : Repository(origin.RemoteUrl);
        var ours = origin is null || repository is not null;

        if (ReferenceText.HoldsOneNumber(text))
        {
            // A PR form wins, so "PR #123" is a PR.
            if (PullRequestById().Match(text) is { Success: true } pr)
            {
                return ById(PullRequestKey, pr);
            }

            return WorkItemById().Match(text) is { Success: true } item && (ours || !item.Value.StartsWith('#'))
                ? ById(WorkItemKey, item)
                : null;
        }

        return ReferenceText.NamesPullRequestWithoutNumber(text) && repository is not null && origin is { Branch: { Length: > 0 } branch }
            ? new WorkClaim($"{BranchKey} {repository.Project}/{repository.Name}/{branch}")
            : null;
    }

    public async Task<WorkLookup> LookUpAsync(WorkClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        Func<AdoApi, Task<IReadOnlyList<AdoWorkReference>>> lookup = claim.Key.Split(' ', 2) switch
        {
            [PullRequestKey, var id] => async api => [await api.PullRequestByIdAsync(Number(id), cancellationToken).ConfigureAwait(false)],
            [WorkItemKey, var id] => async api => [await api.WorkItemAsync(Number(id), cancellationToken).ConfigureAwait(false)],
            [BranchKey, var where] when where.Split('/', 3) is [var project, var repository, var branch] =>
                api => api.ActivePullRequestsFromBranchAsync(project, repository, branch, cancellationToken),
            _ => throw new ArgumentException($"'{claim.Key}' is not a claim of the Azure DevOps tracker.", nameof(claim)),
        };

        if (string.IsNullOrEmpty(_options.Pat))
        {
            return WorkLookup.CouldNotAsk("No Azure DevOps PAT (AdoPat in secrets.json): references are not looked up.");
        }

        using var client = _http();
        try
        {
            var found = await lookup(new AdoApi(client, _options, _time)).ConfigureAwait(false);
            return new WorkLookup([.. found.Select(Resolved)], null);
        }
        catch (AdoReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
        {
            return WorkLookup.Of();
        }
        catch (AdoReadException ex)
        {
            return WorkLookup.CouldNotAsk(ex.Message);
        }
    }

    public async Task<StatesLookup> StatesAsync(ResolvedReference workItem, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        if (string.IsNullOrEmpty(_options.Pat))
        {
            return StatesLookup.CouldNotAsk("No Azure DevOps PAT (AdoPat in secrets.json): the states of a work item are not read.");
        }

        var (_, id) = WorkItemAt(workItem.Locator);
        using var client = _http();
        var api = new AdoApi(client, _options, _time);
        try
        {
            var (project, type) = await api.WorkItemTypeAsync(id, cancellationToken).ConfigureAwait(false);
            return new StatesLookup(await api.TypeStatesAsync(project, type, cancellationToken).ConfigureAwait(false), null);
        }
        catch (AdoReadException ex)
        {
            return StatesLookup.CouldNotAsk(ex.Message);
        }
    }

    /// <summary>
    /// The poll's read of the watched items: each PR by its repository route, once however many items
    /// name it; the work items in batches of 200 of their revision and state, then, for each one whose revision moved past
    /// its watermark, its revisions after it, or on its first read every revision, of which those changed after the source
    /// was written count. A PR or work item not found blocks its items; any other failure fails the whole read.
    /// </summary>
    public async Task<WatchedRead> ReadWatchedAsync(IReadOnlyList<WatchedItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (string.IsNullOrEmpty(_options.Pat))
        {
            return WatchedRead.CouldNotAsk(
                SourceFailureKind.NotAvailable, "No Azure DevOps PAT (AdoPat in secrets.json): the PRs and work items plans wait on are not read.");
        }

        using var client = _http();
        var api = new AdoApi(client, _options, _time);
        try
        {
            var answers = new WatchedItemState[items.Count];
            var pullRequests = new Dictionary<string, WatchedItemState>(StringComparer.Ordinal);
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Kind == ReferenceKind.PullRequest)
                {
                    if (!pullRequests.TryGetValue(items[i].Locator, out var read))
                    {
                        read = await PullRequestAsync(api, items[i].Locator, cancellationToken).ConfigureAwait(false);
                        pullRequests[items[i].Locator] = read;
                    }

                    answers[i] = read;
                }
            }

            var workItems = Enumerable.Range(0, items.Count).Where(i => items[i].Kind == ReferenceKind.WorkItem).ToList();
            var now = new Dictionary<int, (int Rev, string State)>();
            foreach (var batch in workItems.Select(i => WorkItemAt(items[i].Locator).Id).Distinct().Chunk(MaxIdsPerRead))
            {
                foreach (var (id, state) in await api.WorkItemStatesAsync(batch, cancellationToken).ConfigureAwait(false))
                {
                    now[id] = state;
                }
            }

            foreach (var i in workItems)
            {
                answers[i] = await WorkItemAsync(api, items[i], now, cancellationToken).ConfigureAwait(false);
            }

            return WatchedRead.Of(answers);
        }
        catch (AdoReadException ex)
        {
            return WatchedRead.CouldNotAsk(ex.Kind, ex.Message);
        }
    }

    // A PR completed is completed; abandoned or not found, it blocks the steps waiting on it; active, nothing.
    private static async Task<WatchedItemState> PullRequestAsync(AdoApi api, string locator, CancellationToken cancellationToken)
    {
        var pr = PullRequestAt(locator);
        try
        {
            return await api.PullRequestStatusAsync(pr, cancellationToken).ConfigureAwait(false) switch
            {
                "completed" => new WatchedItemState(true, [], null, null),
                "abandoned" => new WatchedItemState(false, [], string.Create(CultureInfo.InvariantCulture, $"PR {pr.Id} was abandoned"), null),
                _ => new WatchedItemState(false, [], null, null),
            };
        }
        catch (AdoReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
        {
            return new WatchedItemState(false, [], string.Create(CultureInfo.InvariantCulture, $"PR {pr.Id} was not found"), null);
        }
    }

    // The states a work item reached since its watermark, the revision number: none when its revision did not
    // move; otherwise the states of its revisions after the watermark, or on its first read those of its revisions changed
    // after the source was written, and its state now. A state repeated by consecutive revisions is reached once.
    private static async Task<WatchedItemState> WorkItemAsync(
        AdoApi api, WatchedItem item, Dictionary<int, (int Rev, string State)> now, CancellationToken cancellationToken)
    {
        var (project, id) = WorkItemAt(item.Locator);
        var notFound = new WatchedItemState(false, [], string.Create(CultureInfo.InvariantCulture, $"work item {id} was not found"), item.Watermark);
        if (!now.TryGetValue(id, out var current))
        {
            return notFound;
        }

        int? since = int.TryParse(item.Watermark?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var rev) ? rev : null;
        var watermark = new Watermark(current.Rev.ToString(CultureInfo.InvariantCulture));
        if (since >= current.Rev)
        {
            return new WatchedItemState(false, [], null, item.Watermark);
        }

        List<(int Rev, string State, DateTimeOffset Changed)> revisions;
        try
        {
            revisions = await RevisionsAsync(api, project, id, since ?? 0, current.Rev, cancellationToken).ConfigureAwait(false);
        }
        catch (AdoReadException ex) when (ex.Kind == SourceFailureKind.NotFound)
        {
            return notFound;
        }

        var states = (since is null ? revisions.Where(r => r.Changed > item.Since) : revisions).Select(r => r.State).ToList();
        if (since is null)
        {
            states.Add(current.State);
        }

        List<string> reached = [];
        foreach (var state in states)
        {
            if (reached.Count == 0 || !string.Equals(reached[^1], state, StringComparison.Ordinal))
            {
                reached.Add(state);
            }
        }

        return new WatchedItemState(false, reached, null, watermark);
    }

    // Every revision after the first `skip`, page after page, up to the revision the batch reported.
    private static async Task<List<(int Rev, string State, DateTimeOffset Changed)>> RevisionsAsync(
        AdoApi api, string project, int id, int skip, int upTo, CancellationToken cancellationToken)
    {
        var revisions = new List<(int Rev, string State, DateTimeOffset Changed)>();
        while (skip < upTo)
        {
            var page = await api.RevisionsAsync(project, id, skip, cancellationToken).ConfigureAwait(false);
            if (page.Count == 0 || page[^1].Rev <= skip)
            {
                break;
            }

            revisions.AddRange(page);
            skip = page[^1].Rev;
        }

        return revisions;
    }

    private static PrRef PullRequestAt(string locator)
    {
        using var json = JsonDocument.Parse(locator);
        var root = json.RootElement;
        return new PrRef(root.GetProperty("project").GetString()!, root.GetProperty("repository").GetString()!, root.GetProperty("id").GetInt32());
    }

    private static (string Project, int Id) WorkItemAt(string locator)
    {
        using var json = JsonDocument.Parse(locator);
        var root = json.RootElement;
        return (root.GetProperty("project").GetString()!, root.GetProperty("id").GetInt32());
    }

    // A claim's key is "pr {id}", "wi {id}" or "branch {project}/{repository}/{branch}". Project and repository names
    // cannot hold a slash in Azure DevOps, so the branch, which can, is everything after the second one.
    private static WorkClaim? ById(string kind, Match match) =>
        int.TryParse(match.Groups["id"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? new WorkClaim(string.Create(CultureInfo.InvariantCulture, $"{kind} {id}"))
            : null;

    private static int Number(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>The tracker id of an organisation, <c>ado:{organisation}</c>.</summary>
    internal static string IdOf(string organization) => "ado:" + organization;

    /// <summary>
    /// A PR or work item as this tracker resolves it, whichever route found it: the PR feed names the PR an excerpt is on
    /// with it, so that it equals what a lookup of the same PR answers.
    /// </summary>
    internal static ResolvedReference Resolved(string organization, AdoWorkReference found) => new(
        IdOf(organization),
        found.Kind,
        Locator(found),
        string.Create(CultureInfo.InvariantCulture, $"{(found.Kind == ReferenceKind.PullRequest ? "PR" : "work item")} {found.Id}"),
        found.Title);

    private ResolvedReference Resolved(AdoWorkReference found) => Resolved(_options.Organization, found);

    // The locator: compact JSON, keys in the order project, repository (a PR only), id. Migration 0007 writes the same
    // text with SQLite's json_object, which escapes only the quote, the backslash and control characters; the relaxed
    // encoder is the built-in one that escapes no more, so a name with "à", "&" or "'" is written alike by both and the
    // same PR keeps one locator. The locator never reaches HTML.
    private static string Locator(AdoWorkReference found)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("project", found.Project);
            if (found.Repository is not null)
            {
                json.WriteString("repository", found.Repository);
            }

            json.WriteNumber("id", found.Id);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    // The URL forms Azure DevOps gives for cloning a repository: HTTPS on dev.azure.com, with or without a
    // user name; HTTPS on the older {org}.visualstudio.com, with or without DefaultCollection; SSH on either host. Names
    // are percent-decoded and the organisation compared ignoring case.
    private AdoRepository? Repository(string remoteUrl)
    {
        ArgumentNullException.ThrowIfNull(remoteUrl);
        var match = RemoteUrl().Match(remoteUrl.Trim());
        if (!match.Success)
        {
            return null;
        }

        var organization = Uri.UnescapeDataString(match.Groups["org"].Value);
        if (!string.Equals(organization, _options.Organization, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new AdoRepository(Uri.UnescapeDataString(match.Groups["project"].Value), Uri.UnescapeDataString(match.Groups["repo"].Value));
    }

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:(?:pr|pull\s+request)\s*#?\s*|!)(?<id>[0-9]+)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PullRequestById();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:(?:work\s+item|wi|bug|task|user\s+story|feature|epic)\s*#?\s*|(?:ab)?#)(?<id>[0-9]+)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkItemById();

    [GeneratedRegex(
        """
        ^(?:
            https://(?:[^@/]+@)?dev\.azure\.com/(?<org>[^/]+)/(?<project>[^/]+)/_git/(?<repo>[^/?#]+)
          | https://(?<org>[^./@]+)\.visualstudio\.com/(?:DefaultCollection/)?(?<project>[^/]+)/_git/(?<repo>[^/?#]+)
          | [^@/]+@(?:ssh\.dev\.azure\.com|vs-ssh\.visualstudio\.com):v3/(?<org>[^/]+)/(?<project>[^/]+)/(?<repo>[^/?#]+)
        )/?$
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace | RegexOptions.ExplicitCapture)]
    private static partial Regex RemoteUrl();

    private sealed record AdoRepository(string Project, string Name);
}
