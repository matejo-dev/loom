using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loom.Core;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Mentions;
using Loom.Core.Noise;
using Loom.Core.Plans;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

internal sealed class PlanRepository(Sql sql, EventLog events) : IPlanRepository
{
    private const string Columns =
        "id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others, prompt_version, edited, presented_at, "
        + "confirmed_in_shadow_mode, private, merged_into";

    public Plan? Get(PlanId id) =>
        sql.Query($"SELECT {Columns} FROM plan WHERE owner_id = @owner AND id = @id", ReadPlan, ("@id", id.ToString()))
            .Select(WithSteps)
            .SingleOrDefault();

    public Plan? OfStep(StepId step) =>
        sql.Query("SELECT plan_id FROM step WHERE owner_id = @owner AND id = @step", r => PlanId.Parse(r.GetString(0)), ("@step", step.ToString()))
            .Select(Get)
            .SingleOrDefault();

    public IReadOnlyList<Plan> List(PlanStatus status) =>
        [.. sql.Query($"SELECT {Columns} FROM plan WHERE owner_id = @owner AND status = @status ORDER BY rowid", ReadPlan, ("@status", Codec.Name(status)))
            .Select(WithSteps)];

    public IReadOnlyList<Plan> MergedInto(PlanId plan) =>
        [.. sql.Query($"SELECT {Columns} FROM plan WHERE owner_id = @owner AND merged_into = @plan ORDER BY rowid", ReadPlan, ("@plan", plan.ToString()))
            .Select(WithSteps)];

    public void Insert(Plan plan, PlanEvent created)
    {
        sql.Execute(
            """
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at,
                              commitments_by_others, prompt_version, edited, presented_at, confirmed_in_shadow_mode, private, merged_into)
            VALUES (@owner, @id, @status, @excerpt, @source, @source_timestamp, @created_at,
                    @commitments, @prompt_version, @edited, @presented_at, @shadow, @private, @merged_into)
            """,
            PlanParameters(plan));
        InsertSteps(plan);
        events.AppendPlan(created);
    }

    public void Update(Plan plan, PlanEvent change) => Update(plan, [change]);

    public void Update(Plan plan, IReadOnlyList<PlanEvent> changes)
    {
        var changed = sql.Execute(
            """
            UPDATE plan SET status = @status, excerpt_id = @excerpt, source_key = @source,
                            source_timestamp = @source_timestamp, created_at = @created_at,
                            commitments_by_others = @commitments, prompt_version = @prompt_version,
                            edited = @edited, presented_at = @presented_at, confirmed_in_shadow_mode = @shadow,
                            private = @private, merged_into = @merged_into
            WHERE owner_id = @owner AND id = @id
            """,
            PlanParameters(plan));
        if (changed != 1)
        {
            throw new InvalidOperationException($"There is no plan {plan.Id} to update.");
        }

        // Triggers go with their steps (ON DELETE CASCADE).
        sql.Execute("DELETE FROM step WHERE owner_id = @owner AND plan_id = @id", ("@id", plan.Id.ToString()));
        InsertSteps(plan);
        foreach (var change in changes)
        {
            events.AppendPlan(change);
        }
    }

    public void MarkPresented(PlanId id, DateTimeOffset at)
    {
        var changed = sql.Execute(
            "UPDATE plan SET presented_at = @at WHERE owner_id = @owner AND id = @id AND presented_at IS NULL",
            ("@id", id.ToString()),
            ("@at", Codec.Instant(at)));
        if (changed == 1)
        {
            events.AppendNoise(new NoiseEvent(at, NoiseEventKind.CandidatePresented, id.ToString()));
        }
    }

    public IReadOnlyList<PlanEvent> History(PlanId id) => events.PlanHistory(id);

    public IReadOnlyList<PlanEvent> EventsSince(DateTimeOffset since) => events.PlanSince(since);

    private static (string, object?)[] PlanParameters(Plan plan) =>
    [
        ("@id", plan.Id.ToString()),
        ("@status", Codec.Name(plan.Status)),
        ("@excerpt", plan.Excerpt.ToString()),
        ("@source", plan.Source.Value),
        ("@source_timestamp", Codec.Instant(plan.SourceTimestamp)),
        ("@created_at", Codec.Instant(plan.CreatedAt)),
        ("@commitments", Codec.ToJson(plan.CommitmentsByOthers)),
        ("@prompt_version", plan.PromptVersion),
        ("@edited", plan.Edited ? 1 : 0),
        ("@presented_at", Codec.Instant(plan.PresentedAt)),
        ("@shadow", plan.ConfirmedInShadowMode ? 1 : 0),
        ("@private", plan.Private ? 1 : 0),
        ("@merged_into", plan.MergedInto?.ToString()),
    ];

    private static Plan ReadPlan(SqliteDataReader r) => new(
        PlanId.Parse(r.GetString(0)),
        Codec.Enum<PlanStatus>(r.GetString(1)),
        ExcerptId.Parse(r.GetString(2)),
        new SourceKey(r.GetString(3)),
        Codec.Instant(r.GetString(4)),
        Codec.Instant(r.GetString(5)),
        [],
        Codec.FromJson<List<CommitmentByOther>>(r.GetString(6)),
        r.GetString(7),
        r.GetInt64(8) != 0,
        Codec.NullableString(r, 9) is { } presented ? Codec.Instant(presented) : null,
        r.GetInt64(10) != 0,
        r.GetInt64(11) != 0,
        Codec.NullableString(r, 12) is { } mergedInto ? PlanId.Parse(mergedInto) : null);

    private void InsertSteps(Plan plan)
    {
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            sql.Execute(
                """
                INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state,
                                  duplicate_of_plan, duplicate_of_step, duplicate_of_description,
                                  recurrence, next_prompt_at, late, owner_not_stated, no_prompt, find_meeting_with)
                VALUES (@owner, @id, @plan, @ordinal, @action, @description, @refs, @state,
                        @duplicate_of_plan, @duplicate_of_step, @duplicate_of_description,
                        @recurrence, @next_prompt_at, @late, @owner_not_stated, @no_prompt, @find_meeting_with)
                """,
                ("@id", step.Id.ToString()),
                ("@plan", plan.Id.ToString()),
                ("@ordinal", i),
                ("@action", Codec.Name(step.Action)),
                ("@description", step.Description),
                ("@refs", StepReferences.ToJson(step.References)),
                ("@state", Codec.Name(step.State)),
                ("@duplicate_of_plan", step.PossibleDuplicateOf?.Plan.ToString()),
                ("@duplicate_of_step", step.PossibleDuplicateOf?.Step.ToString()),
                ("@duplicate_of_description", step.PossibleDuplicateOf?.Description),
                ("@recurrence", step.Recurrence?.ToString("c", CultureInfo.InvariantCulture)),
                ("@next_prompt_at", Codec.Instant(step.NextPromptAt)),
                ("@late", Codec.Instant(step.Late)),
                ("@owner_not_stated", step.OwnerNotStated ? 1 : 0),
                ("@no_prompt", step.NoPrompt ? 1 : 0),
                ("@find_meeting_with", step.FindMeetingWith));

            for (var t = 0; t < step.Triggers.Count; t++)
            {
                var row = StoredTrigger.From(step.Triggers[t]);
                sql.Execute(
                    """
                    INSERT INTO step_trigger (owner_id, step_id, ordinal, kind, after_step_id, at, text, latched_at, condition,
                                              reference, state, states, watermark, blocked, mentions, meeting)
                    VALUES (@owner, @step, @ordinal, @kind, @after, @at, @text, @latched_at, @condition,
                            @reference, @state, @states, @watermark, @blocked, @mentions, @meeting)
                    """,
                    ("@step", step.Id.ToString()),
                    ("@ordinal", t),
                    ("@kind", row.Kind),
                    ("@after", row.Step),
                    ("@at", row.At),
                    ("@text", row.Text),
                    ("@latched_at", row.LatchedAt),
                    ("@condition", row.Condition),
                    ("@reference", row.Reference is { } reference ? Codec.ToJson(reference) : null),
                    ("@state", row.State),
                    ("@states", row.States is { } states ? Codec.ToJson(states) : null),
                    ("@watermark", row.Watermark),
                    ("@blocked", row.Blocked),
                    ("@mentions", row.Mentions ? 1 : 0),
                    ("@meeting", row.Meeting is { } meeting ? Codec.ToJson(meeting) : null));
            }
        }
    }

    private Plan WithSteps(Plan plan)
    {
        var steps = sql.Query(
            """
            SELECT id, action, description, refs, state, duplicate_of_plan, duplicate_of_step, duplicate_of_description,
                   recurrence, next_prompt_at, late, owner_not_stated, no_prompt, find_meeting_with
            FROM step WHERE owner_id = @owner AND plan_id = @plan ORDER BY ordinal
            """,
            r => new Step(
                StepId.Parse(r.GetString(0)),
                Codec.Enum<StepAction>(r.GetString(1)),
                r.GetString(2),
                StepReferences.FromJson(r.GetString(3)),
                [],
                Codec.Enum<StepState>(r.GetString(4)),
                Codec.NullableString(r, 5) is { } duplicateOf
                    ? new PossibleDuplicate(PlanId.Parse(duplicateOf), StepId.Parse(r.GetString(6)), r.GetString(7))
                    : null,
                Codec.NullableString(r, 8) is { } recurrence ? TimeSpan.ParseExact(recurrence, "c", CultureInfo.InvariantCulture) : null,
                Codec.NullableString(r, 9) is { } nextPromptAt ? Codec.Instant(nextPromptAt) : null,
                Codec.NullableString(r, 10) is { } late ? Codec.Instant(late) : null,
                r.GetInt64(11) != 0,
                r.GetInt64(12) != 0)
            {
                FindMeetingWith = Codec.NullableString(r, 13),
            },
            ("@plan", plan.Id.ToString()));

        return plan with { Steps = [.. steps.Select(s => s with { Triggers = Triggers(s.Id) })] };
    }

    private List<Trigger> Triggers(StepId step) => sql.Query(
        """
        SELECT kind, after_step_id, at, text, latched_at, condition, reference, state, states, watermark, blocked, mentions, meeting
        FROM step_trigger WHERE owner_id = @owner AND step_id = @step ORDER BY ordinal
        """,
        r => new StoredTrigger(
            r.GetString(0), Codec.NullableString(r, 1), Codec.NullableString(r, 2), Codec.NullableString(r, 3),
            Codec.NullableString(r, 4), Codec.NullableString(r, 5),
            Codec.NullableString(r, 6) is { } reference ? Codec.FromJson<StoredResolution>(reference) : null,
            Codec.NullableString(r, 7),
            Codec.NullableString(r, 8) is { } states ? Codec.FromJson<List<string>>(states) : null,
            Codec.NullableString(r, 9),
            Codec.NullableString(r, 10),
            r.GetInt64(11) != 0,
            Codec.NullableString(r, 12) is { } meeting ? Codec.FromJson<StoredMeeting>(meeting) : null).ToTrigger(),
        ("@step", step.ToString()));
}

internal sealed class ExcerptRepository(Sql sql) : IExcerptRepository
{
    private const string Columns =
        "id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id, origin_remote, origin_branch";

    public Excerpt? Get(ExcerptId id) =>
        sql.Query($"SELECT {Columns} FROM excerpt WHERE owner_id = @owner AND id = @id", Read, ("@id", id.ToString()))
            .SingleOrDefault();

    public Excerpt? Find(SourceKey source, string contentHash) =>
        sql.Query(
            $"SELECT {Columns} FROM excerpt WHERE owner_id = @owner AND source_key = @source AND content_hash = @hash",
            Read,
            ("@source", source.Value),
            ("@hash", contentHash))
            .SingleOrDefault();

    public IReadOnlyList<Excerpt> List(ExcerptStatus status) =>
        sql.Query($"SELECT {Columns} FROM excerpt WHERE owner_id = @owner AND status = @status ORDER BY rowid", Read, ("@status", Codec.Name(status)));

    public IReadOnlyList<Excerpt> From(SourceKey source) =>
        sql.Query($"SELECT {Columns} FROM excerpt WHERE owner_id = @owner AND source_key = @source ORDER BY rowid", Read, ("@source", source.Value));

    public void Insert(Excerpt excerpt) => sql.Execute(
        """
        INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                             origin_remote, origin_branch)
        VALUES (@owner, @id, @source, @kind, @timestamp, @context, @text, @hash, @status, @detail, @added_at, @candidate,
                @origin_remote, @origin_branch)
        """,
        Parameters(excerpt));

    public void Update(Excerpt excerpt)
    {
        var changed = sql.Execute(
            """
            UPDATE excerpt SET source_key = @source, kind = @kind, timestamp = @timestamp, context = @context, text = @text,
                               content_hash = @hash, status = @status, detail = @detail, added_at = @added_at, candidate_id = @candidate,
                               origin_remote = @origin_remote, origin_branch = @origin_branch
            WHERE owner_id = @owner AND id = @id
            """,
            Parameters(excerpt));
        if (changed != 1)
        {
            throw new InvalidOperationException($"There is no excerpt {excerpt.Id} to update.");
        }
    }

    private static (string, object?)[] Parameters(Excerpt e) =>
    [
        ("@id", e.Id.ToString()),
        ("@source", e.Source.Value),
        ("@kind", Codec.Name(e.Kind)),
        ("@timestamp", Codec.Instant(e.Timestamp)),
        ("@context", e.Context),
        ("@text", e.Text),
        ("@hash", e.ContentHash),
        ("@status", Codec.Name(e.Status)),
        ("@detail", e.Detail),
        ("@added_at", Codec.Instant(e.AddedAt)),
        ("@candidate", e.Candidate?.ToString()),
        ("@origin_remote", e.Origin?.RemoteUrl),
        ("@origin_branch", e.Origin?.Branch),
    ];

    private static Excerpt Read(SqliteDataReader r) => new(
        ExcerptId.Parse(r.GetString(0)),
        new SourceKey(r.GetString(1)),
        Codec.Enum<SourceKind>(r.GetString(2)),
        Codec.Instant(r.GetString(3)),
        r.GetString(4),
        r.GetString(5),
        r.GetString(6),
        Codec.Enum<ExcerptStatus>(r.GetString(7)),
        Codec.NullableString(r, 8),
        Codec.Instant(r.GetString(9)),
        Codec.NullableString(r, 10) is { } candidate ? PlanId.Parse(candidate) : null,
        Codec.NullableString(r, 11) is { } remote ? new GitOrigin(remote, Codec.NullableString(r, 12)) : null);
}

internal sealed class SuggestionRepository(Sql sql) : ISuggestionRepository
{
    private const string Columns = "s.id, s.excerpt_id, s.type, s.text, s.created_at, s.state, s.answered_at, s.plan_id";

    public void Insert(Suggestion suggestion) => sql.Execute(
        """
        INSERT INTO suggestion (owner_id, id, excerpt_id, type, text, created_at, state, answered_at, plan_id)
        VALUES (@owner, @id, @excerpt, @type, @text, @created_at, @state, @answered_at, @plan)
        """,
        ("@id", suggestion.Id.ToString()),
        ("@excerpt", suggestion.Excerpt.ToString()),
        ("@type", suggestion.Type),
        ("@text", suggestion.Text),
        ("@created_at", Codec.Instant(suggestion.CreatedAt)),
        ("@state", Codec.Name(suggestion.State)),
        ("@answered_at", Codec.Instant(suggestion.AnsweredAt)),
        ("@plan", suggestion.Plan?.ToString()));

    public Suggestion? Get(SuggestionId id) => sql.Query(
        $"SELECT {Columns} FROM suggestion s WHERE s.owner_id = @owner AND s.id = @id",
        Read,
        ("@id", id.ToString())).SingleOrDefault();

    // The answer only: a suggestion's type, text and excerpt never change.
    public void Update(Suggestion suggestion) => sql.Execute(
        "UPDATE suggestion SET state = @state, answered_at = @answered_at, plan_id = @plan WHERE owner_id = @owner AND id = @id",
        ("@id", suggestion.Id.ToString()),
        ("@state", Codec.Name(suggestion.State)),
        ("@answered_at", Codec.Instant(suggestion.AnsweredAt)),
        ("@plan", suggestion.Plan?.ToString()));

    public IReadOnlyList<Suggestion> List() => sql.Query(
        $"SELECT {Columns} FROM suggestion s WHERE s.owner_id = @owner ORDER BY s.rowid",
        Read);

    public IReadOnlyList<Suggestion> From(SourceKey source) => sql.Query(
        $"""
        SELECT {Columns}
        FROM suggestion s JOIN excerpt e ON e.owner_id = s.owner_id AND e.id = s.excerpt_id
        WHERE s.owner_id = @owner AND e.source_key = @source
        ORDER BY s.rowid
        """,
        Read,
        ("@source", source.Value));

    public void TypeShown(string type, DateTimeOffset at) => sql.Execute(
        "INSERT INTO suggestion_type_shown (owner_id, type, at) VALUES (@owner, @type, @at)",
        ("@type", type),
        ("@at", Codec.Instant(at)));

    // Every time a type was shown again, the latest kept per type; compared as instants, whatever offset each was written with.
    public IReadOnlyDictionary<string, DateTimeOffset> TypesShown() => sql.Query(
            "SELECT type, at FROM suggestion_type_shown WHERE owner_id = @owner",
            r => (Type: r.GetString(0), At: Codec.Instant(r.GetString(1))))
        .GroupBy(shown => shown.Type, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.Max(shown => shown.At), StringComparer.Ordinal);

    private static Suggestion Read(SqliteDataReader r) => new(
        SuggestionId.Parse(r.GetString(0)),
        ExcerptId.Parse(r.GetString(1)),
        r.GetString(2),
        r.GetString(3),
        Codec.Instant(r.GetString(4)))
    {
        State = Codec.Enum<SuggestionState>(r.GetString(5)),
        AnsweredAt = Codec.NullableString(r, 6) is { } answered ? Codec.Instant(answered) : null,
        Plan = Codec.NullableString(r, 7) is { } plan ? PlanId.Parse(plan) : null,
    };
}

internal sealed class SourceRecordRepository(Sql sql) : ISourceRecordRepository
{
    private const string Columns =
        "source_key, feed, watermark, failure_kind, failure_detail, consecutive_failures, last_failed_at, baselined_at, failing_since, display_name, switched_off_at";

    public SourceRecord? Get(SourceKey source) =>
        sql.Query($"SELECT {Columns} FROM source_record WHERE owner_id = @owner AND source_key = @source", Read, ("@source", source.Value))
            .SingleOrDefault();

    public IReadOnlyList<SourceRecord> List() =>
        sql.Query($"SELECT {Columns} FROM source_record WHERE owner_id = @owner ORDER BY rowid", Read);

    // An upsert keeps the row, and so its place in List.
    public void Save(SourceRecord record) => sql.Execute(
        """
        INSERT INTO source_record (owner_id, source_key, feed, watermark, failure_kind, failure_detail, consecutive_failures,
                                   last_failed_at, baselined_at, failing_since, display_name, switched_off_at)
        VALUES (@owner, @source, @feed, @watermark, @kind, @detail, @failures, @last_failed_at, @baselined_at, @failing_since,
                @display_name, @switched_off_at)
        ON CONFLICT (owner_id, source_key) DO UPDATE SET
            feed = excluded.feed, watermark = excluded.watermark, failure_kind = excluded.failure_kind,
            failure_detail = excluded.failure_detail, consecutive_failures = excluded.consecutive_failures,
            last_failed_at = excluded.last_failed_at, baselined_at = excluded.baselined_at, failing_since = excluded.failing_since,
            display_name = excluded.display_name, switched_off_at = excluded.switched_off_at
        """,
        ("@source", record.Source.Value),
        ("@feed", record.Feed.Value),
        ("@watermark", record.Watermark?.Value),
        ("@kind", record.Failure is { } failure ? Codec.Name(failure.Kind) : null),
        ("@detail", record.Failure?.Detail),
        ("@failures", record.ConsecutiveFailures),
        ("@last_failed_at", Codec.Instant(record.LastFailedAt)),
        ("@baselined_at", Codec.Instant(record.BaselinedAt)),
        ("@failing_since", Codec.Instant(record.FailingSince)),
        ("@display_name", record.DisplayName),
        ("@switched_off_at", Codec.Instant(record.SwitchedOffAt)));

    private static SourceRecord Read(SqliteDataReader r) => new(
        new SourceKey(r.GetString(0)),
        new SourceKey(r.GetString(1)),
        Codec.NullableString(r, 2) is { } watermark ? new Watermark(watermark) : null,
        Codec.NullableString(r, 3) is { } kind ? new SourceFailure(Codec.Enum<SourceFailureKind>(kind), r.GetString(4)) : null,
        r.GetInt32(5),
        Codec.NullableString(r, 6) is { } failedAt ? Codec.Instant(failedAt) : null,
        Codec.NullableString(r, 7) is { } baselinedAt ? Codec.Instant(baselinedAt) : null,
        Codec.NullableString(r, 8) is { } failingSince ? Codec.Instant(failingSince) : null,
        Codec.NullableString(r, 9),
        Codec.NullableString(r, 10) is { } switchedOffAt ? Codec.Instant(switchedOffAt) : null);
}

internal sealed class ProposedStepRepository(Sql sql) : IProposedStepRepository
{
    private const string Columns = "source_key, plan_id, step_id, action, trigger_kind, due_date, refs, description, possible_duplicate_of";

    public void Add(ProposedStep step) => sql.Execute(
        """
        INSERT INTO proposed_step (owner_id, step_id, plan_id, source_key, action, trigger_kind, due_date, refs, description,
                                   possible_duplicate_of)
        VALUES (@owner, @step, @plan, @source, @action, @trigger, @due_date, @refs, @description, @possible_duplicate_of)
        """,
        ("@step", step.Step.ToString()),
        ("@plan", step.Plan.ToString()),
        ("@source", step.Source.Value),
        ("@action", Codec.Name(step.Action)),
        ("@trigger", Codec.Name(step.Trigger)),
        ("@due_date", step.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        ("@refs", Codec.ToJson(step.References)),
        ("@description", step.Description),
        ("@possible_duplicate_of", step.PossibleDuplicateOf?.ToString()));

    public IReadOnlyList<ProposedStep> From(SourceKey source) => sql.Query(
        $"SELECT {Columns} FROM proposed_step WHERE owner_id = @owner AND source_key = @source ORDER BY rowid",
        Read,
        ("@source", source.Value));

    public IReadOnlyList<ProposedStep> Of(PlanId plan) => sql.Query(
        $"SELECT {Columns} FROM proposed_step WHERE owner_id = @owner AND plan_id = @plan ORDER BY rowid",
        Read,
        ("@plan", plan.ToString()));

    private static ProposedStep Read(SqliteDataReader r) => new(
        new SourceKey(r.GetString(0)),
        PlanId.Parse(r.GetString(1)),
        StepId.Parse(r.GetString(2)),
        Codec.Enum<ExtractedAction>(r.GetString(3)),
        Codec.Enum<ExtractedTrigger>(r.GetString(4)),
        Codec.NullableString(r, 5) is { } due ? DateOnly.ParseExact(due, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
        Codec.FromJson<List<string>>(r.GetString(6)),
        r.GetString(7),
        Codec.NullableString(r, 8) is { } duplicateOf ? StepId.Parse(duplicateOf) : null);
}

/// <summary>
/// The analysis table (schema version 5). The result is stored in the extraction schema's own names (snake
/// case, enum values by name), so that a row reads like the answer the model gave.
/// </summary>
internal sealed class AnalysisRepository(Sql sql) : IAnalysisRepository
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    public void Add(Analysis analysis) => sql.Execute(
        """
        INSERT INTO analysis (owner_id, excerpt_id, at, prompt_version, model, result, dropped)
        VALUES (@owner, @excerpt, @at, @prompt_version, @model, @result, @dropped)
        """,
        ("@excerpt", analysis.Excerpt.ToString()),
        ("@at", Codec.Instant(analysis.At)),
        ("@prompt_version", analysis.PromptVersion),
        ("@model", analysis.Model),
        ("@result", JsonSerializer.Serialize(analysis.Result, Json)),
        ("@dropped", JsonSerializer.Serialize(
            analysis.Dropped.Select(d => new StoredDrop(d.Step, d.Plan.ToString(), d.Repeats.ToString())).ToList(), Json)));

    public IReadOnlyList<Analysis> Of(ExcerptId excerpt) => sql.Query(
        """
        SELECT excerpt_id, at, prompt_version, model, result, dropped
        FROM analysis WHERE owner_id = @owner AND excerpt_id = @excerpt ORDER BY seq
        """,
        r => new Analysis(
            ExcerptId.Parse(r.GetString(0)),
            Codec.Instant(r.GetString(1)),
            r.GetString(2),
            Codec.NullableString(r, 3),
            Read<ExtractionResult>(r.GetString(4)),
            [.. Read<List<StoredDrop>>(r.GetString(5)).Select(d => new DroppedStep(d.Step, PlanId.Parse(d.Plan), StepId.Parse(d.Repeats)))]),
        ("@excerpt", excerpt.ToString()));

    public void Delete(ExcerptId excerpt) => sql.Execute(
        "DELETE FROM analysis WHERE owner_id = @owner AND excerpt_id = @excerpt", ("@excerpt", excerpt.ToString()));

    private static T Read<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidOperationException("Null JSON in the analysis table.");

    private sealed record StoredDrop(ExtractedStep Step, string Plan, string Repeats);
}

/// <summary>
/// The provider_call table (schema version 6, version 13 lets a call serve no excerpt). A count or a cost the service did not report is NULL; SQL's SUM
/// skips NULLs and is NULL over none, so a total sums only what was reported.
/// </summary>
internal sealed class ProviderCallRepository(Sql sql) : IProviderCallRepository
{
    private const string Columns =
        "excerpt_id, at, operation, provider, billing, outcome, model, input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, cost_usd";

    public void Add(ProviderCallRecord call) => sql.Execute(
        """
        INSERT INTO provider_call (owner_id, excerpt_id, at, at_ticks, operation, provider, billing, outcome, model,
                                   input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, cost_usd)
        VALUES (@owner, @excerpt, @at, @ticks, @operation, @provider, @billing, @outcome, @model,
                @input, @cache_read, @cache_write, @output, @cost)
        """,
        ("@excerpt", call.Excerpt?.ToString()),
        ("@at", Codec.Instant(call.At)),
        ("@ticks", call.At.UtcTicks),
        ("@operation", Codec.Name(call.Operation)),
        ("@provider", call.Call.Provider),
        ("@billing", Codec.Name(call.Call.Billing)),
        ("@outcome", Codec.Name(call.Call.Outcome)),
        ("@model", call.Call.Model),
        ("@input", call.Call.InputTokens),
        ("@cache_read", call.Call.CacheReadTokens),
        ("@cache_write", call.Call.CacheWriteTokens),
        ("@output", call.Call.OutputTokens),
        ("@cost", call.Call.CostUsd));

    public IReadOnlyList<ProviderCallRecord> Of(ExcerptId excerpt) => sql.Query(
        $"SELECT {Columns} FROM provider_call WHERE owner_id = @owner AND excerpt_id = @excerpt ORDER BY seq",
        Read,
        ("@excerpt", excerpt.ToString()));

    public IReadOnlyList<ProviderCallRecord> Of(LlmOperation operation) => sql.Query(
        $"SELECT {Columns} FROM provider_call WHERE owner_id = @owner AND operation = @operation ORDER BY seq",
        Read,
        ("@operation", Codec.Name(operation)));

    public IReadOnlyList<ProviderCallTotals> TotalsSince(DateTimeOffset since) => sql.Query(
        """
        SELECT provider, billing, model, COUNT(*),
               SUM(CASE WHEN input_tokens IS NULL AND cache_read_tokens IS NULL AND cache_write_tokens IS NULL
                             AND output_tokens IS NULL THEN 1 ELSE 0 END),
               SUM(input_tokens), SUM(cache_read_tokens), SUM(cache_write_tokens), SUM(output_tokens), SUM(cost_usd)
        FROM provider_call WHERE owner_id = @owner AND at_ticks >= @since
        GROUP BY provider, billing, model
        ORDER BY provider, model
        """,
        r => new ProviderCallTotals(
            r.GetString(0),
            Codec.Enum<ProviderBilling>(r.GetString(1)),
            Codec.NullableString(r, 2),
            r.GetInt32(3),
            r.GetInt32(4),
            NullableLong(r, 5),
            NullableLong(r, 6),
            NullableLong(r, 7),
            NullableLong(r, 8),
            r.IsDBNull(9) ? null : r.GetDouble(9)),
        ("@since", since.UtcTicks));

    // A call of the match operation serves no excerpt (schema version 13).
    private static ProviderCallRecord Read(SqliteDataReader r) => new(
        Codec.NullableString(r, 0) is { } excerpt ? ExcerptId.Parse(excerpt) : null,
        Codec.Instant(r.GetString(1)),
        Codec.Enum<LlmOperation>(r.GetString(2)),
        new ProviderCall(
            r.GetString(3),
            Codec.Enum<ProviderBilling>(r.GetString(4)),
            Codec.Enum<ExtractionStatus>(r.GetString(5)),
            Codec.NullableString(r, 6),
            NullableInt(r, 7),
            NullableInt(r, 8),
            NullableInt(r, 9),
            NullableInt(r, 10),
            r.IsDBNull(11) ? null : r.GetDouble(11)));

    private static int? NullableInt(SqliteDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetInt32(ordinal);

    private static long? NullableLong(SqliteDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetInt64(ordinal);
}

/// <summary>
/// The decision table (schema version 9, version 11 adds the new value of "change this step?", version
/// 13 the evidence of a mention match, version 21 the meetings of "is it this meeting?"). Steps,
/// options and the answer are JSON arrays, the trigger and the new value JSON objects, the trigger in the shape of a
/// <c>step_trigger</c> row; a notice has no plan and names its source. An update is a compare-and-set on the disposition.
/// </summary>
internal sealed class DecisionRepository(Sql sql) : IDecisionRepository
{
    private const string Columns =
        "id, kind, plan_id, steps, on_trigger, options, disposition, opened_at, presented_at, deferred_at, answered_at, answer, withdrawn_at, "
        + "source_key, new_value, evidence, meetings";

    public Decision? Get(DecisionId id) =>
        sql.Query($"SELECT {Columns} FROM decision WHERE owner_id = @owner AND id = @id", Read, ("@id", id.ToString())).SingleOrDefault();

    public IReadOnlyList<Decision> List() => sql.Query($"SELECT {Columns} FROM decision WHERE owner_id = @owner ORDER BY rowid", Read);

    public IReadOnlyList<Decision> Of(PlanId plan) =>
        sql.Query($"SELECT {Columns} FROM decision WHERE owner_id = @owner AND plan_id = @plan ORDER BY rowid", Read, ("@plan", plan.ToString()));

    public void Insert(Decision decision) => sql.Execute(
        """
        INSERT INTO decision (owner_id, id, kind, plan_id, steps, on_trigger, options, disposition, opened_at, presented_at,
                              deferred_at, answered_at, answer, withdrawn_at, source_key, new_value, evidence, meetings)
        VALUES (@owner, @id, @kind, @plan, @steps, @trigger, @options, @disposition, @opened_at, @presented_at,
                @deferred_at, @answered_at, @answer, @withdrawn_at, @source, @new_value, @evidence, @meetings)
        """,
        Parameters(decision));

    public bool Update(Decision decision, DecisionDisposition expected) => sql.Execute(
        """
        UPDATE decision SET kind = @kind, plan_id = @plan, steps = @steps, on_trigger = @trigger, options = @options,
                            disposition = @disposition, opened_at = @opened_at, presented_at = @presented_at,
                            deferred_at = @deferred_at, answered_at = @answered_at, answer = @answer, withdrawn_at = @withdrawn_at,
                            source_key = @source, new_value = @new_value, evidence = @evidence, meetings = @meetings
        WHERE owner_id = @owner AND id = @id AND disposition = @expected
        """,
        [.. Parameters(decision), ("@expected", Codec.Name(expected))]) == 1;

    private static (string, object?)[] Parameters(Decision d) =>
    [
        ("@id", d.Id.ToString()),
        ("@kind", Codec.Name(d.Kind)),
        ("@plan", d.Plan?.ToString()),
        ("@steps", Codec.ToJson(d.Steps.Select(s => s.ToString()))),
        ("@trigger", d.Trigger is { } trigger ? Codec.ToJson(StoredTrigger.From(trigger)) : null),
        ("@options", Codec.ToJson(d.Options.Select(StoredOption.From))),
        ("@disposition", Codec.Name(d.Disposition)),
        ("@opened_at", Codec.Instant(d.OpenedAt)),
        ("@presented_at", Codec.Instant(d.PresentedAt)),
        ("@deferred_at", Codec.Instant(d.DeferredAt)),
        ("@answered_at", Codec.Instant(d.AnsweredAt)),
        ("@answer", Codec.ToJson(d.Answer.Select(StoredAnswer.From))),
        ("@withdrawn_at", Codec.Instant(d.WithdrawnAt)),
        ("@source", d.Source?.Value),
        ("@new_value", d.NewValue is { } value ? Codec.ToJson(new StoredNewValue(Codec.Instant(value.DueAt), value.Conditions)) : null),
        ("@evidence", d.Evidence is { } evidence
            ? Codec.ToJson(evidence.Select(e => new StoredEvidence(e.Mention.ToString(), e.Quote, e.Author, e.Source, Codec.Instant(e.WrittenAt))))
            : null),
        ("@meetings", d.Meetings is { } meetings ? Codec.ToJson(meetings.Select(StoredMeeting.From)) : null),
    ];

    private static Decision Read(SqliteDataReader r) => new(
        DecisionId.Parse(r.GetString(0)),
        Codec.Enum<DecisionKind>(r.GetString(1)),
        Codec.NullableString(r, 2) is { } plan ? PlanId.Parse(plan) : null,
        [.. Codec.FromJson<List<string>>(r.GetString(3)).Select(StepId.Parse)],
        Codec.NullableString(r, 4) is { } trigger ? Codec.FromJson<StoredTrigger>(trigger).ToTrigger() : null,
        [.. Codec.FromJson<List<StoredOption>>(r.GetString(5)).Select(o => o.ToOption())],
        Codec.Enum<DecisionDisposition>(r.GetString(6)),
        Codec.Instant(r.GetString(7)),
        Instant(r, 8),
        Instant(r, 9),
        Instant(r, 10),
        [.. Codec.FromJson<List<StoredAnswer>>(r.GetString(11)).Select(a => a.ToAnswer())],
        Instant(r, 12),
        Codec.NullableString(r, 13) is { } source ? new SourceKey(source) : null,
        Codec.NullableString(r, 14) is { } value ? Codec.FromJson<StoredNewValue>(value).ToNewValue() : null,
        Codec.NullableString(r, 15) is { } evidence ? [.. Codec.FromJson<List<StoredEvidence>>(evidence).Select(e => e.ToEvidence())] : null,
        Codec.NullableString(r, 16) is { } meetings ? [.. Codec.FromJson<List<StoredMeeting>>(meetings).Select(m => m.ToChoice())] : null);

    private static DateTimeOffset? Instant(SqliteDataReader r, int ordinal) =>
        Codec.NullableString(r, ordinal) is { } text ? Codec.Instant(text) : null;

    // The meeting an "other meeting" option binds (schema version 21); options stored before have none. Options stored
    // before schema version 29 also carry "available", always true since that version, which is not read.
    internal sealed record StoredOption(string Step, string Kind, string? Meeting = null)
    {
        public static StoredOption From(DecisionOption option) =>
            new(option.Step.ToString(), Codec.Name(option.Kind), option.Meeting);

        public DecisionOption ToOption() =>
            new(StepId.Parse(Step), Codec.Enum<DecisionOptionKind>(Kind)) { Meeting = Meeting };
    }

    // The person is the one a "someone else's" answer names (schema version 12); the amount and unit, a postpone's; the meeting, an "other meeting"'s (schema version 21). Answers stored before have none.
    internal sealed record StoredAnswer(string Step, string Option, string? Person = null, int? Amount = null, string? Unit = null, string? Meeting = null)
    {
        public static StoredAnswer From(StepAnswer answer) => new(
            answer.Step.ToString(), Codec.Name(answer.Option), answer.Person, answer.Postpone?.Amount, answer.Postpone is { } p ? Codec.Name(p.Unit) : null,
            answer.Meeting);

        public StepAnswer ToAnswer() => new(
            StepId.Parse(Step),
            Codec.Enum<DecisionOptionKind>(Option),
            Person,
            Amount is { } amount ? new Postponement(amount, Codec.Enum<PostponeUnit>(Unit!)) : null,
            Meeting);
    }

    // The new value of "change this step?" (schema version 11): the due time as round-trip text, keeping its offset, or the
    // conditions in the source's order.
    internal sealed record StoredNewValue(string? DueAt, IReadOnlyList<string>? Conditions)
    {
        public NewValue ToNewValue() => new(DueAt is { } due ? Codec.Instant(due) : null, Conditions);
    }

    // One evidence of a mention match (schema version 13): the mention, the quote, the author, the source and when written.
    internal sealed record StoredEvidence(string Mention, string Quote, string Author, string Source, string WrittenAt)
    {
        public MentionEvidence ToEvidence() => new(MentionId.Parse(Mention), Quote, Author, Source, Codec.Instant(WrittenAt));
    }
}

/// <summary>
/// The mention and mention_check tables (schema version 13): a mention is one row per source and comment
/// id, its status and detail the only columns that change; a check is appended once and never changed.
/// </summary>
internal sealed class MentionRepository(Sql sql) : IMentionRepository
{
    private const string Columns = "id, source_key, comment_id, author, written_at, text, context, pull_request, kept_at, status, detail";

    public void Insert(Mention mention) => sql.Execute(
        """
        INSERT INTO mention (owner_id, id, source_key, comment_id, author, written_at, text, context, pull_request, kept_at, status, detail)
        VALUES (@owner, @id, @source, @comment, @author, @written_at, @text, @context, @pull_request, @kept_at, @status, @detail)
        """,
        ("@id", mention.Id.ToString()),
        ("@source", mention.Source.Value),
        ("@comment", mention.CommentId),
        ("@author", mention.Author),
        ("@written_at", Codec.Instant(mention.WrittenAt)),
        ("@text", mention.Text),
        ("@context", mention.Context),
        ("@pull_request", mention.Item is { } item ? Codec.ToJson(StoredResolution.From(item)) : null),
        ("@kept_at", Codec.Instant(mention.KeptAt)),
        ("@status", Codec.Name(mention.Status)),
        ("@detail", mention.Detail));

    public void Update(Mention mention)
    {
        var changed = sql.Execute(
            "UPDATE mention SET status = @status, detail = @detail WHERE owner_id = @owner AND id = @id",
            ("@id", mention.Id.ToString()),
            ("@status", Codec.Name(mention.Status)),
            ("@detail", mention.Detail));
        if (changed != 1)
        {
            throw new InvalidOperationException($"There is no mention {mention.Id} to update.");
        }
    }

    public Mention? Get(MentionId id) =>
        sql.Query($"SELECT {Columns} FROM mention WHERE owner_id = @owner AND id = @id", Read, ("@id", id.ToString())).SingleOrDefault();

    public Mention? Find(SourceKey source, string commentId) => sql.Query(
        $"SELECT {Columns} FROM mention WHERE owner_id = @owner AND source_key = @source AND comment_id = @comment",
        Read,
        ("@source", source.Value),
        ("@comment", commentId)).SingleOrDefault();

    public IReadOnlyList<Mention> List() => sql.Query($"SELECT {Columns} FROM mention WHERE owner_id = @owner ORDER BY rowid", Read);

    public void AddCheck(MentionCheck check) => sql.Execute(
        """
        INSERT INTO mention_check (owner_id, step_id, condition, mention_id, at, matched)
        VALUES (@owner, @step, @condition, @mention, @at, @matched)
        """,
        ("@step", check.Step.ToString()),
        ("@condition", check.Condition),
        ("@mention", check.Mention.ToString()),
        ("@at", Codec.Instant(check.At)),
        ("@matched", check.Matched ? 1 : 0));

    public IReadOnlyList<MentionCheck> Checks() => sql.Query(
        "SELECT step_id, condition, mention_id, at, matched FROM mention_check WHERE owner_id = @owner ORDER BY seq",
        r => new MentionCheck(
            StepId.Parse(r.GetString(0)), r.GetString(1), MentionId.Parse(r.GetString(2)), Codec.Instant(r.GetString(3)), r.GetInt64(4) != 0));

    private static Mention Read(SqliteDataReader r) => new(
        MentionId.Parse(r.GetString(0)),
        new SourceKey(r.GetString(1)),
        r.GetString(2),
        r.GetString(3),
        Codec.Instant(r.GetString(4)),
        r.GetString(5),
        r.GetString(6),
        Codec.NullableString(r, 7) is { } pr ? Codec.FromJson<StoredResolution>(pr).ToReference() : null,
        Codec.Instant(r.GetString(8)),
        Codec.Enum<MentionStatus>(r.GetString(9)),
        Codec.NullableString(r, 10));
}

internal sealed class NoiseLog(EventLog events) : INoiseLog
{
    public void Append(NoiseEvent noiseEvent) => events.AppendNoise(noiseEvent);

    public IReadOnlyList<NoiseEvent> Since(DateTimeOffset since) => events.NoiseSince(since);

    public NoiseEvent? Last(NoiseEventKind kind) => events.LastNoise(kind);

    public IReadOnlySet<string> Subjects(NoiseEventKind kind) => events.NoiseSubjects(kind);
}

/// <summary>The append-only event table and its two streams.</summary>
internal sealed class EventLog(Sql sql)
{
    private const string PlanStream = "plan";
    private const string NoiseStream = "noise";

    public void AppendPlan(PlanEvent e) =>
        Append(PlanStream, e.At, Codec.Name(e.Kind), e.Plan.ToString(), e.Reason is { } r ? Codec.Name(r) : null, e.Note, e.Step?.ToString());

    public void AppendNoise(NoiseEvent e) => Append(NoiseStream, e.At, Codec.Name(e.Kind), e.Subject, null, null, null);

    public IReadOnlyList<PlanEvent> PlanHistory(PlanId plan) => sql.Query(
        "SELECT subject, at, kind, reason, note, step_id FROM event WHERE owner_id = @owner AND stream = 'plan' AND subject = @subject ORDER BY seq",
        ReadPlanEvent,
        ("@subject", plan.ToString()));

    public IReadOnlyList<PlanEvent> PlanSince(DateTimeOffset since) => sql.Query(
        "SELECT subject, at, kind, reason, note, step_id FROM event WHERE owner_id = @owner AND stream = 'plan' AND at_ticks >= @since ORDER BY seq",
        ReadPlanEvent,
        ("@since", since.UtcTicks));

    public IReadOnlyList<NoiseEvent> NoiseSince(DateTimeOffset since) => sql.Query(
        "SELECT at, kind, subject FROM event WHERE owner_id = @owner AND stream = 'noise' AND at_ticks >= @since ORDER BY seq",
        ReadNoiseEvent,
        ("@since", since.UtcTicks));

    public NoiseEvent? LastNoise(NoiseEventKind kind) => sql.Query(
        "SELECT at, kind, subject FROM event WHERE owner_id = @owner AND stream = 'noise' AND kind = @kind ORDER BY seq DESC LIMIT 1",
        ReadNoiseEvent,
        ("@kind", Codec.Name(kind))).SingleOrDefault();

    public IReadOnlySet<string> NoiseSubjects(NoiseEventKind kind) => sql.Query(
            "SELECT DISTINCT subject FROM event WHERE owner_id = @owner AND stream = 'noise' AND kind = @kind",
            r => r.GetString(0),
            ("@kind", Codec.Name(kind)))
        .ToHashSet(StringComparer.Ordinal);

    private static NoiseEvent ReadNoiseEvent(SqliteDataReader r) =>
        new(Codec.Instant(r.GetString(0)), Codec.Enum<NoiseEventKind>(r.GetString(1)), r.GetString(2));

    private static PlanEvent ReadPlanEvent(SqliteDataReader r) => new(
        PlanId.Parse(r.GetString(0)),
        Codec.Instant(r.GetString(1)),
        Codec.Enum<PlanEventKind>(r.GetString(2)),
        Codec.NullableString(r, 3) is { } reason ? Codec.Enum<RejectionReason>(reason) : null,
        Codec.NullableString(r, 4),
        Codec.NullableString(r, 5) is { } step ? StepId.Parse(step) : null);

    private void Append(string stream, DateTimeOffset at, string kind, string subject, string? reason, string? note, string? step) => sql.Execute(
        """
        INSERT INTO event (owner_id, stream, at, at_ticks, kind, subject, reason, note, step_id)
        VALUES (@owner, @stream, @at, @ticks, @kind, @subject, @reason, @note, @step)
        """,
        ("@stream", stream),
        ("@at", Codec.Instant(at)),
        ("@ticks", at.UtcTicks),
        ("@kind", kind),
        ("@subject", subject),
        ("@reason", reason),
        ("@note", note),
        ("@step", step));
}
