using Loom.Core.Extraction;

namespace Loom.Testing;

/// <summary>Builders for extraction results, so that a test states only what it is about.</summary>
public static class Extracted
{
    public static ExtractionResult Plan(params ExtractedStep[] steps) => new(steps, [], []);

    public static ExtractionResult Nothing() => new([], [], []);

    public static ExtractionResult With(
        IReadOnlyList<ExtractedStep>? steps = null,
        IReadOnlyList<string>? suggestions = null,
        IReadOnlyList<CommitmentByOther>? commitmentsByOthers = null) =>
        new(
            steps ?? [],
            (suggestions ?? []).Select(s => new ExtractedSuggestion(s)).ToList(),
            commitmentsByOthers ?? []);

    public static ExtractedStep Manual(string description, ExtractedAction action = ExtractedAction.Remind, params string[] references) =>
        new(action, ExtractedTrigger.Manual, [], references, null, description);

    public static ExtractedStep AfterPrevious(string description, ExtractedAction action = ExtractedAction.Remind) =>
        new(action, ExtractedTrigger.AfterPreviousStep, [], [], null, description);

    public static ExtractedStep OnDate(string description, DateOnly date, ExtractedAction action = ExtractedAction.Remind) =>
        new(action, ExtractedTrigger.Time, [], [], date, description);

    public static ExtractedStep OnConditions(string description, params string[] conditions) =>
        new(ExtractedAction.Remind, ExtractedTrigger.Condition, conditions, [], null, description);

    public static ExtractedStep When(ExtractedTrigger trigger, string description, params string[] references) =>
        new(ExtractedAction.CreateWorkItem, trigger, [], references, null, description);
}
