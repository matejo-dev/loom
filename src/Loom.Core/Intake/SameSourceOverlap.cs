using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Storage;

namespace Loom.Core.Intake;

/// <summary>
/// Same-source deduplication: a source read
/// again as it grows does not propose again a step loom already proposed from it, whether that step's plan is still a
/// candidate, was confirmed or was rejected; a step that differs from one only in its description is proposed marked as
/// a possible duplicate of it. There is no deduplication across sources here: that is the overlap check, on
/// resolved references.
/// </summary>
internal static class SameSourceOverlap
{
    // What a description may end with that does not change it: sentence punctuation, and the spaces around it.
    private static readonly char[] TrailingPunctuation = [' ', '.', ',', ';', ':', '!', '?', '\u2026'];

    /// <summary>
    /// The extracted steps that go into the new candidate, in their order, each with its mark if any, and the steps that
    /// do not because each equals one proposed before.
    /// </summary>
    /// <param name="extracted">The steps the extraction found in the new excerpt.</param>
    /// <param name="proposedBefore">Every step proposed earlier from the same source, oldest first.</param>
    public static Overlap NewSteps(IReadOnlyList<RemainingStep> extracted, IReadOnlyList<ProposedStep> proposedBefore)
    {
        var kept = new NewStep?[extracted.Count];
        var dropped = new DroppedStep?[extracted.Count];
        for (var i = extracted.Count - 1; i >= 0; i--)
        {
            var step = extracted[i].Extracted;
            var alike = proposedBefore.Where(before => AlikeButForDescription(step, before)).ToList();
            var equal = alike.Find(before => Description(step.Description) == Description(before.Description));

            // NOTE: a step that the next kept step waits on (after_previous_step) is kept even when it was proposed
            // before. Dropped, it would take the dependent step's wait with it: the wait would move to the step before
            // it, or vanish and leave the dependent step due at confirmation. Kept that way,
            // it is marked as a possible duplicate of the step it repeats, so that the user still sees it was proposed
            // before.
            // A next step that waits on a step of a confirmed plan does not wait on this one.
            var waitedOn = i + 1 < extracted.Count && kept[i + 1] is not null
                && extracted[i + 1] is { Extracted.Trigger: ExtractedTrigger.AfterPreviousStep, WaitsOn: null };
            if (equal is not null && !waitedOn)
            {
                dropped[i] = new DroppedStep(step, equal.Plan, equal.Step);
                continue;
            }

            // The earliest step it may repeat, so that a step repeated many times always points at the first proposal.
            var earlier = equal ?? (alike.Count > 0 ? alike[0] : null);
            kept[i] = new NewStep(
                step, earlier is null ? null : new PossibleDuplicate(earlier.Plan, earlier.Step, earlier.Description), extracted[i].WaitsOn);
        }

        return new Overlap([.. kept.OfType<NewStep>()], [.. dropped.OfType<DroppedStep>()]);
    }

    /// <summary>
    /// A text as it is compared: outer whitespace trimmed, inner runs of whitespace made one space, upper case. Nothing
    /// else: "#1301" and "PR 1301" stay different, because loom does not guess they name the same PR.
    /// </summary>
    public static string Normalise(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    // A description as it is compared: normalised, and without the punctuation it ends with, so that "Write the ADR." and
    // "write the ADR" are one step.
    private static string Description(string text) => Normalise(text).TrimEnd(TrailingPunctuation);

    // Same action, trigger kind, due date and references, the references in any order, steps with no reference included.
    // NOTE: a step alike on these is dropped silently only when its description
    // is equal too (Description above); otherwise it is kept and marked as a possible duplicate of the earlier one. Two
    // different work items after the same PR must not collapse into one, and a silent loss is worse than one more click.
    // Steps with no reference match too: with the description compared, two different steps with no reference are not
    // dropped, only marked; two such steps that are not related at all (two manual write_document steps, say) are marked
    // as well, at the cost of one click.
    private static bool AlikeButForDescription(ExtractedStep step, ProposedStep before) =>
        step.Action == before.Action
        && step.Trigger == before.Trigger
        && step.DueDate == before.DueDate
        && Sorted(step.References).SequenceEqual(Sorted(before.References), StringComparer.Ordinal);

    private static IEnumerable<string> Sorted(IReadOnlyList<string> references) =>
        references.Select(Normalise).Order(StringComparer.Ordinal);
}

/// <summary>An extracted step that goes into the new candidate.</summary>
/// <param name="Extracted">The step as the extraction gave it.</param>
/// <param name="PossibleDuplicateOf">The earlier step of the same source it may repeat, or null.</param>
/// <param name="WaitsOn">The step of a confirmed plan it waits on instead of the step before it, or null.</param>
internal sealed record NewStep(ExtractedStep Extracted, PossibleDuplicate? PossibleDuplicateOf, Step? WaitsOn);

/// <summary>What same-source deduplication made of an answer's steps.</summary>
/// <param name="Kept">The steps that go into the new candidate, in their order.</param>
/// <param name="Dropped">The steps not proposed, each with the earlier proposed step it equals, in their order.</param>
internal sealed record Overlap(IReadOnlyList<NewStep> Kept, IReadOnlyList<DroppedStep> Dropped);
