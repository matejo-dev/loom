using Loom.Core.Extraction;

namespace Loom.Core.Intake;

/// <summary>
/// One ok answer of the extraction for one excerpt, kept as evidence beside the excerpt's text:
/// what a commitment the user expected and never saw is diagnosed from afterwards, since nothing else shows what the
/// extraction missed. Written in the transaction that records what loom made of the answer, and never changed.
/// </summary>
/// <param name="Excerpt">The excerpt the answer is about.</param>
/// <param name="At">When loom recorded the answer.</param>
/// <param name="PromptVersion">The version of the prompt and schema that produced it.</param>
/// <param name="Model">The model the service reported having used, or null when it reported none.</param>
/// <param name="Result">The answer exactly as the extraction returned it, an answer with nothing in it included.</param>
/// <param name="Dropped">The steps of the answer that same-source deduplication did not propose, in their order.</param>
public sealed record Analysis(
    ExcerptId Excerpt,
    DateTimeOffset At,
    string PromptVersion,
    string? Model,
    ExtractionResult Result,
    IReadOnlyList<DroppedStep> Dropped);

/// <summary>A step of an answer that was not proposed because it equals one already proposed from the same source.</summary>
/// <param name="Step">The step as the extraction gave it.</param>
/// <param name="Plan">The plan the earlier step was proposed in.</param>
/// <param name="Repeats">The earlier proposed step it equals.</param>
public sealed record DroppedStep(ExtractedStep Step, PlanId Plan, StepId Repeats);
