namespace Loom.Host;

/// <summary>
/// The providers the panel offers for <c>Extraction:Provider</c>: those measured by the evaluation,
/// each shown with the model pinned in the shipped <c>appsettings.json</c> and its last measurement. The
/// file mode has no pin and is not measured, so it is not offered; a model is never a free name.
/// </summary>
/// <remarks>
/// The measurements are a table kept here by hand, not read from a file.
/// Each line says the model it was measured on; a pin moved since then is shown as not measured. Update a line
/// when a new evaluation run of that provider is made.
/// </remarks>
internal static class ExtractionChoices
{
    // (provider, label, model the measurement was made on, the measurement).
    private static readonly (string Provider, string Label, string Model, string Measured)[] Measured =
    [
        (ExtractionSettings.Foundry, "Microsoft Foundry", "gpt-6.1-terra",
            "measured by the evaluation through Microsoft Foundry"),
        (ExtractionSettings.Anthropic, "Anthropic API", "claude-sonnet-5-5",
            "measured by the evaluation through the Anthropic API"),
        (ExtractionSettings.ClaudeSubscription, "Claude subscription", "claude-sonnet-5-5",
            "measured by the evaluation through Claude Code"),
        (ExtractionSettings.Cursor, "Cursor", "grok-4.7-high",
            "measured by the evaluation through the Cursor CLI"),
    ];

    /// <summary>
    /// One choice per measured provider whose pin the configuration holds, in the order above, each with its pinned model
    /// and measurement as the detail.
    /// </summary>
    public static IReadOnlyList<SettingChoice> Of(IConfiguration configuration) =>
        [.. Measured
            .Select(m => (m.Provider, m.Label, Pin: Pin(configuration, m.Provider), m.Model, m.Measured))
            .Where(m => m.Pin is not null)
            .Select(m => new SettingChoice(
                m.Provider,
                m.Label,
                $"{m.Pin!.Value.Text} · {(string.Equals(m.Pin.Value.Model, m.Model, StringComparison.Ordinal) ? m.Measured : "not measured on this pin")}"))];

    /// <summary>
    /// Why a model of an operation on the subscription does not apply while <paramref name="configuration"/> picks another
    /// provider, naming that provider and its pin; null on the subscription.
    /// </summary>
    public static string? OffTheSubscription(IConfiguration configuration)
    {
        var provider = configuration["Extraction:Provider"]?.Trim();
        if (string.Equals(provider, ExtractionSettings.ClaudeSubscription, StringComparison.Ordinal))
        {
            return null;
        }

        var label = Measured.FirstOrDefault(m => string.Equals(m.Provider, provider, StringComparison.Ordinal)).Label ?? provider ?? "no provider";
        var pin = provider is null ? null : Pin(configuration, provider);
        return $"Applies on the Claude subscription only: extraction and mention matching run on {label}"
            + (pin is { } shown ? $", {shown.Text}." : ".");
    }

    // The pinned model as configured, and the text that shows it; null without a pin.
    private static (string Model, string Text)? Pin(IConfiguration configuration, string provider)
    {
        string? Value(string name) => configuration[$"Extraction:{provider}:{name}"] is { Length: > 0 } value ? value.Trim() : null;

        return provider switch
        {
            ExtractionSettings.Foundry when Value("Deployment") is { } deployment =>
                (deployment, $"{deployment} ({Value("ModelVersion") ?? "no version"}), reasoning effort {Value("ReasoningEffort") ?? "the model's default"}"),
            ExtractionSettings.Cursor when Value("Model") is { } model =>
                (model, $"{model} ({Value("ModelName") ?? model}), Cursor CLI {Value("Version") ?? "not pinned"}"),
            ExtractionSettings.Anthropic or ExtractionSettings.ClaudeSubscription when Value("Model") is { } model => (model, model),
            _ => null,
        };
    }
}
