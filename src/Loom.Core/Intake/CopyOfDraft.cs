using Loom.Core.Decisions;
using Loom.Core.Plans;

namespace Loom.Core.Intake;

/// <summary>
/// A copy of a drafted message: a comment the
/// user wrote on a PR that repeats the message a <c>send_message</c> step of a confirmed plan referencing that PR was to
/// send raises "mark this step done?", and never marks the step done by itself. Deterministic, no LLM: the draft is not
/// stored on the step, the text its plan was extracted from is.
/// </summary>
internal static class CopyOfDraft
{
    /// <summary>The length, once normalised, from which a line of a comment can tell a copy: longer than a short sentence.</summary>
    public const int MinimumLine = 40;

    /// <summary>How many such lines of one comment must be found in the draft's text.</summary>
    public const int MinimumLines = 2;

    /// <summary>
    /// The steps <paramref name="comments"/>, written by the user on <paramref name="pullRequest"/>, are copies of the
    /// message of: each a <c>send_message</c> step not yet done or dropped, of a confirmed plan that is neither confirmed in
    /// shadow mode nor private and that references the PR on any of its steps, never asked about before whatever the answer,
    /// whose plan's text holds one of the comments.
    /// </summary>
    /// <param name="pullRequest">The PR the comments are on, as its tracker resolves it.</param>
    /// <param name="comments">The comments the user wrote in the new text.</param>
    /// <param name="confirmed">The confirmed plans of the owner.</param>
    /// <param name="decisions">Every decision of the owner, so that a step is asked about once.</param>
    /// <param name="draftOf">The text a plan was extracted from.</param>
    public static IEnumerable<(Plan Plan, Step Step)> Copied(
        ResolvedReference pullRequest,
        IReadOnlyList<string> comments,
        IReadOnlyList<Plan> confirmed,
        IReadOnlyList<Decision> decisions,
        Func<Plan, string> draftOf)
    {
        var lines = comments.Select(Lines).Where(l => l.Count >= MinimumLines).ToList();
        if (lines.Count == 0)
        {
            yield break;
        }

        foreach (var plan in confirmed.Where(p => p is { Status: PlanStatus.Confirmed, ConfirmedInShadowMode: false, Private: false } && References(p, pullRequest)))
        {
            var asked = plan.Steps
                .Where(s => s is { Action: StepAction.SendMessage, State: StepState.Pending or StepState.Due })
                .Where(s => !decisions.Any(d => d.Kind == DecisionKind.MarkStepDone && d.Steps.Contains(s.Id)))
                .ToList();
            if (asked.Count == 0)
            {
                continue;
            }

            // The draft's text normalised as the lines are, its line breaks made spaces, so that a draft quoted with ">" or
            // wrapped differently still holds them.
            var draft = SameSourceOverlap.Normalise(draftOf(plan));
            if (lines.Any(comment => comment.Count(line => draft.Contains(line, StringComparison.Ordinal)) >= MinimumLines))
            {
                foreach (var step in asked)
                {
                    yield return (plan, step);
                }
            }
        }
    }

    // The distinct lines of a comment that can tell a copy, normalised as same-source deduplication normalises.
    private static List<string> Lines(string comment) =>
    [
        .. comment.ReplaceLineEndings("\n").Split('\n').Select(SameSourceOverlap.Normalise).Where(l => l.Length >= MinimumLine).Distinct(StringComparer.Ordinal),
    ];

    // Any step of the plan references the PR: tracker and locator equal.
    private static bool References(Plan plan, ResolvedReference pullRequest) =>
        plan.Steps.SelectMany(s => s.References).Any(r => r.Resolved is { } named
            && string.Equals(named.Tracker, pullRequest.Tracker, StringComparison.Ordinal)
            && string.Equals(named.Locator, pullRequest.Locator, StringComparison.Ordinal));
}
