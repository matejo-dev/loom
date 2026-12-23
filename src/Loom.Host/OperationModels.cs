namespace Loom.Host;

/// <summary>
/// The model of each semantic operation on the Claude subscription: the
/// models measured for that operation, each with its last measurement, as <see cref="ExtractionChoices"/> keeps the
/// providers'. A model is never a free name: a value that is not one of its operation's models stops the daemon at start, and
/// the panel offers no other.
/// </summary>
/// <remarks>
/// A table kept by hand, as <see cref="ExtractionChoices"/> is. Extraction offers Sonnet alone until Haiku is measured on
/// the subscription. The mentions' default, Haiku, is pinned in the shipped <c>appsettings.json</c> with every other pin; a
/// configuration without it runs the mentions on the subscription's pin. Recall's default, Sonnet, is pinned there
/// likewise, and so is the rewrite of a question's, Haiku.
/// </remarks>
internal static class OperationModels
{
    public const string ExtractKey = "Operations:Extract:Model";
    public const string MatchMentionsKey = "Operations:MatchMentions:Model";
    public const string AnswerRecallKey = "Operations:AnswerRecall:Model";
    public const string RewriteQuestionKey = "Operations:RewriteQuestion:Model";
    public const string ReadCalendarKey = "Operations:ReadCalendar:Model";
    public const string ReadFirefliesKey = "Operations:ReadFireflies:Model";
    public const string ReadLinearKey = "Operations:ReadLinear:Model";
    public const string ReadSlackKey = "Operations:ReadSlack:Model";

    private const string Sonnet = "claude-sonnet-5-5";
    private const string Haiku = "claude-haiku-5-5";

    /// <summary>The extraction's models on the subscription; its default is the subscription's pin, <c>Extraction:ClaudeSubscription:Model</c>.</summary>
    public static readonly IReadOnlyList<SettingChoice> Extract =
    [
        new(Sonnet, "Claude Sonnet 5.5", "measured by the evaluation through Claude Code"),
    ];

    /// <summary>The mention matching's models on the subscription, the default first.</summary>
    public static readonly IReadOnlyList<SettingChoice> MatchMentions =
    [
        new(Haiku, "Claude Haiku 5.5", "measured on the mention cases with Haiku"),
        new(Sonnet, "Claude Sonnet 5.5", "measured on the mention cases with Sonnet"),
    ];

    /// <summary>
    /// Recall's models on the subscription, the default first: both offered; the default moves to
    /// Haiku only if it scores the same, and it did not.
    /// </summary>
    public static readonly IReadOnlyList<SettingChoice> AnswerRecall =
    [
        new(Sonnet, "Claude Sonnet 5.5", "measured by the evaluation, the better score"),
        new(Haiku, "Claude Haiku 5.5", "measured by the evaluation, below Sonnet"),
    ];

    /// <summary>
    /// The models of the rewrite of a question for recall on the subscription, the default first:
    /// both offered; they score the same, and Haiku costs less.
    /// </summary>
    public static readonly IReadOnlyList<SettingChoice> RewriteQuestion =
    [
        new(Haiku, "Claude Haiku 5.5", "measured by the evaluation"),
        new(Sonnet, "Claude Sonnet 5.5", "measured by the evaluation, same score as Haiku"),
    ];

    /// <summary>The calendar read's models: Haiku alone until another is tested.</summary>
    public static readonly IReadOnlyList<SettingChoice> ReadCalendar =
    [
        new(Haiku, "Claude Haiku 5.5", "tested for this read"),
    ];

    /// <summary>
    /// The Fireflies read's models: the calendar read's, Haiku, for a read with two tools whose
    /// result code checks; tested through the runner.
    /// </summary>
    public static readonly IReadOnlyList<SettingChoice> ReadFireflies =
    [
        new(Haiku, "Claude Haiku 5.5", "the calendar read's model, tested for the Fireflies read"),
    ];

    /// <summary>
    /// The Linear connector read's models: the calendar read's, Haiku, for a read whose result
    /// code checks; tested through the runner.
    /// </summary>
    public static readonly IReadOnlyList<SettingChoice> ReadLinear =
    [
        new(Haiku, "Claude Haiku 5.5", "the calendar read's model, tested for the Linear read"),
    ];

    /// <summary>
    /// The Slack connector read's models: the calendar read's, Haiku, for a read whose result code checks; tested through
    /// the runner.
    /// </summary>
    public static readonly IReadOnlyList<SettingChoice> ReadSlack =
    [
        new(Haiku, "Claude Haiku 5.5", "the calendar read's model, tested for the Slack read"),
    ];

    /// <summary>
    /// The model <paramref name="key"/> names, trimmed, which must be one of <paramref name="measured"/>; or
    /// <paramref name="fallback"/>, taken as it is, when no layer sets the key (the extraction's falls back on its provider's
    /// pin, which the evaluation measures).
    /// </summary>
    /// <exception cref="DaemonConfigurationException">
    /// The model named is not one of <paramref name="measured"/>, or none is named and there is no fallback.
    /// </exception>
    public static string Read(IConfiguration configuration, string key, IReadOnlyList<SettingChoice> measured, string? fallback)
    {
        if (configuration[key] is not { } text || string.IsNullOrWhiteSpace(text))
        {
            return fallback ?? throw new DaemonConfigurationException(
                $"{key} is empty. It is pinned in the appsettings.json shipped with loom; restore the shipped file.");
        }

        var value = text.Trim();
        return measured.Any(m => string.Equals(m.Value, value, StringComparison.Ordinal))
            ? value
            : throw new DaemonConfigurationException(
                $"{key} \"{value}\" is not a model measured for this operation. The measured models are: "
                + $"{string.Join(", ", measured.Select(m => m.Value))}.");
    }
}
