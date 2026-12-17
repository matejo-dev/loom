using System.Text;
using System.Text.Json;

namespace Loom.Eval;

/// <summary>
/// What the product is pinned to for one provider, read from the daemon's shipped <c>appsettings.json</c>,
/// which the build copies next to this tool. One file holds the pins, so the evaluation cannot measure one model while
/// the product calls another.
/// </summary>
/// <param name="Target">What is called: the Foundry deployment, or the model id.</param>
/// <param name="Model">The model every answer must come from: the Foundry model version, Cursor's display name, or the model id.</param>
/// <param name="ReasoningEffort">Foundry's pinned reasoning effort, or null when the product sends none.</param>
internal sealed record ProductPin(string Target, string Model, string? ReasoningEffort = null)
{
    public const string FileName = "product-appsettings.json";

    public static ProductPin Read(EvalProvider provider)
    {
        var file = Path.Combine(AppContext.BaseDirectory, FileName);
        using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
        var section = doc.RootElement.GetProperty("Extraction").GetProperty(provider.ToString());
        if (provider == EvalProvider.Foundry)
        {
            var effort = section.TryGetProperty(nameof(ReasoningEffort), out var e) && e.GetString() is { Length: > 0 } text ? text : null;
            return new ProductPin(Value(section, provider, "Deployment"), Value(section, provider, "ModelVersion"), effort);
        }

        if (provider == EvalProvider.Cursor)
        {
            return new ProductPin(Value(section, provider, "Model"), Value(section, provider, "ModelName"));
        }

        var model = Value(section, provider, "Model");
        return new ProductPin(model, model);
    }

    /// <summary>
    /// What recall runs on in the product: on the Claude subscription its own model,
    /// <c>Operations:AnswerRecall:Model</c> (the subscription's pin when the shipped file has none, as the daemon reads it);
    /// on every other provider that provider's pin, as the extraction.
    /// </summary>
    public static ProductPin ForRecall(EvalProvider provider) => ForOperation(provider, "AnswerRecall");

    /// <summary>
    /// What the rewrite of a question runs on in the product: on the Claude subscription its own
    /// model, <c>Operations:RewriteQuestion:Model</c> (the subscription's pin when the shipped file has none, as the daemon reads
    /// it); on every other provider that provider's pin, as the extraction.
    /// </summary>
    public static ProductPin ForRewrite(EvalProvider provider) => ForOperation(provider, "RewriteQuestion");

    /// <summary>The Cursor CLI version the product is pinned to; the evaluation runs that version.</summary>
    public static string CursorVersion()
    {
        var file = Path.Combine(AppContext.BaseDirectory, FileName);
        using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
        return Value(doc.RootElement.GetProperty("Extraction").GetProperty("Cursor"), EvalProvider.Cursor, "Version");
    }

    // An operation with a model of its own on the subscription, Operations:<operation>:Model, as the daemon reads it.
    private static ProductPin ForOperation(EvalProvider provider, string operation)
    {
        if (provider != EvalProvider.ClaudeSubscription)
        {
            return Read(provider);
        }

        var file = Path.Combine(AppContext.BaseDirectory, FileName);
        using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
        var model = doc.RootElement.TryGetProperty("Operations", out var operations)
            && operations.TryGetProperty(operation, out var section)
            && section.TryGetProperty(nameof(Model), out var value)
            && value.GetString() is { Length: > 0 } text
                ? text
                : Read(provider).Model;
        return new ProductPin(model, model);
    }

    private static string Value(JsonElement section, EvalProvider provider, string key) =>
        section.TryGetProperty(key, out var value) && value.GetString() is { Length: > 0 } text
            ? text
            : throw new InvalidOperationException($"Extraction:{provider}:{key} is missing from the product's appsettings.json.");
}

/// <summary>The providers the evaluation can measure: every provider with a pin.</summary>
internal enum EvalProvider
{
    Foundry,
    Anthropic,
    ClaudeSubscription,
    Cursor,
}
