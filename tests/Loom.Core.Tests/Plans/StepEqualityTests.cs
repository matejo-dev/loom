using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Plans;

/// <summary>
/// A step is a value: two reads of the same stored step are equal although their lists are different instances,
/// and a step that differs in anything is a different step.
/// </summary>
public sealed class StepEqualityTests
{
    private static readonly StepId Other = StepId.New();

    private static readonly DateTimeOffset At = new(2026, 11, 5, 9, 0, 0, TimeSpan.FromHours(1));

    private static Step AStep() => new(
        StepId.Parse("6f1c2c43-6f0e-4d7e-9d34-9c1a0f2f7b11"),
        StepAction.Remind,
        "Write the ADR",
        new List<StepReference> { new("PR 1234") },
        new List<Trigger> { new AfterStepTrigger(Other), new UserAssertedTrigger("Anna is back") },
        StepState.Pending);

    [Fact]
    public void Two_copies_with_their_own_lists_are_equal()
    {
        Assert.Equal(AStep(), AStep());
        Assert.Equal(AStep().GetHashCode(), AStep().GetHashCode());
    }

    public static TheoryData<Step> Changed() =>
    [
        AStep() with { Id = StepId.New() },
        AStep() with { Action = StepAction.CreateWorkItem },
        AStep() with { Description = "Write the retention ADR" },
        AStep() with { References = [new StepReference("PR 1235")] },
        AStep() with { References = [Resolved.Pr(1234, "Split the export")] },
        AStep() with { Triggers = [new AfterStepTrigger(Other)] },
        AStep() with { State = StepState.Done },
        AStep() with { Triggers = [new AfterStepTrigger(Other) { LatchedAt = At }, new UserAssertedTrigger("Anna is back")] },
        AStep() with { Triggers = [new AfterStepTrigger(Other) { Condition = "Anna is back" }, new UserAssertedTrigger("Anna is back")] },
        AStep() with { Recurrence = TimeSpan.FromHours(4) },
        AStep() with { NextPromptAt = At },
        AStep() with { Late = At },
    ];

    [Theory]
    [MemberData(nameof(Changed))]
    public void A_step_that_differs_in_one_field_is_not_equal(Step changed)
    {
        Assert.NotEqual(AStep(), changed);
    }
}
