using System.Text;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Core.Mentions;
using Loom.Llm;
using Loom.Llm.AnthropicApi;
using Loom.Llm.ClaudeCode;
using Loom.Llm.Cursor;
using Loom.Llm.FileMode;
using Loom.Llm.Foundry;
using Loom.Llm.Operations.AnswerRecall;
using Loom.Llm.Operations.Extract;
using Loom.Llm.Operations.MatchMentions;
using Loom.Llm.Operations.RewriteQuestion;
using Loom.Sources.ClaudeCode;

namespace Loom.Host;

/// <summary>
/// The extraction provider the daemon uses, read from the <c>Extraction</c> section of the
/// configuration, from the providers' keys in <c>secrets.json</c> and, for the subscription mode, from
/// <c>ClaudeCode:Cli</c>.
/// </summary>
/// <remarks>
/// <c>Extraction:Provider</c> picks the provider; its values sit under <c>Extraction:&lt;provider&gt;</c>, and only the
/// chosen provider's values are read. The pins (deployment, model version, model) ship in <c>appsettings.json</c>,
/// because they are what the evaluation measured; the endpoint, the folder and the keys
/// are the user's. A value that is missing because the user has not configured it yet lets the daemon start and leaves
/// every text pending (Configuration and secrets); a value that is present but unusable stops the daemon
/// with a message.
/// </remarks>
public abstract record ExtractionSettings
{
    internal const string Foundry = "Foundry";
    internal const string Anthropic = "Anthropic";
    internal const string ClaudeSubscription = "ClaudeSubscription";
    internal const string File = "File";
    internal const string Cursor = "Cursor";

    /// <exception cref="DaemonConfigurationException">A value is present but loom cannot use it, or a pin is missing.</exception>
    public static ExtractionSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var provider = Required(configuration, "Extraction:Provider");

        // A model written by hand for an operation must be one measured for it, whatever the provider.
        _ = OperationModels.Read(configuration, OperationModels.ExtractKey, OperationModels.Extract, fallback: string.Empty);
        _ = OperationModels.Read(configuration, OperationModels.MatchMentionsKey, OperationModels.MatchMentions, fallback: string.Empty);
        _ = OperationModels.Read(configuration, OperationModels.AnswerRecallKey, OperationModels.AnswerRecall, fallback: string.Empty);
        _ = OperationModels.Read(configuration, OperationModels.RewriteQuestionKey, OperationModels.RewriteQuestion, fallback: string.Empty);
        return provider switch
        {
            Foundry => ReadFoundry(configuration),
            Anthropic => ReadAnthropic(configuration),
            ClaudeSubscription => ReadSubscription(configuration),
            File => ReadFile(configuration),
            Cursor => ReadCursor(configuration),
            _ => throw new DaemonConfigurationException(
                $"Extraction:Provider \"{provider}\" is not a provider loom knows. "
                + $"The known providers are: {Foundry}, {Anthropic}, {ClaudeSubscription}, {Cursor}, {File}."),
        };
    }

    /// <summary>The extract operation these settings describe.</summary>
    public IExtractOperation CreateOperation() => CreateOperations().Extract;

    /// <summary>
    /// Every semantic operation these settings describe, over one provider: the extraction, the
    /// match of mentions, the Answer recall, and the Rewrite question. One provider for all, so
    /// that the Claude subscription's one-call-at-a-time holds across them.
    /// </summary>
    public abstract SemanticOperations CreateOperations();

    // On the subscription each operation runs on its own model: the extraction on
    // Operations:Extract:Model, else the subscription's pin; the mentions on Operations:MatchMentions:Model, Haiku in the
    // shipped appsettings.json, else the subscription's pin (a configuration without the shipped file).
    // Recall on Operations:AnswerRecall:Model, Sonnet in the shipped appsettings.json, else the subscription's pin;
    // the rewrite of its question on Operations:RewriteQuestion:Model, Haiku there, else the subscription's pin.
    private static ClaudeSubscriptionExtractionSettings ReadSubscription(IConfiguration configuration)
    {
        var pin = Required(configuration, "Extraction:ClaudeSubscription:Model");
        return new ClaudeSubscriptionExtractionSettings(
            OperationModels.Read(configuration, OperationModels.ExtractKey, OperationModels.Extract, pin),
            ClaudeCodeCli.FromSetting(configuration["ClaudeCode:Cli"]))
        {
            MentionsModel = OperationModels.Read(
                configuration, OperationModels.MatchMentionsKey, OperationModels.MatchMentions, pin),
            RecallModel = OperationModels.Read(
                configuration, OperationModels.AnswerRecallKey, OperationModels.AnswerRecall, pin),
            RewriteModel = OperationModels.Read(
                configuration, OperationModels.RewriteQuestionKey, OperationModels.RewriteQuestion, pin),
        };
    }

    private static ExtractionSettings ReadFoundry(IConfiguration configuration)
    {
        var deployment = Required(configuration, "Extraction:Foundry:Deployment");
        var modelVersion = Required(configuration, "Extraction:Foundry:ModelVersion");
        var reasoningEffort = configuration["Extraction:Foundry:ReasoningEffort"] is { Length: > 0 } effort ? effort.Trim() : null;

        var endpointText = configuration["Extraction:Foundry:Endpoint"];
        var apiKey = configuration["FoundryApiKey"];

        Uri? endpoint = null;
        if (!string.IsNullOrWhiteSpace(endpointText))
        {
            if (!Uri.TryCreate(endpointText.Trim(), UriKind.Absolute, out endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
            {
                throw new DaemonConfigurationException(
                    $"Extraction:Foundry:Endpoint \"{endpointText}\" is not an https address. "
                    + "Use the URL of your Microsoft Foundry resource, for example \"https://my-resource.cognitiveservices.azure.com/\".");
            }
        }

        var missing = new List<string>();
        if (endpoint is null)
        {
            missing.Add("set Extraction:Foundry:Endpoint in loom.json to the URL of your Microsoft Foundry resource");
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            missing.Add("set FoundryApiKey in secrets.json to the resource's API key");
        }

        return missing.Count > 0
            ? NotConfigured(missing)
            : new FoundryExtractionSettings(endpoint!, deployment, modelVersion, apiKey!.Trim(), reasoningEffort);
    }

    private static ExtractionSettings ReadAnthropic(IConfiguration configuration)
    {
        var model = Required(configuration, "Extraction:Anthropic:Model");
        var apiKey = configuration["AnthropicApiKey"];
        return string.IsNullOrWhiteSpace(apiKey)
            ? NotConfigured(["set AnthropicApiKey in secrets.json to your Anthropic API key"])
            : new AnthropicExtractionSettings(model, apiKey.Trim());
    }

    private static ExtractionSettings ReadCursor(IConfiguration configuration)
    {
        var model = Required(configuration, "Extraction:Cursor:Model");
        var modelName = Required(configuration, "Extraction:Cursor:ModelName");
        var version = Required(configuration, "Extraction:Cursor:Version");
        var apiKey = configuration["CursorApiKey"];
        return string.IsNullOrWhiteSpace(apiKey)
            ? NotConfigured(["set CursorApiKey in secrets.json to your Cursor API key"])
            : new CursorExtractionSettings(model, modelName, CursorInstall.OnThisMachine(version), apiKey.Trim());
    }

    private static ExtractionSettings ReadFile(IConfiguration configuration)
    {
        var folder = configuration["Extraction:File:Folder"]?.Trim();
        if (string.IsNullOrEmpty(folder))
        {
            return NotConfigured(["set Extraction:File:Folder in loom.json to the folder of recorded answers"]);
        }

        return Path.IsPathFullyQualified(folder)
            ? new FileExtractionSettings(folder)
            : throw new DaemonConfigurationException(
                $"Extraction:File:Folder \"{folder}\" is not an absolute path. Give the full path of the folder of recorded answers.");
    }

    private static ExtractionNotConfigured NotConfigured(IEnumerable<string> missing) =>
        new("No extraction provider is configured: " + string.Join("; ", missing) + ".");

    // The pins ship with loom; an empty one means the shipped file was edited by hand.
    private static string Required(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value)
            ? throw new DaemonConfigurationException(
                $"{key} is empty. It is pinned in the appsettings.json shipped with loom; restore the shipped file.")
            : value.Trim();
    }
}

/// <summary>The semantic operations the daemon runs, over the provider the configuration picks.</summary>
/// <param name="Extract">The extraction.</param>
/// <param name="MatchMentions">The match of new mentions against the conditions bound to mentions.</param>
/// <param name="AnswerRecall">The Answer recall operation over meeting memory.</param>
/// <param name="RewriteQuestion">The Rewrite question operation, which gives recall its search terms.</param>
public sealed record SemanticOperations(
    IExtractOperation Extract,
    IMatchMentionsOperation MatchMentions,
    IAnswerRecallOperation AnswerRecall,
    IRewriteQuestionOperation RewriteQuestion)
{
    /// <summary>Every operation over one provider.</summary>
    public static SemanticOperations Over(IStructuredCompletionProvider provider) =>
        new(new ExtractOperation(provider), new MatchMentionsOperation(provider), new AnswerRecallOperation(provider), new RewriteQuestionOperation(provider));
}

/// <summary>No provider can be called yet: every analysis reports the provider unavailable, giving <paramref name="Reason"/>.</summary>
/// <param name="Reason">What the user has to configure, naming the key and the file.</param>
public sealed record ExtractionNotConfigured(string Reason) : ExtractionSettings
{
    public override SemanticOperations CreateOperations() =>
        new(new NotConfiguredExtraction(Reason), new NotConfiguredMatch(Reason), new NotConfiguredRecall(Reason), new NotConfiguredRewrite(Reason));

    // Every call reports the provider unavailable, so a text stays pending and the first poll after the
    // configuration analyses it.
    private sealed class NotConfiguredExtraction(string reason) : IExtractOperation
    {
        public Task<ExtractionOutcome> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ExtractionOutcome(ExtractionStatus.Unavailable, null, "none", reason));
    }

    // Likewise for the mentions: unavailable changes nothing, and the first poll after the configuration checks them.
    private sealed class NotConfiguredMatch(string reason) : IMatchMentionsOperation
    {
        public Task<MentionMatchOutcome> MatchAsync(MentionMatchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new MentionMatchOutcome(ExtractionStatus.Unavailable, null, "none", reason));
    }

    // Likewise for recall: the question is answered with the failure and the passages found.
    private sealed class NotConfiguredRecall(string reason) : IAnswerRecallOperation
    {
        public Task<RecallOutcome> AnswerAsync(RecallRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new RecallOutcome(ExtractionStatus.Unavailable, null, null, "none", reason));
    }

    // Likewise for the rewrite: recall searches on the question's own terms and says the rewrite failed.
    private sealed class NotConfiguredRewrite(string reason) : IRewriteQuestionOperation
    {
        public Task<RewriteOutcome> RewriteAsync(RewriteRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new RewriteOutcome(ExtractionStatus.Unavailable, null, "none", reason));
    }
}

/// <summary>Extraction on Microsoft Foundry.</summary>
/// <param name="Endpoint">The resource URL, https.</param>
/// <param name="Deployment">The pinned deployment name.</param>
/// <param name="ModelVersion">The pinned model version the deployment must answer with.</param>
/// <param name="ApiKey">The resource's API key; never part of the record's text.</param>
/// <param name="ReasoningEffort">
/// The pinned reasoning effort sent with every request, or null for the model's default. Part of the pin: the evaluation
/// measures the deployment at this effort, and a model's default effort is its own (gpt-6.1-terra reasons by default).
/// </param>
public sealed record FoundryExtractionSettings(Uri Endpoint, string Deployment, string ModelVersion, string ApiKey, string? ReasoningEffort = null)
    : ExtractionSettings
{
    public override SemanticOperations CreateOperations() =>
        SemanticOperations.Over(new FoundryProvider(Endpoint, Deployment, ApiKey, ModelVersion, ReasoningEffort));

    // The key stays out of logs and messages that print the settings.
    protected override bool PrintMembers(StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append($"Endpoint = {Endpoint}, Deployment = {Deployment}, ModelVersion = {ModelVersion}, ReasoningEffort = {ReasoningEffort ?? "default"}, ApiKey = ***");
        return true;
    }
}

/// <summary>Extraction on the Anthropic Messages API.</summary>
/// <param name="Model">The pinned model id; the response must report it.</param>
/// <param name="ApiKey">The API key; never part of the record's text.</param>
public sealed record AnthropicExtractionSettings(string Model, string ApiKey) : ExtractionSettings
{
    // The provider lives as long as the daemon, held by the operation the daemon keeps as a singleton.
    public override SemanticOperations CreateOperations() =>
        SemanticOperations.Over(new AnthropicProvider(Model, ApiKey, Model));

    // The key stays out of logs and messages that print the settings.
    protected override bool PrintMembers(StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append($"Model = {Model}, ApiKey = ***");
        return true;
    }
}

/// <summary>Extraction through the user's Claude subscription, one <c>claude -p</c> call per text.</summary>
/// <param name="Model">The pinned model id; the call must use it and no other.</param>
/// <param name="Cli">How to start Claude Code, from <c>ClaudeCode:Cli</c>.</param>
public sealed record ClaudeSubscriptionExtractionSettings(string Model, ClaudeCodeCli Cli) : ExtractionSettings
{
    /// <summary>How long one call may take.</summary>
    public static TimeSpan CallTimeout { get; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The daemon's shared runner, so that the extraction and the calendar make one call at a time between them; null for a runner of the extraction's own, over <see cref="Cli"/>.
    /// </summary>
    public ClaudeCodeRunner? Runner { get; init; }

    /// <summary>
    /// The pinned model of the mention matching (<c>Operations:MatchMentions:Model</c>); null
    /// for <see cref="Model"/>. Both operations make their calls through the one runner, so that the subscription's one call
    /// at a time holds across them.
    /// </summary>
    public string? MentionsModel { get; init; }

    /// <summary>
    /// The pinned model of recall (<c>Operations:AnswerRecall:Model</c>); null for
    /// <see cref="Model"/>. Its calls go through the same runner.
    /// </summary>
    public string? RecallModel { get; init; }

    /// <summary>
    /// The pinned model of the rewrite of a question for recall (<c>Operations:RewriteQuestion:Model</c>); null for <see cref="Model"/>. Its calls go through the same runner.
    /// </summary>
    public string? RewriteModel { get; init; }

    public override SemanticOperations CreateOperations()
    {
        var runner = Runner ?? new ClaudeCodeRunner(new CliProcess(), Cli, CallTimeout, ClaudeCodeSessionOptions.ConfigDir);
        var mentions = MentionsModel ?? Model;
        var recall = RecallModel ?? Model;
        var rewrite = RewriteModel ?? Model;
        return new SemanticOperations(
            new ExtractOperation(new ClaudeSubscriptionProvider(runner, Model, Model)),
            new MatchMentionsOperation(new ClaudeSubscriptionProvider(runner, mentions, mentions)),
            new AnswerRecallOperation(new ClaudeSubscriptionProvider(runner, recall, recall)),
            new RewriteQuestionOperation(new ClaudeSubscriptionProvider(runner, rewrite, rewrite)));
    }
}

/// <summary>Extraction from recorded answers on disk (file mode).</summary>
/// <param name="Folder">The folder of recordings, absolute.</param>
public sealed record FileExtractionSettings(string Folder) : ExtractionSettings
{
    public override SemanticOperations CreateOperations() => SemanticOperations.Over(new FileProvider(Folder));
}

/// <summary>Extraction through the Cursor CLI on a pinned version and model.</summary>
/// <param name="Model">The model id passed to the CLI, e.g. <c>composer-2.5</c>.</param>
/// <param name="ModelName">The display name the CLI must report for that model, e.g. <c>Composer 2.5</c>.</param>
/// <param name="Install">The pinned CLI version and where it is installed.</param>
/// <param name="ApiKey">The Cursor API key; never part of the record's text.</param>
public sealed record CursorExtractionSettings(string Model, string ModelName, CursorInstall Install, string ApiKey) : ExtractionSettings
{
    /// <summary>How long one call may take.</summary>
    public static TimeSpan CallTimeout { get; } = TimeSpan.FromMinutes(5);

    public override SemanticOperations CreateOperations() =>
        SemanticOperations.Over(new CursorProvider(new CliProcess(), Install, ApiKey, Model, ModelName, CallTimeout));

    // The key stays out of logs and messages that print the settings.
    protected override bool PrintMembers(StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Append($"Model = {Model}, ModelName = {ModelName}, Install = {Install}, ApiKey = ***");
        return true;
    }
}
