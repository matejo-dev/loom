using Loom.Core.Extraction;
using Loom.Core.Plans;

namespace Loom.Core.Intake;

/// <summary>
/// Resolves the references of one analysis to PRs and work items, through the configured work trackers. Each tracker says which texts it claims at the excerpt's
/// origin; the core looks each distinct claim up once per tracker and applies the same policy whatever the trackers:
/// <list type="number">
/// <item>the home tracker, the one tracking the origin's repository, answers first: a claim it finds exactly once
/// resolves there, and a claim it finds several times or could not ask leaves the text unresolved, no other tracker
/// asked;</item>
/// <item>otherwise (no home, the home tracker does not claim the text, or finds nothing) exactly one match among the
/// other claiming trackers resolves it;</item>
/// <item>another claiming tracker that could not be asked leaves the text unresolved, because it might hold a second
/// match.</item>
/// </list>
/// A text no tracker claims stays text and costs no lookup.
/// </summary>
internal static class ReferenceResolver
{
    /// <summary>
    /// What each of <paramref name="references"/> resolved to, by its text; a reference that did not resolve is absent.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, ResolvedReference>> ResolveAsync(
        IReadOnlyList<IWorkTracker> trackers, GitOrigin? origin, IEnumerable<string> references, List<ProviderCall> calls,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, ResolvedReference>(StringComparer.Ordinal);
        if (trackers.Count == 0)
        {
            return resolved;
        }

        var lookups = new Lookups(trackers, origin, calls, cancellationToken);
        foreach (var text in references.Distinct(StringComparer.Ordinal))
        {
            // A lookup that could not be asked binds nothing and is not a failing source: the feeds report a tracker
            // they cannot read.
            if ((await lookups.ResolveAsync(text).ConfigureAwait(false)).Found is { } found)
            {
                resolved[text] = found;
            }
        }

        return resolved;
    }

    /// <summary>
    /// The one PR or work item <paramref name="text"/> names by the same policy, or why it names none: no tracker claims
    /// it, nothing or several are found, or a tracker could not be asked (a binding looked up during
    /// its command).
    /// </summary>
    public static Task<Resolution> ResolveOneAsync(
        IReadOnlyList<IWorkTracker> trackers, GitOrigin? origin, string text, List<ProviderCall> calls, CancellationToken cancellationToken) =>
        new Lookups(trackers, origin, calls, cancellationToken).ResolveAsync(text);

    /// <summary>What one text resolved to, or why it did not.</summary>
    /// <param name="Found">The one PR or work item it names, or null.</param>
    /// <param name="Why">Why it names none, for the user; null when it resolved.</param>
    public sealed record Resolution(ResolvedReference? Found, string? Why);

    /// <summary>The lookups of one analysis or command, each distinct claim of each tracker asked once.</summary>
    private sealed class Lookups
    {
        private readonly Dictionary<(IWorkTracker Tracker, WorkClaim Claim), WorkLookup> _answers = [];
        private readonly IWorkTracker? _home;
        private readonly List<IWorkTracker> _others;
        private readonly GitOrigin? _origin;
        private readonly List<ProviderCall> _calls;
        private readonly CancellationToken _cancellationToken;

        public Lookups(IReadOnlyList<IWorkTracker> trackers, GitOrigin? origin, List<ProviderCall> calls, CancellationToken cancellationToken)
        {
            // The first tracker tracking the origin's repository; trackers have distinct ids and own distinct hosts or
            // organisations, so at most one tracks a remote unless the configuration repeats one.
            _home = origin is null ? null : trackers.FirstOrDefault(t => t.Tracks(origin.RemoteUrl));
            _others = [.. trackers.Where(t => !ReferenceEquals(t, _home))];
            _origin = origin;
            _calls = calls;
            _cancellationToken = cancellationToken;
        }

        public async Task<Resolution> ResolveAsync(string text)
        {
            // Claiming makes no call, so every tracker is offered every text before any lookup.
            var homeClaim = _home?.Claim(text, _origin);
            var otherClaims = _others
                .Select(tracker => (Tracker: tracker, Claim: tracker.Claim(text, _origin)))
                .Where(x => x.Claim is not null)
                .ToList();

            if (_home is not null && homeClaim is not null)
            {
                var atHome = await OfAsync(_home, homeClaim).ConfigureAwait(false);
                if (atHome.Failure is { } failure)
                {
                    return new Resolution(null, $"{_home.Id} could not be asked about \"{text}\": {failure}");
                }

                if (atHome.Found.Count > 1)
                {
                    return new Resolution(null, $"\"{text}\" names several items on {_home.Id}.");
                }

                if (atHome.Found is [var found])
                {
                    return new Resolution(found, null);
                }
            }

            if (homeClaim is null && otherClaims.Count == 0)
            {
                return new Resolution(null, $"No configured work tracker reads \"{text}\" as a PR or a work item.");
            }

            var matches = new List<ResolvedReference>();
            string? unanswered = null;
            foreach (var (tracker, claim) in otherClaims)
            {
                var answer = await OfAsync(tracker, claim!).ConfigureAwait(false);
                unanswered ??= answer.Failure is { } failure ? $"{tracker.Id} could not be asked about \"{text}\": {failure}" : null;
                matches.AddRange(answer.Found);
            }

            return (unanswered, matches) switch
            {
                ({ } why, _) => new Resolution(null, why),
                (_, [var only]) => new Resolution(only, null),
                (_, []) => new Resolution(null, $"\"{text}\" was not found."),
                _ => new Resolution(null, $"\"{text}\" names several items, on more than one tracker."),
            };
        }

        private async Task<WorkLookup> OfAsync(IWorkTracker tracker, WorkClaim claim)
        {
            if (!_answers.TryGetValue((tracker, claim), out var answer))
            {
                answer = await tracker.LookUpAsync(claim, _cancellationToken).ConfigureAwait(false);
                _calls.AddRange(answer.Calls);
                _answers[(tracker, claim)] = answer;
            }

            return answer;
        }
    }
}
