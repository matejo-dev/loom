using System.Globalization;

namespace Loom.Core;

/// <summary>
/// The user who owns a piece of data. Fixed once when the application is opened; no command takes it.
/// </summary>
public readonly record struct OwnerId
{
    public OwnerId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }

    public override string ToString() => Value;
}

/// <summary>Identifies a plan, whatever its status (candidate, confirmed, rejected).</summary>
/// <remarks>Ordered by its value, so that a set of them can be listed in one order whatever the order they were read in.</remarks>
public readonly record struct PlanId(Guid Value) : IComparable<PlanId>
{
    public static PlanId New() => new(Guid.NewGuid());

    public static PlanId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public static bool operator <(PlanId left, PlanId right) => left.CompareTo(right) < 0;

    public static bool operator <=(PlanId left, PlanId right) => left.CompareTo(right) <= 0;

    public static bool operator >(PlanId left, PlanId right) => left.CompareTo(right) > 0;

    public static bool operator >=(PlanId left, PlanId right) => left.CompareTo(right) >= 0;

    public int CompareTo(PlanId other) => Value.CompareTo(other.Value);

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>Identifies a step within the whole store, not only within its plan.</summary>
public readonly record struct StepId(Guid Value)
{
    public static StepId New() => new(Guid.NewGuid());

    public static StepId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>Identifies one excerpt: one text handed to the extraction.</summary>
public readonly record struct ExcerptId(Guid Value)
{
    public static ExcerptId New() => new(Guid.NewGuid());

    public static ExcerptId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>Identifies a suggestion.</summary>
public readonly record struct SuggestionId(Guid Value)
{
    public static SuggestionId New() => new(Guid.NewGuid());

    public static SuggestionId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>
/// The stable identifier of a source: <c>pasted:&lt;hash&gt;</c>, <c>cc-session:&lt;id&gt;</c>,
/// <c>ado-pr:&lt;org&gt;/&lt;project&gt;/&lt;repo&gt;/&lt;id&gt;</c>.
/// </summary>
public readonly record struct SourceKey
{
    public SourceKey(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }

    public override string ToString() => Value;
}

/// <summary>Identifies a decision: one question loom puts to the user.</summary>
/// <remarks>Ordered by its value, so that a set of them can be listed in one order whatever the order they were read in.</remarks>
public readonly record struct DecisionId(Guid Value) : IComparable<DecisionId>
{
    public static DecisionId New() => new(Guid.NewGuid());

    public static DecisionId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public static bool operator <(DecisionId left, DecisionId right) => left.CompareTo(right) < 0;

    public static bool operator <=(DecisionId left, DecisionId right) => left.CompareTo(right) <= 0;

    public static bool operator >(DecisionId left, DecisionId right) => left.CompareTo(right) > 0;

    public static bool operator >=(DecisionId left, DecisionId right) => left.CompareTo(right) >= 0;

    public int CompareTo(DecisionId other) => Value.CompareTo(other.Value);

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>
/// Identifies a mention kept by loom: one comment, in a source a feed reads, that names the user in person.
/// </summary>
public readonly record struct MentionId(Guid Value)
{
    public static MentionId New() => new(Guid.NewGuid());

    public static MentionId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>
/// Identifies one answer given on a card of the flyout or the panel, kept with what it changed so that it can be undone
/// until the next digest.
/// </summary>
public readonly record struct AnswerId(Guid Value)
{
    public static AnswerId New() => new(Guid.NewGuid());

    public static AnswerId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>
/// Identifies one image pasted into the capture box with its line: the name of its file in
/// loom's data folder and of its row in the store.
/// </summary>
public readonly record struct ImageId(Guid Value)
{
    public static ImageId New() => new(Guid.NewGuid());

    public static ImageId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>
/// Identifies one person of the user's own list: an alias, a name and an
/// address, which the capture and the meeting match look up.
/// </summary>
public readonly record struct PersonId(Guid Value)
{
    public static PersonId New() => new(Guid.NewGuid());

    public static PersonId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>
/// Identifies one meeting of meeting memory: its subject, times and attendees, its passages and
/// the decisions found in it.
/// </summary>
public readonly record struct MeetingId(Guid Value)
{
    public static MeetingId New() => new(Guid.NewGuid());

    public static MeetingId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

/// <summary>Identifies one decision kept in meeting memory, with its quote.</summary>
public readonly record struct MeetingDecisionId(Guid Value)
{
    public static MeetingDecisionId New() => new(Guid.NewGuid());

    public static MeetingDecisionId Parse(string text) => new(Guid.Parse(text, CultureInfo.InvariantCulture));

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}
