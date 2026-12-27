using System.Globalization;
using System.Text.Json;
using Loom.Cli;

namespace Loom.Cli.ClaudeCode;

/// <summary>How to start Claude Code: the program and the arguments that come before loom's own.</summary>
/// <param name="FileName">The program to start.</param>
/// <param name="LeadingArguments">Arguments placed before every call's arguments, e.g. the path of <c>cli.js</c>.</param>
public sealed record ClaudeCodeCli(string FileName, IReadOnlyList<string> LeadingArguments)
{
    /// <summary>
    /// Reads the setting <c>ClaudeCode:Cli</c>. A path ending in <c>.js</c> is Claude Code's <c>cli.js</c>, started with
    /// <c>node</c>, because the npm <c>claude.cmd</c> shim on Windows mangles empty arguments and JSON; any other
    /// value is the executable itself. Empty means Claude Code on <c>PATH</c>: on Windows the first folder holding
    /// <c>claude.exe</c>, or the npm shim, resolved as the shim resolves itself (the <c>claude.exe</c> its package ships in
    /// <c>bin</c>, as current versions do; else its <c>cli.js</c>, with the <c>node.exe</c> next to it if there is one,
    /// else <c>node</c>), since a process cannot start a <c>.cmd</c> without a shell; elsewhere,
    /// and when nothing is found, the name <c>claude</c>, so that a failed start names the setting.
    /// </summary>
    public static ClaudeCodeCli FromSetting(string? value) =>
        Resolve(
            value,
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            OperatingSystem.IsWindows());

    /// <summary>
    /// <see cref="FromSetting"/> on the given <c>PATH</c> folders and operating system. With an empty setting on Windows,
    /// the first folder holding <c>claude.exe</c> or the npm <c>claude.cmd</c> shim with its package's <c>claude.exe</c> or
    /// <c>cli.js</c> wins.
    /// </summary>
    internal static ClaudeCodeCli Resolve(string? value, IReadOnlyList<string> pathDirectories, bool windows)
    {
        var path = value?.Trim();
        if (!string.IsNullOrEmpty(path))
        {
            return path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                ? new ClaudeCodeCli("node", [path])
                : new ClaudeCodeCli(path, []);
        }

        if (windows)
        {
            foreach (var folder in pathDirectories)
            {
                // Within one folder Windows prefers .exe to .cmd (PATHEXT order), so the native install wins there too.
                var native = Path.Combine(folder, "claude.exe");
                if (File.Exists(native))
                {
                    return new ClaudeCodeCli(native, []);
                }

                if (!File.Exists(Path.Combine(folder, "claude.cmd")))
                {
                    continue;
                }

                // Current versions ship the program itself in the package, and the shim starts it; older ones shipped
                // cli.js, which the shim starts with node.
                var package = Path.Combine(folder, "node_modules", "@anthropic-ai", "claude-code");
                var shipped = Path.Combine(package, "bin", "claude.exe");
                if (File.Exists(shipped))
                {
                    return new ClaudeCodeCli(shipped, []);
                }

                var script = Path.Combine(package, "cli.js");
                if (File.Exists(script))
                {
                    var node = Path.Combine(folder, "node.exe");
                    return new ClaudeCodeCli(File.Exists(node) ? node : "node", [script]);
                }
            }
        }

        return new ClaudeCodeCli("claude", []);
    }
}

/// <summary>
/// The one process wrapper for every <c>claude -p</c> call: JSON output, the <c>CLAUDE*</c> and
/// <c>MCP_CONNECTION_NONBLOCKING</c> variables removed, one call at a time, since every call draws on the
/// same plan limits, and the envelope parsed. Callers add only their own flags. <c>CLAUDE_CONFIG_DIR</c> alone is kept: it
/// says where the user's login is.
/// </summary>
/// <param name="process">Starts the program.</param>
/// <param name="cli">How to start Claude Code.</param>
/// <param name="timeout">How long one call may take before its process tree is killed.</param>
/// <param name="configDir">The value of <c>CLAUDE_CONFIG_DIR</c>, or null when it is not set.</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001", Justification = "The semaphore's wait handle is never used, so it holds nothing to dispose; the runner lives as long as the daemon.")]
public sealed class ClaudeCodeRunner(ICliProcess process, ClaudeCodeCli cli, TimeSpan timeout, string? configDir = null)
{
    // Enough of standard error to say why a call failed, without filling the excerpt's detail with a stack trace.
    private const int ErrorExcerpt = 500;

    private readonly ICliProcess _process = process;
    private readonly ClaudeCodeCli _cli = cli;
    private readonly TimeSpan _timeout = timeout;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <summary>The variable that names Claude Code's own folder when it is not <c>.claude</c> in the home folder.</summary>
    public const string ConfigDirVariable = "CLAUDE_CONFIG_DIR";

    // Set again after the removals, which take it with every other CLAUDE* variable; in full, since a call runs in a folder of its own.
    private readonly Dictionary<string, string> _kept =
        string.IsNullOrWhiteSpace(configDir) ? [] : new() { [ConfigDirVariable] = Path.GetFullPath(configDir) };

    /// <summary>The variables every call removes, <see cref="ConfigDirVariable"/> then set again.</summary>
    public static IReadOnlyList<string> AlwaysRemoved { get; } = ["CLAUDE*", "MCP_CONNECTION_NONBLOCKING"];

    /// <param name="flags">The caller's flags, after <c>-p --output-format json</c>.</param>
    /// <param name="standardInput">The prompt, written to standard input.</param>
    /// <param name="removedVariables">Variables to remove besides <see cref="AlwaysRemoved"/>.</param>
    /// <param name="cancellationToken">Cancels the call and kills its process tree.</param>
    public async Task<ClaudeCodeCall> RunAsync(
        IReadOnlyList<string> flags,
        string standardInput,
        IReadOnlyList<string> removedVariables,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(flags);
        var (result, failure) = await RunProcessAsync(["-p", "--output-format", "json", .. flags], standardInput, removedVariables, null, cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
        {
            return new ClaudeCodeCall(null, failure);
        }

        // Some errors, a plan limit among them, come as an envelope with is_error and a failing exit code.
        return ClaudeCodeEnvelope.TryParse(result.StandardOutput) is { } envelope
            ? new ClaudeCodeCall(envelope, null)
            : new ClaudeCodeCall(null, NoAnswer(result));
    }

    /// <summary>
    /// One call in stream mode: <c>-p --output-format stream-json --verbose</c> before the caller's
    /// flags, so that the raw tool results are read from the stream rather than from the model's answer. The init event is
    /// handed to <paramref name="acceptInit"/> as soon as it is printed, before the model's first turn: refused, the call is
    /// stopped there and nothing the session offered can run. One call at a time, as every call.
    /// </summary>
    /// <param name="flags">The caller's flags, after the stream mode's.</param>
    /// <param name="standardInput">The prompt, written to standard input.</param>
    /// <param name="removedVariables">Variables to remove besides <see cref="AlwaysRemoved"/>.</param>
    /// <param name="acceptInit">True to let the call go on past its init event.</param>
    /// <param name="cancellationToken">Cancels the call and kills its process tree.</param>
    /// <param name="addedVariables">Variables set for this call only, after the removals; none by default.</param>
    /// <param name="atResult">
    /// Handed each tool result as soon as it is printed, while Claude Code still runs; what it returns takes the result's
    /// place in the events. It must not throw. Null leaves the results as printed.
    /// </param>
    public async Task<ClaudeCodeStreamCall> RunStreamAsync(
        IReadOnlyList<string> flags,
        string standardInput,
        IReadOnlyList<string> removedVariables,
        Func<ClaudeCodeInit, bool> acceptInit,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? addedVariables = null,
        Func<ClaudeCodeToolResult, ClaudeCodeToolResult>? atResult = null)
    {
        ArgumentNullException.ThrowIfNull(flags);
        ArgumentNullException.ThrowIfNull(acceptInit);

        // The init the caller refused, as it was handed: the call is stopped on the line that printed it.
        ClaudeCodeInit? refused = null;
        var results = new Dictionary<string, ClaudeCodeToolResult>(StringComparer.Ordinal);
        bool StopAt(string line)
        {
            if (refused is null && atResult is not null)
            {
                foreach (var (id, printed) in ClaudeCodeEvents.ToolResultsOf(line))
                {
                    if (!results.ContainsKey(id))
                    {
                        results.Add(id, atResult(printed));
                    }
                }
            }

            if (refused is not null || ClaudeCodeEvents.InitOf(line) is not { } init || acceptInit(init))
            {
                return false;
            }

            refused = init;
            return true;
        }

        var (result, failure) = await RunProcessAsync(
            ["-p", "--output-format", "stream-json", "--verbose", .. flags], standardInput, removedVariables, StopAt, cancellationToken, addedVariables).ConfigureAwait(false);
        if (refused is not null)
        {
            return new ClaudeCodeStreamCall(null, "Claude Code was stopped at its init event, which the caller refused.", refused);
        }

        if (result is null)
        {
            return new ClaudeCodeStreamCall(null, failure);
        }

        var events = ClaudeCodeEvents.Parse(result.StandardOutput);
        if (results.Count > 0)
        {
            events = events with
            {
                ToolCalls = [.. events.ToolCalls.Select(c => c.Result is not null && results.TryGetValue(c.Id, out var read) ? c with { Result = read } : c)],
            };
        }

        return events.Init is null && events.Result is null
            ? new ClaudeCodeStreamCall(null, NoAnswer(result))
            : new ClaudeCodeStreamCall(events, null);
    }

    // Starts one call, one at a time; null and why when it could not be started or did not answer in time.
    private async Task<(CliResult? Result, string? Failure)> RunProcessAsync(
        IReadOnlyList<string> arguments,
        string standardInput,
        IReadOnlyList<string> removedVariables,
        Func<string, bool>? stopAtLine,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? addedVariables = null)
    {
        ArgumentNullException.ThrowIfNull(removedVariables);
        var invocation = new CliInvocation(
            _cli.FileName,
            [.. _cli.LeadingArguments, .. arguments],
            standardInput,
            [.. AlwaysRemoved, .. removedVariables],
            addedVariables is null ? _kept : new Dictionary<string, string>(_kept.Concat(addedVariables)),
            _timeout,
            stopAtLine);

        CliResult result;
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            result = await _process.RunAsync(invocation, cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // The program could not be started at all: not installed, not on PATH, or a shim Process.Start cannot run.
            return (null,
                $"Claude Code could not be started as \"{_cli.FileName}\" ({ex.Message}); set ClaudeCode:Cli to the claude executable or to Claude Code's cli.js.");
        }
        finally
        {
            _oneAtATime.Release();
        }

        return result.TimedOut
            ? (null, string.Create(CultureInfo.InvariantCulture, $"Claude Code did not answer within {_timeout.TotalSeconds:0} s; the call was stopped."))
            : (result, null);
    }

    private static string NoAnswer(CliResult result) =>
        string.Create(CultureInfo.InvariantCulture, $"Claude Code exited with code {result.ExitCode} without an answer: {Excerpt(result.StandardError)}");

    private static string Excerpt(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= ErrorExcerpt ? trimmed : trimmed[..ErrorExcerpt] + "…";
    }
}

/// <summary>The outcome of one call: the envelope Claude Code printed, or why there is none.</summary>
/// <param name="Envelope">The parsed envelope; null when the call failed before printing one.</param>
/// <param name="Failure">Why there is no envelope (timeout, exit code and standard error); null when there is one.</param>
public sealed record ClaudeCodeCall(ClaudeCodeEnvelope? Envelope, string? Failure);

/// <summary>The fields of the <c>--output-format json</c> envelope loom reads (CLI 2.1.96).</summary>
/// <param name="IsError"><c>is_error</c>.</param>
/// <param name="Subtype"><c>subtype</c>, e.g. <c>success</c> or <c>error_max_structured_output_retries</c>.</param>
/// <param name="Result"><c>result</c>: the final text, or the error message when <paramref name="IsError"/>.</param>
/// <param name="StopReason"><c>stop_reason</c>, e.g. <c>end_turn</c>, <c>max_tokens</c>, <c>refusal</c>.</param>
/// <param name="StructuredOutput"><c>structured_output</c> as raw JSON text; null when absent.</param>
/// <param name="Models">The keys of <c>modelUsage</c>: every model the call used.</param>
/// <param name="Usage">
/// From <c>usage</c>: <c>input_tokens</c> (not read from cache), <c>cache_read_input_tokens</c>,
/// <c>cache_creation_input_tokens</c> and <c>output_tokens</c>, each null when absent; and <c>total_cost_usd</c>, what the
/// call would cost on the API.
/// </param>
public sealed record ClaudeCodeEnvelope(
    bool IsError,
    string Subtype,
    string? Result,
    string? StopReason,
    string? StructuredOutput,
    IReadOnlyList<string> Models,
    ClaudeCodeUsage? Usage)
{
    /// <summary>The envelope in <paramref name="standardOutput"/>; null when it holds none (empty, not JSON, not a result).</summary>
    public static ClaudeCodeEnvelope? TryParse(string standardOutput)
    {
        if (string.IsNullOrWhiteSpace(standardOutput))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(standardOutput);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            return From(document.RootElement);
        }
    }

    /// <summary>The envelope <paramref name="root"/> is, the final event of a stream included; null when it is not a result.</summary>
    internal static ClaudeCodeEnvelope? From(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || String(root, "type") != "result")
        {
            return null;
        }

        return new ClaudeCodeEnvelope(
            root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True,
            String(root, "subtype") ?? "",
            String(root, "result"),
            String(root, "stop_reason"),
            root.TryGetProperty("structured_output", out var structured) && structured.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                ? structured.GetRawText()
                : null,
            root.TryGetProperty("modelUsage", out var models) && models.ValueKind == JsonValueKind.Object
                ? [.. models.EnumerateObject().Select(m => m.Name)]
                : [],
            ReadUsage(root));
    }

    internal static ClaudeCodeUsage? ReadUsage(JsonElement root)
    {
        var cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : (double?)null;
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return cost is null ? null : new ClaudeCodeUsage(null, null, null, null, cost);
        }

        return new ClaudeCodeUsage(
            Int(usage, "input_tokens"),
            Int(usage, "cache_read_input_tokens"),
            Int(usage, "cache_creation_input_tokens"),
            Int(usage, "output_tokens"),
            cost);
    }

    // A count the envelope does not carry is not reported, never zero.
    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// The usage an envelope reports: <c>input_tokens</c> (not read from cache), <c>cache_read_input_tokens</c>,
/// <c>cache_creation_input_tokens</c> and <c>output_tokens</c>, each null when absent, and <c>total_cost_usd</c>, what the
/// call would cost on the API. The runner's own record, so that it references no provider layer; each caller maps it.
/// </summary>
public sealed record ClaudeCodeUsage(int? InputTokens, int? CacheReadTokens, int? CacheWriteTokens, int? OutputTokens, double? CostUsd);
