using System.Globalization;
using System.Text;
using System.Text.Json;
using Loom.Cli;
using Loom.Core.Extraction;

namespace Loom.Llm.Cursor;

/// <summary>
/// Structured completion through the Cursor CLI: one headless call per request, on a pinned CLI version
/// and model, never "Auto". The text analysed is untrusted, and the CLI's agent has tools, so every call runs in ask
/// mode, without <c>--force</c>, in a new workspace whose <c>.cursor/cli.json</c> denies every read, write and shell
/// command, with a new configuration folder (<c>CURSOR_CONFIG_DIR</c>) that keeps the chat and any user-level setting out;
/// both are deleted after the call. The prompt goes on standard input; Cursor enforces no schema, so the schema is in
/// the prompt and the operation checks the answer.
/// </summary>
/// <param name="process">Starts the program.</param>
/// <param name="install">The pinned CLI version.</param>
/// <param name="apiKey">The Cursor API key, passed as <c>CURSOR_API_KEY</c>.</param>
/// <param name="model">The model id passed with <c>--model</c>, e.g. <c>composer-2.5</c>.</param>
/// <param name="pinnedModelName">
/// The display name the init event must report, e.g. <c>Composer 2.5</c>; null checks nothing, which only
/// the evaluation tool does.
/// </param>
/// <param name="timeout">How long one call may take before its process tree is killed.</param>
public sealed class CursorProvider(
    ICliProcess process, CursorInstall install, string apiKey, string model, string? pinnedModelName, TimeSpan timeout) : IStructuredCompletionProvider
{
    // Enough of standard error to say why a call failed.
    private const int ErrorExcerpt = 500;

    private readonly ICliProcess _process = process;
    private readonly CursorInstall _install = install;
    private readonly string _apiKey = apiKey;
    private readonly string _model = model;
    private readonly string? _pinnedModelName = pinnedModelName;
    private readonly TimeSpan _timeout = timeout;

    /// <summary>The permissions written into every call's workspace: nothing may be read, written or run.</summary>
    public static IReadOnlyList<string> DeniedTools { get; } = ["Read(**)", "Read(/**)", "Write(**)", "Write(/**)", "Shell(*)"];

    public string Name => "Cursor";

    public ProviderBilling Billing => ProviderBilling.Plan;

    public async Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_install.Find() is not { } cli)
        {
            return Failed(
                $"Cursor CLI version {_install.Version}, which loom is pinned to, is not installed in {_install.VersionFolder}. "
                + "Install that version, or move the pin through the evaluation.");
        }

        var root = Path.Combine(Path.GetTempPath(), "loom-cursor-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var configuration = Path.Combine(root, "configuration");
        try
        {
            WriteRules(workspace);
            Directory.CreateDirectory(configuration);

            var invocation = new CliInvocation(
                cli.FileName,
                [.. cli.LeadingArguments, "-p", "--output-format", "stream-json", "--model", _model, "--mode", "ask", "--trust", "--workspace", workspace],
                Prompt(request),
                ["CURSOR_*"],
                new Dictionary<string, string> { ["CURSOR_API_KEY"] = _apiKey, ["CURSOR_CONFIG_DIR"] = configuration },
                _timeout);

            CliResult result;
            try
            {
                result = await _process.RunAsync(invocation, cancellationToken).ConfigureAwait(false);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return Failed($"the Cursor CLI could not be started as \"{cli.FileName}\": {ex.Message}");
            }

            return Map(result);
        }
        finally
        {
            await DeleteAsync(root).ConfigureAwait(false);
        }
    }

    private static void WriteRules(string workspace)
    {
        var folder = Path.Combine(workspace, ".cursor");
        Directory.CreateDirectory(folder);
        var rules = JsonSerializer.Serialize(new { permissions = new { allow = Array.Empty<string>(), deny = DeniedTools } });
        File.WriteAllText(Path.Combine(folder, "cli.json"), rules, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    // Cursor takes one prompt: the operation's instructions, the schema it cannot enforce, then the input.
    private static string Prompt(StructuredCompletionRequest request) =>
        request.SystemPrompt
        + "\n\nAnswer with one JSON object and nothing else: no prose before or after it, no code fence. "
        + "It must match this JSON schema:\n" + request.JsonSchema
        + "\n\n--- INPUT ---\n" + request.UserContent + "\n--- END OF INPUT ---\n";

    private StructuredCompletionResponse Map(CliResult result)
    {
        if (result.TimedOut)
        {
            return Failed(string.Create(CultureInfo.InvariantCulture,
                $"the Cursor CLI did not answer within {_timeout.TotalSeconds:0} s; the call was stopped."));
        }

        var (modelName, end) = ReadEvents(result.StandardOutput);
        if (end is not { } outcome)
        {
            return Failed(string.Create(CultureInfo.InvariantCulture,
                $"the Cursor CLI exited with code {result.ExitCode} without an answer: {Excerpt(result.StandardError)}"));
        }

        if (outcome.IsError)
        {
            return new StructuredCompletionResponse(CompletionOutcome.Unavailable, null, outcome.Usage, modelName,
                "the Cursor CLI reported an error: " + outcome.Result);
        }

        // Checked before anything is used: an answer from an unmeasured model is not ok.
        if (_pinnedModelName is not null && !string.Equals(modelName, _pinnedModelName, StringComparison.Ordinal))
        {
            return new StructuredCompletionResponse(CompletionOutcome.Unavailable, null, outcome.Usage, modelName,
                $"the Cursor CLI answered with {modelName ?? "no reported model"}, but loom is pinned to {_pinnedModelName}");
        }

        // The whole result text, never repaired: prose around the JSON is malformed output, retried by the operation.
        return new StructuredCompletionResponse(CompletionOutcome.Ok, outcome.Result, outcome.Usage, modelName, null);
    }

    // stream-json: one JSON object per line; the init event names the model, the result event ends the call.
    private static (string? ModelName, ResultEvent? End) ReadEvents(string standardOutput)
    {
        string? modelName = null;
        ResultEvent? end = null;
        foreach (var line in standardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                switch (String(root, "type"))
                {
                    case "system" when String(root, "subtype") == "init":
                        modelName = String(root, "model");
                        break;
                    case "result":
                        end = new ResultEvent(
                            root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True,
                            String(root, "result"),
                            Usage(root));
                        break;
                }
            }
        }

        return (modelName, end);
    }

    private static CompletionUsage? Usage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // NOTE: inferred, not observed on the service: inputTokens is taken as the input not read from cache, apart from
        // cacheReadTokens and cacheWriteTokens, because the four come side by side in the result event (CLI 2026.11.05).
        return new CompletionUsage(Int(usage, "inputTokens"), Int(usage, "cacheReadTokens"), Int(usage, "cacheWriteTokens"), Int(usage, "outputTokens"));
    }

    // A count the event does not carry is not reported, never zero.
    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Excerpt(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= ErrorExcerpt ? trimmed : trimmed[..ErrorExcerpt] + "…";
    }

    private static StructuredCompletionResponse Failed(string detail) =>
        new(CompletionOutcome.Unavailable, null, null, null, detail);

    // The chat Cursor stored under the configuration folder holds the analysed text: it goes with the folder. On Windows
    // a helper of the CLI can hold the workspace for a moment after the call ends, so the delete is retried a few times, about 3 s in all, then given up: the folder
    // is in the temp folder and, by then, empty or nearly so.
    private static async Task DeleteAsync(string folder)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 8)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), TimeProvider.System).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    private sealed record ResultEvent(bool IsError, string? Result, CompletionUsage? Usage);
}
