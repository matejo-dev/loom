using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Plans;

namespace Loom.Core.Decisions;

/// <summary>
/// "Is it "&lt;subject&gt;", &lt;day&gt; &lt;start&gt;–&lt;end&gt;?": the question the read for a person opens about the step whose line waits on a meeting with that
/// person, and what its answers make of the step's condition.
/// </summary>
internal static class MeetingQuestion
{
    /// <summary>
    /// The question about <paramref name="condition"/> of <paramref name="step"/>, with the meetings found, best guess first:
    /// deferred, so that it is asked in the digest, beside the "Did it happen?" of the same condition. Its options are
    /// <see cref="DecisionOptionKind.Yes"/> (the first), one <see cref="DecisionOptionKind.OtherMeeting"/> for each of the
    /// others, naming it, and <see cref="DecisionOptionKind.No"/>.
    /// </summary>
    public static Decision Ask(PlanId plan, StepId step, UserAssertedTrigger condition, IReadOnlyList<MeetingChoice> found, DateTimeOffset now) =>
        new(
            DecisionId.New(),
            DecisionKind.MeetingFound,
            plan,
            [step],
            condition,
            [
                new DecisionOption(step, DecisionOptionKind.Yes),
                .. found.Skip(1).Select(m => new DecisionOption(step, DecisionOptionKind.OtherMeeting) { Meeting = m.Id }),
                new DecisionOption(step, DecisionOptionKind.No),
            ],
            DecisionDisposition.Deferred,
            now,
            null,
            now,
            null,
            [],
            Meetings: found);

    /// <summary>
    /// The step after <paramref name="answer"/> to <paramref name="question"/>: on yes, its condition waits on the end of the
    /// first meeting; on another meeting, on the end of that one; on no, the step as it was.
    /// </summary>
    public static Step Answered(Step step, Decision question, StepAnswer answer)
    {
        var meeting = answer.Option switch
        {
            DecisionOptionKind.Yes => question.Meetings![0],
            DecisionOptionKind.OtherMeeting => question.Meetings!.Single(m => string.Equals(m.Id, answer.Meeting, StringComparison.Ordinal)),
            _ => null,
        };
        if (meeting is null)
        {
            return step;
        }

        var condition = (UserAssertedTrigger)question.Trigger!;
        var bound = new MeetingTrigger(meeting.Id, meeting.Subject, meeting.Start, meeting.End, meeting.With) { Condition = condition.Text };
        return step with { Triggers = [.. step.Triggers.Select(t => Equals(t, condition) ? bound : t)] };
    }

    /// <summary>The question's title: the first meeting found, its subject, day and times.</summary>
    public static string Title(Decision question, LoomSettings settings) =>
        $"Is it {Named(question.Meetings![0], settings)}?";

    /// <summary>
    /// What an option's button reads: "Yes", the meeting another option names, "No, keep the condition".
    /// </summary>
    public static string Label(Decision question, DecisionOptionKind option, string? meeting, LoomSettings settings) => option switch
    {
        DecisionOptionKind.Yes => "Yes",
        DecisionOptionKind.OtherMeeting when question.Meetings?.FirstOrDefault(m => string.Equals(m.Id, meeting, StringComparison.Ordinal)) is { } other =>
            Named(other, settings),
        DecisionOptionKind.OtherMeeting => "Another meeting",
        _ => "No, keep the condition",
    };

    // A meeting in words, as the card names it: "Roadmap", Fri 6 Nov, 11:00–12:00.
    private static string Named(MeetingChoice meeting, LoomSettings settings) =>
        $"\"{meeting.Subject}\", {Meetings.When(meeting.Start, meeting.End, settings)}";
}
