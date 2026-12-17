using System.Globalization;
using System.Text.Json;
using Loom.Core;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// One owner's session on the store: one connection, one transaction at a time; and the image files, in the folder
/// <paramref name="imagesFolder"/> beside the database.
/// </summary>
internal sealed class OwnerStore(SqliteConnection connection, OwnerId owner, string imagesFolder) : IOwnerStore
{
    public IStoreTransaction Begin() => new Transaction(new Sql(connection, connection.BeginTransaction(), owner));

    public IImageFiles ImageFiles { get; } = new ImageFolder(imagesFolder);

    public void Dispose() => connection.Dispose();
}

internal sealed class Transaction : IStoreTransaction
{
    private readonly Sql _sql;

    public Transaction(Sql sql)
    {
        _sql = sql;
        var events = new EventLog(sql);
        Plans = new PlanRepository(sql, events);
        Excerpts = new ExcerptRepository(sql);
        Suggestions = new SuggestionRepository(sql);
        Noise = new NoiseLog(events);
        Sources = new SourceRecordRepository(sql);
        ProposedSteps = new ProposedStepRepository(sql);
        Analyses = new AnalysisRepository(sql);
        ProviderCalls = new ProviderCallRepository(sql);
        Decisions = new DecisionRepository(sql);
        Mentions = new MentionRepository(sql);
        Calendar = new CalendarRepository(sql);
        Answers = new AnswerRepository(sql);
        Images = new StepImageRepository(sql);
        People = new PersonRepository(sql);
        Meetings = new MeetingRepository(sql);
        TranscriptWatches = new TranscriptWatchRepository(sql);
        TeamKeys = new TeamKeysRepository(sql);
    }

    public IPlanRepository Plans { get; }

    public IExcerptRepository Excerpts { get; }

    public ISuggestionRepository Suggestions { get; }

    public INoiseLog Noise { get; }

    public ISourceRecordRepository Sources { get; }

    public IProposedStepRepository ProposedSteps { get; }

    public IAnalysisRepository Analyses { get; }

    public IProviderCallRepository ProviderCalls { get; }

    public IDecisionRepository Decisions { get; }

    public IMentionRepository Mentions { get; }

    public ICalendarRepository Calendar { get; }

    public IAnswerRepository Answers { get; }

    public IStepImageRepository Images { get; }

    public IPersonRepository People { get; }

    public IMeetingRepository Meetings { get; }

    public ITranscriptWatchRepository TranscriptWatches { get; }

    public ITeamKeysRepository TeamKeys { get; }

    public void Commit() => _sql.Transaction.Commit();

    // Disposing an uncommitted transaction rolls it back.
    public void Dispose() => _sql.Transaction.Dispose();
}

/// <summary>
/// Every command of a session goes through here: the owner is bound as <c>@owner</c>, and SQL
/// that does not mention it is refused. A guard, not a proof; the isolation property is the backstop.
/// </summary>
internal sealed class Sql(SqliteConnection connection, SqliteTransaction transaction, OwnerId owner)
{
    public SqliteTransaction Transaction { get; } = transaction;

    public SqliteCommand Command(string text, params (string Name, object? Value)[] parameters)
    {
        if (!text.Contains("@owner", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"SQL that does not filter on the owner: {text}");
        }

        var command = connection.CreateCommand();
        command.Transaction = Transaction;
        command.CommandText = text;
        command.Parameters.AddWithValue("@owner", owner.Value);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    public int Execute(string text, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(text, parameters);
        return command.ExecuteNonQuery();
    }

    public List<T> Query<T>(string text, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(text, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }
}

/// <summary>How values are written to and read from columns.</summary>
internal static class Codec
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static string Instant(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    public static string? Instant(DateTimeOffset? value) => value is { } v ? Instant(v) : null;

    public static DateTimeOffset Instant(string text) =>
        DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None);

    public static string Name<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    public static T Enum<T>(string text)
        where T : struct, Enum => EnumNames<T>.ByName.TryGetValue(text, out var value)
            ? value
            : throw new InvalidOperationException($"Unknown {typeof(T).Name} '{text}' in the database.");

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Json);

    public static T FromJson<T>(string text) =>
        JsonSerializer.Deserialize<T>(text, Json) ?? throw new InvalidOperationException("Null JSON in the database.");

    public static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static class EnumNames<T>
        where T : struct, Enum
    {
        public static readonly Dictionary<string, T> ByName =
            System.Enum.GetValues<T>().ToDictionary(Name, StringComparer.Ordinal);
    }
}

/// <summary>
/// A step's references in the <c>step.refs</c> column (schema version 7): a JSON array of objects, each the text and,
/// when resolved, the PR or work item: its tracker id, its kind written by name, the tracker's locator, its display form
/// and its title.
/// </summary>
internal static class StepReferences
{
    public static string ToJson(IReadOnlyList<Loom.Core.Plans.StepReference> references) =>
        Codec.ToJson(references.Select(r => new Stored(r.Text, r.Resolved is { } x ? StoredResolution.From(x) : null)));

    public static List<Loom.Core.Plans.StepReference> FromJson(string json) =>
        [.. Codec.FromJson<List<Stored>>(json).Select(s => new Loom.Core.Plans.StepReference(s.Text, s.Resolved?.ToReference()))];

    internal sealed record Stored(string Text, StoredResolution? Resolved);
}

/// <summary>
/// A trigger as stored (schema version 10): its kind, the step it waits on, its time, its text, when it latched and the
/// text of the condition it was bound from; for a watched PR or work item, what it waits on, the state picked and its
/// type's states, the tracker's watermark and the reason it is blocked; for a condition bound to mentions, its mark (schema
/// version 13). The columns of a <c>step_trigger</c> row, and the JSON object of a decision's trigger, where a version 9
/// object has none of the fields of version 10 and an object stored before version 13 has no mark; for a meeting, the
/// event (schema version 21), which an object stored before lacks.
/// </summary>
internal sealed record StoredTrigger(
    string Kind,
    string? Step,
    string? At,
    string? Text,
    string? LatchedAt,
    string? Condition,
    StoredResolution? Reference = null,
    string? State = null,
    IReadOnlyList<string>? States = null,
    string? Watermark = null,
    string? Blocked = null,
    bool Mentions = false,
    StoredMeeting? Meeting = null)
{
    public static StoredTrigger From(Loom.Core.Plans.Trigger trigger)
    {
        var (kind, step, at, text) = trigger switch
        {
            Loom.Core.Plans.AfterStepTrigger a => ("after_step", a.Step.ToString(), null, null),
            Loom.Core.Plans.TimeTrigger time => ("time", null, Codec.Instant(time.At), null),
            Loom.Core.Plans.UserAssertedTrigger u => ("user_asserted", (string?)null, (string?)null, u.Text),
            Loom.Core.Plans.PullRequestTrigger => ("pr_completed", null, null, null),
            Loom.Core.Plans.WorkItemStateTrigger => ("work_item_state", null, null, null),
            Loom.Core.Plans.MeetingTrigger => ("meeting", null, null, null),
            var other => throw new InvalidOperationException($"No column mapping for trigger {other.GetType().Name}."),
        };
        var stored = new StoredTrigger(kind, step, at, text, Codec.Instant(trigger.LatchedAt), trigger.Condition);
        return trigger switch
        {
            Loom.Core.Plans.WorkItemStateTrigger item => stored with
            {
                Reference = StoredResolution.From(item.Reference),
                State = item.State,
                States = [.. item.States],
                Watermark = item.Watermark?.Value,
                Blocked = item.Blocked,
            },
            Loom.Core.Plans.WatchedTrigger watched => stored with
            {
                Reference = StoredResolution.From(watched.Reference),
                Watermark = watched.Watermark?.Value,
                Blocked = watched.Blocked,
            },
            Loom.Core.Plans.UserAssertedTrigger { Mentions: true } => stored with { Mentions = true },
            Loom.Core.Plans.MeetingTrigger meeting => stored with
            {
                Meeting = new StoredMeeting(meeting.EventId, meeting.Subject, Codec.Instant(meeting.Start), Codec.Instant(meeting.End), meeting.With),
            },
            _ => stored,
        };
    }

    public Loom.Core.Plans.Trigger ToTrigger()
    {
        Loom.Core.Plans.Trigger trigger = Kind switch
        {
            "after_step" => new Loom.Core.Plans.AfterStepTrigger(StepId.Parse(Step!)),
            "time" => new Loom.Core.Plans.TimeTrigger(Codec.Instant(At!)),
            "user_asserted" => new Loom.Core.Plans.UserAssertedTrigger(Text!) { Mentions = Mentions },
            "pr_completed" => Watched(new Loom.Core.Plans.PullRequestTrigger(Reference!.ToReference())),
            "work_item_state" => Watched(new Loom.Core.Plans.WorkItemStateTrigger(Reference!.ToReference(), State!, [.. States ?? []])),
            "meeting" => new Loom.Core.Plans.MeetingTrigger(
                Meeting!.Id, Meeting.Subject, Codec.Instant(Meeting.Start), Codec.Instant(Meeting.End), Meeting.With),
            _ => throw new InvalidOperationException($"Unknown trigger kind '{Kind}' in the database."),
        };
        return trigger with { LatchedAt = LatchedAt is { } latched ? Codec.Instant(latched) : null, Condition = Condition };
    }

    private Loom.Core.Plans.WatchedTrigger Watched(Loom.Core.Plans.WatchedTrigger trigger) =>
        trigger with { Watermark = Watermark is { } at ? new Loom.Core.Intake.Watermark(at) : null, Blocked = Blocked };
}

/// <summary>
/// A PR or work item a tracker resolved, as stored in a step's references and in a watched trigger: its tracker id, its
/// kind written by name, the tracker's locator, its display form and its title.
/// </summary>
internal sealed record StoredResolution(string Tracker, string Kind, string Locator, string Display, string Title)
{
    public static StoredResolution From(Loom.Core.Plans.ResolvedReference x) => new(x.Tracker, Codec.Name(x.Kind), x.Locator, x.Display, x.Title);

    public Loom.Core.Plans.ResolvedReference ToReference() =>
        new(Tracker, Codec.Enum<Loom.Core.Plans.ReferenceKind>(Kind), Locator, Display, Title);
}

/// <summary>
/// A meeting as stored (schema version 21): the calendar's id of the event, its subject, its start
/// and end as round-trip text, and the attendee the line named. A meeting trigger's <c>step_trigger.meeting</c> column, the
/// same field of a decision's trigger JSON, and each item of a decision's <c>meetings</c>.
/// </summary>
internal sealed record StoredMeeting(string Id, string Subject, string Start, string End, Loom.Core.Calendar.CalendarPerson With)
{
    public static StoredMeeting From(Loom.Core.Calendar.MeetingChoice meeting) =>
        new(meeting.Id, meeting.Subject, Codec.Instant(meeting.Start), Codec.Instant(meeting.End), meeting.With);

    public Loom.Core.Calendar.MeetingChoice ToChoice() => new(Id, Subject, Codec.Instant(Start), Codec.Instant(End), With);
}
