using Loom.Core.Calendar;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Mentions;
using Loom.Core.Noise;
using Loom.Core.Plans;
using Loom.Core.Storage;

namespace Loom.Core.Answering;

/// <summary>
/// The transaction an answer runs in: every plan and decision the answer writes is read just before
/// its first write, so that the answer record keeps each row as it was before the answer and as the answer left it, whatever
/// rule of the core changed it (a step settled due, a decision opened or withdrawn). The answer itself runs unchanged over
/// it; only the plans and decisions are watched.
/// </summary>
internal sealed class AnswerRecorder(IStoreTransaction inner) : IStoreTransaction
{
    private readonly WatchedPlans _plans = new(inner.Plans);
    private readonly WatchedDecisions _decisions = new(inner.Decisions);

    public IPlanRepository Plans => _plans;

    public IExcerptRepository Excerpts => inner.Excerpts;

    public ISuggestionRepository Suggestions => inner.Suggestions;

    public INoiseLog Noise => inner.Noise;

    public ISourceRecordRepository Sources => inner.Sources;

    public IProposedStepRepository ProposedSteps => inner.ProposedSteps;

    public IAnalysisRepository Analyses => inner.Analyses;

    public IProviderCallRepository ProviderCalls => inner.ProviderCalls;

    public IDecisionRepository Decisions => _decisions;

    public IMentionRepository Mentions => inner.Mentions;

    public ICalendarRepository Calendar => inner.Calendar;

    public IAnswerRepository Answers => inner.Answers;

    public IStepImageRepository Images => inner.Images;

    public IPersonRepository People => inner.People;

    public IMeetingRepository Meetings => inner.Meetings;

    public ITranscriptWatchRepository TranscriptWatches => inner.TranscriptWatches;

    public ITeamKeysRepository TeamKeys => inner.TeamKeys;

    // The answer's caller commits the transaction it began, with the answer record in it.
    public void Commit() => throw new InvalidOperationException("An answer is committed with its record, by the command that began it.");

    public void Dispose()
    {
        // The transaction is the caller's to dispose.
    }

    /// <summary>
    /// The answer record of what was written so far: every plan and decision written whose row is not as it was, before and
    /// after. A row written back unchanged is left out, so that its undo touches nothing it did not change.
    /// </summary>
    public AnswerRecord Record(AnswerId id, AnswerCardKind card, string cardId, string option, DateTimeOffset at)
    {
        var plans = _plans.Touched
            .Select(t => (t.Before, After: inner.Plans.Get(t.Id)!))
            .Where(p => !p.After.Equals(p.Before))
            .ToList();
        var decisions = _decisions.Touched
            .Select(t => (t.Before, After: inner.Decisions.Get(t.Id)!))
            .Where(d => d.Before is null || !AnswerRowsCompare.Same(d.Before, d.After))
            .ToList();
        return new AnswerRecord(
            id,
            card,
            cardId,
            option,
            at,
            new AnswerRows([.. plans.Select(p => p.Before)], [.. decisions.Where(d => d.Before is not null).Select(d => d.Before!)]),
            new AnswerRows([.. plans.Select(p => p.After)], [.. decisions.Select(d => d.After)]));
    }

    // The plans an answer writes, each read before its first write. An answer never creates a plan: the record keeps no
    // plan an undo would have to withdraw.
    private sealed class WatchedPlans(IPlanRepository plans) : IPlanRepository
    {
        private readonly List<(PlanId Id, Plan Before)> _touched = [];

        public IReadOnlyList<(PlanId Id, Plan Before)> Touched => _touched;

        public Plan? Get(PlanId id) => plans.Get(id);

        public Plan? OfStep(StepId step) => plans.OfStep(step);

        public IReadOnlyList<Plan> List(PlanStatus status) => plans.List(status);

        public IReadOnlyList<Plan> MergedInto(PlanId plan) => plans.MergedInto(plan);

        public void Insert(Plan plan, PlanEvent created) =>
            throw new InvalidOperationException("An answer never creates a plan; its undo could not withdraw one.");

        public void Update(Plan plan, PlanEvent change) => Update(plan, [change]);

        public void Update(Plan plan, IReadOnlyList<PlanEvent> changes)
        {
            Watch(plan.Id);
            plans.Update(plan, changes);
        }

        // Presenting a candidate is not a change of the plan (see IPlanRepository.MarkPresented): it is not recorded.
        public void MarkPresented(PlanId id, DateTimeOffset at) => plans.MarkPresented(id, at);

        public IReadOnlyList<PlanEvent> History(PlanId id) => plans.History(id);

        public IReadOnlyList<PlanEvent> EventsSince(DateTimeOffset since) => plans.EventsSince(since);

        private void Watch(PlanId id)
        {
            if (_touched.All(t => t.Id != id))
            {
                _touched.Add((id, plans.Get(id)!));
            }
        }
    }

    // The decisions an answer writes, each read before its first write; one it inserts has no row before.
    private sealed class WatchedDecisions(IDecisionRepository decisions) : IDecisionRepository
    {
        private readonly List<(DecisionId Id, Decision? Before)> _touched = [];

        public IReadOnlyList<(DecisionId Id, Decision? Before)> Touched => _touched;

        public Decision? Get(DecisionId id) => decisions.Get(id);

        public IReadOnlyList<Decision> List() => decisions.List();

        public IReadOnlyList<Decision> Of(PlanId plan) => decisions.Of(plan);

        public void Insert(Decision decision)
        {
            decisions.Insert(decision);
            _touched.Add((decision.Id, null));
        }

        public bool Update(Decision decision, DecisionDisposition expected)
        {
            if (_touched.All(t => t.Id != decision.Id))
            {
                _touched.Add((decision.Id, decisions.Get(decision.Id)));
            }

            return decisions.Update(decision, expected);
        }
    }
}

/// <summary>How the rows of an answer are compared.</summary>
internal static class AnswerRowsCompare
{
    /// <summary>
    /// Two decisions with the same columns: a decision's record compares its lists by reference, so they are compared one
    /// by one, the meetings of an "is it this meeting?" card included. The stale mark is derived on
    /// reads, not stored, and is not compared.
    /// </summary>
    public static bool Same(Decision a, Decision b) =>
        a with { Steps = [], Options = [], Answer = [], Evidence = null, Meetings = null, Stale = false }
            == b with { Steps = [], Options = [], Answer = [], Evidence = null, Meetings = null, Stale = false }
        && a.Steps.SequenceEqual(b.Steps)
        && a.Options.SequenceEqual(b.Options)
        && a.Answer.SequenceEqual(b.Answer)
        && (a.Evidence ?? []).SequenceEqual(b.Evidence ?? [])
        && a.Evidence is null == b.Evidence is null
        && (a.Meetings ?? []).SequenceEqual(b.Meetings ?? [])
        && a.Meetings is null == b.Meetings is null;
}
