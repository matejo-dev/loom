using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Storage;

namespace Loom.Core.Mentions;

/// <summary>
/// The rules of mentions: every mention a feed reports is kept, at no
/// cost; a condition bound to mentions is checked against the mentions written after its plan's source, each condition and
/// mention together once, in one call for everything left to check; an ok answer records a check per pair it was sent to
/// check and opens or extends one <see cref="DecisionKind.MentionMatch"/> decision per condition; bad output leaves the
/// mentions it was sent not analysed until the user retries them; a provider that cannot be reached changes
/// nothing.
/// </summary>
internal static class MentionMatching
{
    /// <summary>
    /// Keeps each mention <paramref name="text"/> reports that is not kept yet for its source and comment, whatever becomes
    /// of the text itself: nothing is called for it.
    /// </summary>
    public static void Keep(IStoreTransaction tx, SourceKey source, SourceExcerpt text, DateTimeOffset now)
    {
        foreach (var reported in text.Mentions ?? [])
        {
            if (tx.Mentions.Find(source, reported.CommentId) is null)
            {
                tx.Mentions.Insert(new Mention(
                    MentionId.New(), source, reported.CommentId, reported.Author, reported.WrittenAt, reported.Text, text.Context,
                    text.Item, now, MentionStatus.Kept, null));
            }
        }
    }

    /// <summary>
    /// What one call checks, or null when nothing is left to check: every condition bound to mentions still waiting, of a
    /// pending step whose owner is stated in a confirmed plan not marked as confirmed in shadow mode, paired with every
    /// mention of the given status written after that plan's source and not yet checked with that condition. A poll checks
    /// the mentions kept; the user's retry checks those not analysed.
    /// </summary>
    public static MentionRound? Round(IStoreTransaction tx, MentionStatus status)
    {
        // NOTE: a plan confirmed in shadow mode is not evaluated until the user confirms it again, and a
        // step whose owner is not stated is not evaluated until the user answers whose it is: neither waits on
        // anything yet, so neither sends a condition.
        var conditions = tx.Plans.List(PlanStatus.Confirmed)
            .Where(p => !p.ConfirmedInShadowMode)
            .SelectMany(p => p.Steps
                .Where(s => s is { State: StepState.Pending, OwnerNotStated: false })
                .SelectMany(s => s.Triggers.OfType<UserAssertedTrigger>()
                    .Where(t => t is { Mentions: true, LatchedAt: null })
                    .Select(t => (Plan: p, Step: s, Trigger: t))))
            .ToList();
        if (conditions.Count == 0)
        {
            return null;
        }

        var mentions = tx.Mentions.List().Where(m => m.Status == status).ToList();
        var checkedBefore = Checked(tx);
        var pairs = new List<(int Condition, int Mention)>();
        for (var c = 0; c < conditions.Count; c++)
        {
            var (plan, step, trigger) = conditions[c];
            for (var m = 0; m < mentions.Count; m++)
            {
                // Written after the plan's source, as watched items are read from it: a mention between
                // the source and the confirmation still counts.
                if (mentions[m].WrittenAt > plan.SourceTimestamp && !checkedBefore.Contains((step.Id, trigger.Text, mentions[m].Id)))
                {
                    pairs.Add((c, m));
                }
            }
        }

        if (pairs.Count == 0)
        {
            return null;
        }

        // Only the conditions and mentions some pair needs are sent, each with an id of this call.
        var sentConditions = pairs.Select(p => p.Condition).Distinct().Order().ToList();
        var sentMentions = pairs.Select(p => p.Mention).Distinct().Order().ToList();
        var conditionIds = sentConditions.Select((c, i) => (c, Id: "c" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToDictionary(x => x.c, x => x.Id);
        var mentionIds = sentMentions.Select((m, i) => (m, Id: "m" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToDictionary(x => x.m, x => x.Id);

        var request = new MentionMatchRequest(
            [
                .. sentConditions.Select(c => new MentionCondition(
                    conditionIds[c], conditions[c].Trigger.Text, conditions[c].Step.Description, tx.Excerpts.Get(conditions[c].Plan.Excerpt)?.Context ?? string.Empty)),
            ],
            [.. sentMentions.Select(m => new MentionToCheck(mentionIds[m], mentions[m].Author, mentions[m].WrittenAt, mentions[m].Text, SourceOf(mentions[m])))]);

        return new MentionRound(
            request,
            sentConditions.ToDictionary(c => conditionIds[c], c => new RoundCondition(conditions[c].Plan.Id, conditions[c].Step.Id, conditions[c].Trigger)),
            sentMentions.ToDictionary(m => mentionIds[m], m => mentions[m]),
            [.. pairs.Select(p => (conditionIds[p.Condition], mentionIds[p.Mention]))]);
    }

    /// <summary>
    /// Records what <paramref name="outcome"/> changed, its provider calls apart: an ok answer records a
    /// check for each pair the call was sent to check and no one checked since, drops every match on any other pair, opens
    /// or extends a decision per condition matched that still waits, and makes the mentions it was sent kept again; bad
    /// output marks those mentions not analysed with the failure's detail; unavailable changes nothing.
    /// </summary>
    public static void Record(IStoreTransaction tx, MentionRound round, MentionMatchOutcome outcome, DateTimeOffset now)
    {
        switch (outcome)
        {
            case { Status: ExtractionStatus.Ok, Matches: { } matches }:
                var checkedBefore = Checked(tx);
                var left = round.Pairs
                    .Where(p => !checkedBefore.Contains(Key(round, p)))
                    .ToList();
                var leftSet = left.ToHashSet();
                var found = matches
                    .Select(m => (Pair: (m.ConditionId, m.MentionId), m.EvidenceQuote))
                    .Where(m => leftSet.Contains(m.Pair))
                    .DistinctBy(m => m.Pair)
                    .ToList();
                var matched = found.Select(m => m.Pair).ToHashSet();
                foreach (var pair in left)
                {
                    var (step, condition, mention) = Key(round, pair);
                    tx.Mentions.AddCheck(new MentionCheck(step, condition, mention, now, matched.Contains(pair)));
                }

                foreach (var (pair, quote) in found)
                {
                    Propose(tx, round.Conditions[pair.ConditionId], round.Mentions[pair.MentionId], quote, now);
                }

                SetStatus(tx, round, MentionStatus.Kept, null);
                break;

            case { Status: ExtractionStatus.Unavailable }:
                break;

            default:
                SetStatus(tx, round, MentionStatus.NotAnalysed, $"{outcome.Status}: {outcome.Detail}");
                break;
        }
    }

    /// <summary>A mention's source as the call and the decision write it, as the flyout titles write a PR.</summary>
    public static string SourceOf(Mention mention) =>
        mention.Item is { } item ? $"{item.Display} \"{item.Title}\"" : mention.Context;

    /// <summary>
    /// "This looks like '&lt;condition&gt;' happened: '&lt;quote&gt;' (&lt;author&gt;, &lt;source&gt;). Is it?", from the
    /// first evidence.
    /// </summary>
    public static string Title(Decision decision)
    {
        var first = decision.Evidence![0];
        return $"This looks like '{((UserAssertedTrigger)decision.Trigger!).Text}' happened: '{first.Quote}' ({first.Author}, {first.Source}). Is it?";
    }

    // The condition matched, if it still waits, gets the evidence: added to its decision not yet answered, which keeps its
    // disposition, or in a new one, open, so a flyout. One mention that matches two conditions opens two.
    private static void Propose(IStoreTransaction tx, RoundCondition condition, Mention mention, string quote, DateTimeOffset now)
    {
        // A confirmed plan and its steps are never deleted: the step is there, waiting or not.
        var plan = tx.Plans.Get(condition.Plan)!;
        var step = plan.Steps.Single(s => s.Id == condition.Step);
        if (step.State != StepState.Pending || !step.Triggers.Contains(condition.Trigger))
        {
            return;
        }

        var evidence = new MentionEvidence(mention.Id, quote, mention.Author, SourceOf(mention), mention.WrittenAt);
        var open = tx.Decisions.Of(plan.Id).FirstOrDefault(d =>
            DueSteps.Live(d) && d.Kind == DecisionKind.MentionMatch && d.Steps[0] == step.Id && Equals(d.Trigger, condition.Trigger));
        if (open is not null)
        {
            _ = tx.Decisions.Update(open with { Evidence = [.. open.Evidence ?? [], evidence] }, open.Disposition);
            return;
        }

        tx.Decisions.Insert(new Decision(
            DecisionId.New(), DecisionKind.MentionMatch, plan.Id, [step.Id], condition.Trigger,
            [new DecisionOption(step.Id, DecisionOptionKind.Yes), new DecisionOption(step.Id, DecisionOptionKind.No)],
            DecisionDisposition.Open, now, null, null, null, [], Evidence: [evidence]));
    }

    private static void SetStatus(IStoreTransaction tx, MentionRound round, MentionStatus status, string? detail)
    {
        foreach (var mention in round.Mentions.Values)
        {
            tx.Mentions.Update(mention with { Status = status, Detail = detail });
        }
    }

    // A check is keyed by the step, the condition's text and the mention, so that binding a condition away from mentions and
    // back checks nothing again.
    private static HashSet<(StepId Step, string Condition, MentionId Mention)> Checked(IStoreTransaction tx) =>
        [.. tx.Mentions.Checks().Select(c => (c.Step, c.Condition, c.Mention))];

    private static (StepId Step, string Condition, MentionId Mention) Key(MentionRound round, (string Condition, string Mention) pair)
    {
        var condition = round.Conditions[pair.Condition];
        return (condition.Step, condition.Trigger.Text, round.Mentions[pair.Mention].Id);
    }
}

/// <summary>
/// One call of the match operation as the core prepared it: the request, what each id of the call stands for, and the
/// pairs of a condition and a mention it was sent to check. A pair outside these (another condition's mention, or one
/// checked before) is in the request only because one call covers everything; a match on it is dropped.
/// </summary>
internal sealed record MentionRound(
    MentionMatchRequest Request,
    IReadOnlyDictionary<string, RoundCondition> Conditions,
    IReadOnlyDictionary<string, Mention> Mentions,
    IReadOnlyList<(string Condition, string Mention)> Pairs);

/// <summary>A condition sent in a call: its plan, its step and the trigger as the step held it then.</summary>
internal sealed record RoundCondition(PlanId Plan, StepId Step, UserAssertedTrigger Trigger);
