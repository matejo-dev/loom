using System.Text.Json;
using Loom.Core.Decisions;
using Loom.Core.Presenting;

namespace Loom.Core.Answering;

/// <summary>
/// The option an answer record names (<see cref="AnswerRecord.Option"/>), written as the tray API and MCP name it: an option
/// in snake case (<c>done</c>, <c>snooze_one_hour</c>, <c>not_a_commitment</c>), <c>ok</c> for a notice, <c>merge</c>.
/// </summary>
internal static class AnswerOptions
{
    public const string Acknowledged = "ok";

    public const string Merged = "merge";

    /// <summary>A decision's answer: each step's option in the order of the decision's steps, separated by a space.</summary>
    public static string Of(Decision answered)
    {
        var options = answered.Steps
            .Select(step => answered.Answer.FirstOrDefault(a => a.Step == step))
            .OfType<StepAnswer>()
            .Select(a => Name(a.Option))
            .ToList();
        return options.Count == 0 ? Acknowledged : string.Join(' ', options);
    }

    public static string Name<T>(T option)
        where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(option.ToString());

    public static CandidateOptionKind Candidate(string option) => Parse<CandidateOptionKind>(option);

    public static DecisionOptionKind Step(string option) => Parse<DecisionOptionKind>(option);

    private static T Parse<T>(string option)
        where T : struct, Enum => Enum.GetValues<T>().Single(v => string.Equals(Name(v), option, StringComparison.Ordinal));
}
