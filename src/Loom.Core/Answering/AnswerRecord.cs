using Loom.Core.Decisions;
using Loom.Core.Plans;

namespace Loom.Core.Answering;

/// <summary>
/// One answer given on a card, kept with what it changed: an answer is taken at once, and
/// "Undo" puts back, by compare-and-set on the state the answer left, the rows it changed as they were before it. Kept
/// forever, as every answer is; undoing it marks it undone, nothing is deleted.
/// </summary>
/// <param name="Id">The answer.</param>
/// <param name="Card">What kind of card was answered.</param>
/// <param name="CardId">
/// The card's id as the tray API names it: the decision's for <see cref="AnswerCardKind.Decision"/>, the plan's for
/// <see cref="AnswerCardKind.Candidate"/>, the plan that stays for <see cref="AnswerCardKind.Merge"/>, the step's for
/// <see cref="AnswerCardKind.Step"/>.
/// </param>
/// <param name="Option">
/// The option taken, as the answer named it: for a decision, each step's option in the order of its steps, separated by a
/// space (a notice's is <c>ok</c>); for a candidate, the option of its card; for a merge, <c>merge</c>; for a step of the list, <c>done</c> or <c>drop</c>.
/// </param>
/// <param name="At">When the answer was taken.</param>
/// <param name="Before">The rows the answer changed, as they were before it; a row it created is not among them.</param>
/// <param name="After">The rows the answer changed or created, as it left them.</param>
/// <param name="UndoneAt">When the answer was undone, or null.</param>
/// <remarks>Equality compares the rows by reference, as <see cref="Decision"/> compares its lists.</remarks>
public sealed record AnswerRecord(
    AnswerId Id,
    AnswerCardKind Card,
    string CardId,
    string Option,
    DateTimeOffset At,
    AnswerRows Before,
    AnswerRows After,
    DateTimeOffset? UndoneAt = null);

/// <summary>The rows of the store an answer changed: plans with their steps, and decisions.</summary>
/// <param name="Plans">The plans, each whole with its steps.</param>
/// <param name="Decisions">The decisions.</param>
public sealed record AnswerRows(IReadOnlyList<Plan> Plans, IReadOnlyList<Decision> Decisions);

/// <summary>The cards an answer is given on.</summary>
public enum AnswerCardKind
{
    /// <summary>A decision of the flyout or the panel, answered with one option per step, or "OK" for a notice.</summary>
    Decision,

    /// <summary>A candidate, or a plan confirmed in shadow mode, answered with one option of its card.</summary>
    Candidate,

    /// <summary>Candidates merged into one.</summary>
    Merge,

    /// <summary>
    /// A step of the panel's "Your list", written down with no reminder, answered done or drop.
    /// </summary>
    Step,
}
