using System.Globalization;
using Loom.Core;
using Loom.Core.Answering;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// The answers given on cards and the rows each changed (schema version 19): one <c>answer</c> row each,
/// its rows before and after as JSON in the shapes of the plan, step, step_trigger and decision tables, so that an undo
/// puts back every column, those no surface shows included. Only <c>undone_at</c> ever changes, once.
/// </summary>
internal sealed class AnswerRepository(Sql sql) : IAnswerRepository
{
    private const string Columns = "id, card, card_id, option, at, before, after, undone_at";

    public void Insert(AnswerRecord answer) => sql.Execute(
        """
        INSERT INTO answer (owner_id, id, card, card_id, option, at, at_ticks, before, after, undone_at)
        VALUES (@owner, @id, @card, @card_id, @option, @at, @ticks, @before, @after, @undone_at)
        """,
        ("@id", answer.Id.ToString()),
        ("@card", Codec.Name(answer.Card)),
        ("@card_id", answer.CardId),
        ("@option", answer.Option),
        ("@at", Codec.Instant(answer.At)),
        ("@ticks", answer.At.UtcTicks),
        ("@before", Codec.ToJson(StoredRows.From(answer.Before))),
        ("@after", Codec.ToJson(StoredRows.From(answer.After))),
        ("@undone_at", Codec.Instant(answer.UndoneAt)));

    public AnswerRecord? Get(AnswerId id) =>
        sql.Query($"SELECT {Columns} FROM answer WHERE owner_id = @owner AND id = @id", Read, ("@id", id.ToString())).SingleOrDefault();

    public IReadOnlyList<AnswerRecord> Since(DateTimeOffset since) => sql.Query(
        $"SELECT {Columns} FROM answer WHERE owner_id = @owner AND at_ticks >= @since ORDER BY at_ticks, seq",
        Read,
        ("@since", since.UtcTicks));

    public bool MarkUndone(AnswerId id, DateTimeOffset at) => sql.Execute(
        "UPDATE answer SET undone_at = @at WHERE owner_id = @owner AND id = @id AND undone_at IS NULL",
        ("@id", id.ToString()),
        ("@at", Codec.Instant(at))) == 1;

    private static AnswerRecord Read(SqliteDataReader r) => new(
        AnswerId.Parse(r.GetString(0)),
        Codec.Enum<AnswerCardKind>(r.GetString(1)),
        r.GetString(2),
        r.GetString(3),
        Codec.Instant(r.GetString(4)),
        Codec.FromJson<StoredRows>(r.GetString(5)).ToRows(),
        Codec.FromJson<StoredRows>(r.GetString(6)).ToRows(),
        Codec.NullableString(r, 7) is { } undone ? Codec.Instant(undone) : null);

    // The rows of one side of an answer.
    private sealed record StoredRows(List<StoredPlan> Plans, List<StoredDecision> Decisions)
    {
        public static StoredRows From(AnswerRows rows) => new([.. rows.Plans.Select(StoredPlan.From)], [.. rows.Decisions.Select(StoredDecision.From)]);

        public AnswerRows ToRows() => new([.. Plans.Select(p => p.ToPlan())], [.. Decisions.Select(d => d.ToDecision())]);
    }

    // A plan whole: the plan table's columns and its steps in order.
    private sealed record StoredPlan(
        string Id,
        string Status,
        string Excerpt,
        string Source,
        string SourceTimestamp,
        string CreatedAt,
        List<CommitmentByOther> CommitmentsByOthers,
        string PromptVersion,
        bool Edited,
        string? PresentedAt,
        bool ConfirmedInShadowMode,
        bool Private,
        string? MergedInto,
        List<StoredStep> Steps)
    {
        public static StoredPlan From(Plan plan) => new(
            plan.Id.ToString(),
            Codec.Name(plan.Status),
            plan.Excerpt.ToString(),
            plan.Source.Value,
            Codec.Instant(plan.SourceTimestamp),
            Codec.Instant(plan.CreatedAt),
            [.. plan.CommitmentsByOthers],
            plan.PromptVersion,
            plan.Edited,
            Codec.Instant(plan.PresentedAt),
            plan.ConfirmedInShadowMode,
            plan.Private,
            plan.MergedInto?.ToString(),
            [.. plan.Steps.Select(StoredStep.From)]);

        public Plan ToPlan() => new(
            PlanId.Parse(Id),
            Codec.Enum<PlanStatus>(Status),
            ExcerptId.Parse(Excerpt),
            new SourceKey(Source),
            Codec.Instant(SourceTimestamp),
            Codec.Instant(CreatedAt),
            [.. Steps.Select(s => s.ToStep())],
            CommitmentsByOthers,
            PromptVersion,
            Edited,
            PresentedAt is { } presented ? Codec.Instant(presented) : null,
            ConfirmedInShadowMode,
            Private,
            MergedInto is { } mergedInto ? PlanId.Parse(mergedInto) : null);
    }

    // A step whole: the step table's columns and its triggers in order, each as a step_trigger row.
    private sealed record StoredStep(
        string Id,
        string Action,
        string Description,
        List<StepReferences.Stored> References,
        List<StoredTrigger> Triggers,
        string State,
        string? DuplicateOfPlan,
        string? DuplicateOfStep,
        string? DuplicateOfDescription,
        string? Recurrence,
        string? NextPromptAt,
        string? Late,
        bool OwnerNotStated,
        bool NoPrompt,
        string? FindMeetingWith = null)
    {
        public static StoredStep From(Step step) => new(
            step.Id.ToString(),
            Codec.Name(step.Action),
            step.Description,
            [.. step.References.Select(r => new StepReferences.Stored(r.Text, r.Resolved is { } x ? StoredResolution.From(x) : null))],
            [.. step.Triggers.Select(StoredTrigger.From)],
            Codec.Name(step.State),
            step.PossibleDuplicateOf?.Plan.ToString(),
            step.PossibleDuplicateOf?.Step.ToString(),
            step.PossibleDuplicateOf?.Description,
            step.Recurrence?.ToString("c", CultureInfo.InvariantCulture),
            Codec.Instant(step.NextPromptAt),
            Codec.Instant(step.Late),
            step.OwnerNotStated,
            step.NoPrompt,
            step.FindMeetingWith);

        public Step ToStep() => new(
            StepId.Parse(Id),
            Codec.Enum<StepAction>(Action),
            Description,
            [.. References.Select(r => new StepReference(r.Text, r.Resolved?.ToReference()))],
            [.. Triggers.Select(t => t.ToTrigger())],
            Codec.Enum<StepState>(State),
            DuplicateOfPlan is { } plan ? new PossibleDuplicate(PlanId.Parse(plan), StepId.Parse(DuplicateOfStep!), DuplicateOfDescription!) : null,
            Recurrence is { } recurrence ? TimeSpan.ParseExact(recurrence, "c", CultureInfo.InvariantCulture) : null,
            NextPromptAt is { } next ? Codec.Instant(next) : null,
            Late is { } late ? Codec.Instant(late) : null,
            OwnerNotStated,
            NoPrompt)
        {
            FindMeetingWith = FindMeetingWith,
        };
    }

    // A decision whole: the decision table's columns, its JSON columns as the decision table writes them.
    private sealed record StoredDecision(
        string Id,
        string Kind,
        string? Plan,
        List<string> Steps,
        StoredTrigger? Trigger,
        List<DecisionRepository.StoredOption> Options,
        string Disposition,
        string OpenedAt,
        string? PresentedAt,
        string? DeferredAt,
        string? AnsweredAt,
        List<DecisionRepository.StoredAnswer> Answer,
        string? WithdrawnAt,
        string? Source,
        DecisionRepository.StoredNewValue? NewValue,
        List<DecisionRepository.StoredEvidence>? Evidence,
        List<StoredMeeting>? Meetings = null)
    {
        public static StoredDecision From(Decision d) => new(
            d.Id.ToString(),
            Codec.Name(d.Kind),
            d.Plan?.ToString(),
            [.. d.Steps.Select(s => s.ToString())],
            d.Trigger is { } trigger ? StoredTrigger.From(trigger) : null,
            [.. d.Options.Select(DecisionRepository.StoredOption.From)],
            Codec.Name(d.Disposition),
            Codec.Instant(d.OpenedAt),
            Codec.Instant(d.PresentedAt),
            Codec.Instant(d.DeferredAt),
            Codec.Instant(d.AnsweredAt),
            [.. d.Answer.Select(DecisionRepository.StoredAnswer.From)],
            Codec.Instant(d.WithdrawnAt),
            d.Source?.Value,
            d.NewValue is { } value ? new DecisionRepository.StoredNewValue(Codec.Instant(value.DueAt), value.Conditions) : null,
            d.Evidence is { } evidence
                ? [.. evidence.Select(e => new DecisionRepository.StoredEvidence(e.Mention.ToString(), e.Quote, e.Author, e.Source, Codec.Instant(e.WrittenAt)))]
                : null,
            d.Meetings is { } meetings ? [.. meetings.Select(StoredMeeting.From)] : null);

        public Decision ToDecision() => new(
            DecisionId.Parse(Id),
            Codec.Enum<DecisionKind>(Kind),
            Plan is { } plan ? PlanId.Parse(plan) : null,
            [.. Steps.Select(StepId.Parse)],
            Trigger?.ToTrigger(),
            [.. Options.Select(o => o.ToOption())],
            Codec.Enum<DecisionDisposition>(Disposition),
            Codec.Instant(OpenedAt),
            Instant(PresentedAt),
            Instant(DeferredAt),
            Instant(AnsweredAt),
            [.. Answer.Select(a => a.ToAnswer())],
            Instant(WithdrawnAt),
            Source is { } source ? new SourceKey(source) : null,
            NewValue?.ToNewValue(),
            Evidence is { } evidence ? [.. evidence.Select(e => e.ToEvidence())] : null,
            Meetings is { } meetings ? [.. meetings.Select(m => m.ToChoice())] : null);

        private static DateTimeOffset? Instant(string? text) => text is { } t ? Codec.Instant(t) : null;
    }
}
