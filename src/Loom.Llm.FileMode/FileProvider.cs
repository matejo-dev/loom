using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Loom.Core.Extraction;

namespace Loom.Llm.FileMode;

/// <summary>
/// Serves recorded answers from disk (file mode): <c>&lt;folder&gt;/&lt;schema name&gt;/&lt;fingerprint&gt;.json</c>,
/// or <c>&lt;fingerprint&gt;.1.json</c>, <c>.2.json</c>, … in order, the last one repeating. Each file is a JSON object:
/// <c>outcome</c> (<c>ok</c>, <c>truncated</c>, <c>refused</c>, <c>unavailable</c>), <c>answer</c> (a JSON value served as
/// its text, or a string served verbatim, so that malformed answers can be recorded), and optionally <c>model</c> and
/// <c>detail</c>. A request with no recording is unavailable, so the text stays pending.
/// </summary>
/// <param name="folder">The folder of recordings, absolute.</param>
public sealed class FileProvider(string folder) : IStructuredCompletionProvider
{
    private readonly string _folder = folder;

    // How many times each recording key was asked, for sequences. In memory: a restart starts sequences again.
    private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);

    /// <summary>The model reported for a recording that names none.</summary>
    public const string DefaultModel = "file";

    /// <summary>SHA-256 of the user content as UTF-8, lowercase hex: the source fingerprint.</summary>
    public static string Fingerprint(string userContent)
    {
        ArgumentNullException.ThrowIfNull(userContent);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(userContent)));
    }

    public string Name => "File";

    public ProviderBilling Billing => ProviderBilling.None;

    public async Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operationFolder = Path.Combine(_folder, request.SchemaName);
        var fingerprint = Fingerprint(request.UserContent);

        var file = NextFile(operationFolder, fingerprint);
        if (file is null)
        {
            return Failed(CompletionOutcome.Unavailable,
                $"no recorded answer: expected {Path.Combine(operationFolder, fingerprint + ".json")}");
        }

        string text;
        try
        {
            text = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            return Failed(CompletionOutcome.Unavailable, $"the recording {file} cannot be read: {ex.Message}");
        }

        return Parse(text) ?? Failed(CompletionOutcome.Unavailable, $"the recording {file} is not a recorded answer");
    }

    // The single file when it exists; otherwise the next file of the sequence, the last one repeating.
    private string? NextFile(string operationFolder, string fingerprint)
    {
        var single = Path.Combine(operationFolder, fingerprint + ".json");
        if (File.Exists(single))
        {
            return single;
        }

        var key = operationFolder + "|" + fingerprint;
        int call;
        lock (_calls)
        {
            call = _calls.GetValueOrDefault(key) + 1;
            _calls[key] = call;
        }

        for (var n = call; n >= 1; n--)
        {
            var file = Path.Combine(operationFolder, string.Create(CultureInfo.InvariantCulture, $"{fingerprint}.{n}.json"));
            if (File.Exists(file))
            {
                return file;
            }
        }

        return null;
    }

    private static StructuredCompletionResponse? Parse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("outcome", out var outcomeElement)
                || Outcome(outcomeElement.GetString()) is not { } outcome)
            {
                return null;
            }

            var answer = root.TryGetProperty("answer", out var a) ? a : default;
            var json = answer.ValueKind switch
            {
                JsonValueKind.String => answer.GetString(),
                JsonValueKind.Undefined or JsonValueKind.Null => null,
                _ => answer.GetRawText(),
            };
            var model = root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : DefaultModel;
            var detail = root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            return new StructuredCompletionResponse(outcome, outcome == CompletionOutcome.Ok ? json : null, null, model, detail);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // "outcome" was not a string.
            return null;
        }
    }

    private static CompletionOutcome? Outcome(string? value) => value switch
    {
        "ok" => CompletionOutcome.Ok,
        "truncated" => CompletionOutcome.Truncated,
        "refused" => CompletionOutcome.Refused,
        "unavailable" => CompletionOutcome.Unavailable,
        _ => null,
    };

    private static StructuredCompletionResponse Failed(CompletionOutcome outcome, string detail) =>
        new(outcome, null, null, null, detail);
}
