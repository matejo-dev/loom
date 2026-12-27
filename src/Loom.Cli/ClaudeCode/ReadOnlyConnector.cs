using System.Text.Json;

namespace Loom.Cli.ClaudeCode;

/// <summary>
/// One connector of Claude Code's as every read of loom calls it, whatever the server: <c>claude -p</c> in stream mode, the pinned model, no built-in tool, no setting
/// source, and, once a probe has seen what the session offers, the reads alone allowed and everything else denied.
/// A call whose init offers anything else is stopped there, as not read-only, and the next call probes again first. The one
/// read-only guard of loom: each connector adapter holds one, told only the server's name
    /// and its reads.
/// </summary>
/// <remarks>
/// The probe starts Claude Code with every server the user configured and stops it at its init event, before the model's
/// first turn, so that it costs no model call. Each reader holds its own, so each builds its own deny list; calls are one at
/// a time (the core reads from one loop), so the list needs no lock. It references nothing of ours, so it answers
/// in its own words, <see cref="ConnectorFailure"/> and the call's envelope, which each adapter maps to the core's.
/// </remarks>
public sealed class ReadOnlyConnector
{
    // Enough of a tool's or Claude Code's error to say what failed, without copying a calendar or a transcript into a
    // failure's detail.
    private const int DetailLength = 300;

    // Replaces Claude Code's own system prompt, whose size every turn of a read paid for.
    private const string SystemPrompt = "You call one read-only tool exactly as asked and then reply DONE. You never restate its data.";
    private const string BatchSystemPrompt = "You make each requested read-only tool call exactly once, with its given arguments, and then reply DONE. You never restate the data.";

    private readonly ClaudeCodeRunner _runner;
    private readonly string _model;

    // With a connector URL: the --settings of every call, and the variable that makes Claude Code wait for the connector.
    private readonly string? _onlyTheConnector;
    private readonly IReadOnlyDictionary<string, string>? _waitForServers;

    // The deny list the last probe built, null until one did or after a call found it wrong.
    private string? _denied;

    /// <param name="runner">The one runner of every <c>claude -p</c> call.</param>
    /// <param name="model">The model every call is pinned to.</param>
    /// <param name="server">The connector's name as claude.ai gives it.</param>
    /// <param name="reads">The tools a call may use, by their full names; nothing else is ever allowed.</param>
    /// <param name="projectsFolder">Claude Code's projects folder.</param>
    /// <param name="serverUrl">
    /// The connector's URL pattern (for example <c>https://mcp.slack.com/*</c>), or null. Given, every call loads that connector
    /// alone, named by its URL in an MCP allowlist passed with <c>--settings</c> (a claude.ai connector is matched only by its
    /// URL), and sets <c>MCP_CONNECTION_NONBLOCKING</c> to <c>0</c> so that Claude Code waits for it before its init event:
    /// print mode otherwise connects the claude.ai connectors in the background, and the init offers none of their tools.
    /// </param>
    public ReadOnlyConnector(ClaudeCodeRunner runner, string model, string server, IReadOnlyList<string> reads, string projectsFolder, string? serverUrl = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(reads);
        ArgumentOutOfRangeException.ThrowIfZero(reads.Count);
        _runner = runner;
        _model = model;
        Server = server;
        Reads = reads;
        ServerPrefix = new ClaudeCodeMcpServer(ClaudeAiName, "").ToolPrefix;
        Oversized = new OversizedResults(projectsFolder);
        if (serverUrl is not null)
        {
            _onlyTheConnector = $$"""{"allowedMcpServers":[{"serverUrl":"{{JsonEncodedText.Encode(serverUrl)}}"}]}""";
            _waitForServers = new Dictionary<string, string>(StringComparer.Ordinal) { ["MCP_CONNECTION_NONBLOCKING"] = "0" };
        }
    }

    /// <summary>
    /// The variables a call removes besides the runner's: an <c>ANTHROPIC_*</c> key or token makes Claude Code run without
    /// the subscription login, which alone loads the claude.ai connectors.
    /// </summary>
    public static IReadOnlyList<string> RemovedVariables { get; } = ["ANTHROPIC_*"];

    /// <summary>The connector's name as claude.ai gives it.</summary>
    public string Server { get; }

    /// <summary>The tools a call may use, by their full names.</summary>
    public IReadOnlyList<string> Reads { get; }

    /// <summary>The rule that names the whole server in a tool list, <c>mcp__claude_ai_</c> and its name.</summary>
    public string ServerPrefix { get; }

    /// <summary>The tool results too large for the stream, read from loom's own call folders.</summary>
    public OversizedResults Oversized { get; }

    // The server's name in the init event (for example "claude.ai Microsoft 365", "claude.ai Fireflies").
    private string ClaudeAiName => "claude.ai " + Server;

    /// <summary>
    /// Probes when no deny list is held, and builds one from what the session offers; the failure when the connector or one
    /// of its reads is not there, or Claude Code could not be started; null when a call can be made.
    /// </summary>
    public async Task<ConnectorFailure?> EnsureProbedAsync(CancellationToken cancellationToken) =>
        _denied is null ? await ProbeAsync(cancellationToken).ConfigureAwait(false) : null;

    /// <summary>Probes whatever is held: the failure, or null when the deny list was built.</summary>
    public async Task<ConnectorFailure?> ProbeAsync(CancellationToken cancellationToken)
    {
        Oversized.SweepOnce();
        var probe = await _runner.RunStreamAsync(Flags(denied: null), "Reply with exactly: OK", RemovedVariables, _ => false, cancellationToken, _waitForServers)
            .ConfigureAwait(false);
        if (probe.RefusedInit is not { } init)
        {
            return new ConnectorFailure(ConnectorFailureKind.Unreachable, probe.Failure ?? "Claude Code printed no init event.");
        }

        if (!Offered(init))
        {
            _denied = null;
            return Missing(init);
        }

        _denied = DenyList(init);
        return null;
    }

    /// <summary>One call with the deny list held, which may call the reads alone.</summary>
    public Task<ClaudeCodeStreamCall> CallAsync(string prompt, CancellationToken cancellationToken)
        => CallAsync(prompt, toolCallCount: 1, cancellationToken);

    /// <summary>One read-only run with the given number of tool calls.</summary>
    public Task<ClaudeCodeStreamCall> CallAsync(string prompt, int toolCallCount, CancellationToken cancellationToken)
    {
        Oversized.SweepOnce();
        return _runner.RunStreamAsync(Flags(_denied, toolCallCount), prompt, RemovedVariables, ReadOnly, cancellationToken, _waitForServers, Oversized.ReadSaved);
    }

    /// <summary>
    /// What a call printed: the events when the call ran as a read-only call whose final event is a success, or else the
    /// failure, with the call's final event whenever one came, so that its cost is counted. A refused init drops
    /// the deny list.
    /// </summary>
    public ConnectorCall Check(ClaudeCodeStreamCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.RefusedInit is { } refused)
        {
            _denied = null;
            return new ConnectorCall(null, Refusal(refused), null);
        }

        if (call.Events is not { } events)
        {
            return new ConnectorCall(null, new ConnectorFailure(ConnectorFailureKind.Unreachable, call.Failure ?? "Claude Code printed nothing."), null);
        }

        // Checked again on what was printed, in case the init was not seen as its line arrived.
        if (events.Init is not { } init || !ReadOnly(init))
        {
            _denied = null;
            return new ConnectorCall(
                null,
                events.Init is { } shown ? Refusal(shown) : new ConnectorFailure(ConnectorFailureKind.NotAvailable, "Claude Code printed no init event."),
                events.Result);
        }

        if (events.Result is not { } final)
        {
            return new ConnectorCall(null, new ConnectorFailure(ConnectorFailureKind.Unreachable, "Claude Code ended without its final event."), null);
        }

        return final.IsError
            ? new ConnectorCall(
                null,
                new ConnectorFailure(ConnectorFailureKind.Unreachable, $"Claude Code reported an error ({final.Subtype}): {Cut(final.Result ?? "")}"),
                final)
            : new ConnectorCall(events, null, final);
    }

    /// <summary>A tool's error, as a call that could not be reached.</summary>
    public ConnectorFailure ToolError(ClaudeCodeToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return new ConnectorFailure(
            ConnectorFailureKind.Unreachable,
            $"The tool {ShortName(call.Name)} answered an error: " + Cut(string.Join(" ", call.Result?.Texts ?? [])));
    }

    /// <summary>Enough of a text for a failure's detail.</summary>
    public static string Cut(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = text.Trim();
        return trimmed.Length <= DetailLength ? trimmed : trimmed[..DetailLength] + "…";
    }

    private string ShortName(string tool) =>
        tool.StartsWith(ServerPrefix + "__", StringComparison.Ordinal) ? tool[(ServerPrefix.Length + 2)..] : tool;

    // The flags of every call: the pinned model, no built-in tool, no setting source (settings and hooks stay out of loom's calls), a short system prompt of loom's own, nothing
    // that may ask, no session saved; with a deny list, the reads alone allowed and everything else the probe saw denied.
    // The connectors load with --setting-sources "".
    private string[] Flags(string? denied, int toolCallCount = 1)
    {
        List<string> flags =
        [
            "--model", _model, "--tools", "", "--setting-sources", "", "--system-prompt",
            toolCallCount == 1 ? SystemPrompt : BatchSystemPrompt, "--permission-mode", "dontAsk",
            "--no-session-persistence",
        ];
        if (_onlyTheConnector is not null)
        {
            flags.AddRange(["--settings", _onlyTheConnector]);
        }

        if (denied is not null)
        {
            flags.AddRange(["--allowedTools", string.Join(",", Reads)]);
            if (denied.Length > 0)
            {
                flags.AddRange(["--disallowedTools", denied]);
            }
        }

        return [.. flags];
    }

    // Every other server as a whole, a server still waiting for its sign-in included, then every tool the session offered
    // but the reads, one by one: the connector's other tools, its write tools among them, and the other servers' tools by
    // name as well. Naming every tool leaves only the reads in the init. A tool added after the probe is caught by the check of the call's init.
    private string DenyList(ClaudeCodeInit init)
    {
        var servers = init.McpServers.Select(s => s.ToolPrefix).Where(p => p != ServerPrefix).Distinct();
        var tools = init.Tools.Where(t => !Reads.Contains(t)).Distinct();
        return string.Join(",", servers.Concat(tools));
    }

    // Every read is offered.
    private bool Offered(ClaudeCodeInit init) => Reads.All(init.Tools.Contains);

    // Read-only means the reads and nothing else.
    private bool ReadOnly(ClaudeCodeInit init) => Offered(init) && init.Tools.All(Reads.Contains);

    // An init refused: a read missing is the connector not there; every read there with something more is the guard's own
    // refusal, not read-only.
    private ConnectorFailure Refusal(ClaudeCodeInit init) =>
        Offered(init)
            ? new ConnectorFailure(
                ConnectorFailureKind.NotReadOnly,
                "Claude Code offered tools that are not reads, so the call was stopped before the model's first turn: "
                + string.Join(", ", init.Tools.Where(t => !Reads.Contains(t))) + ". The deny list is built again at the next read.")
            : Missing(init);

    // A read missing. A connector still connecting when the init is printed is listed as "pending"
    // with none of its tools, and the next run offered them. That is a try that failed, counted towards the notice after
    // several in a row, not the connector gone, which is noticed at once.
    private ConnectorFailure Missing(ClaudeCodeInit init) =>
        init.McpServers.FirstOrDefault(s => s.ToolPrefix == ServerPrefix) is { Status: "pending" }
            ? new ConnectorFailure(
                ConnectorFailureKind.Unreachable,
                $"The {Server} connector was still connecting when Claude Code started (its status: pending). loom tries again at the next read.")
            : new ConnectorFailure(ConnectorFailureKind.NotAvailable, NotOffered(init));

    private string NotOffered(ClaudeCodeInit init)
    {
        var connector = init.McpServers.FirstOrDefault(s => s.ToolPrefix == ServerPrefix);
        if (connector is null)
        {
            return $"The {Server} connector is not among Claude Code's servers: sign in to Claude Code with the subscription and connect {Server}.";
        }

        // When the connector's sign-in expires, Claude Code lists it as "needs-auth" with only
        // its authenticate tool. Only the user can sign in again, on claude.ai.
        return connector.Status == "needs-auth"
            ? $"The {Server} connector needs to be signed in again: on claude.ai, open Settings, Connectors, {Server}, and connect it. loom tries again by itself."
            : $"The {Server} connector does not offer {string.Join(", ", Reads.Where(r => !init.Tools.Contains(r)).Select(ShortName))} "
                + $"(its status: {connector.Status}). Sign in to Claude Code with the subscription and connect {Server}.";
    }
}

/// <summary>Why a connector call gave nothing to read (those a connector can answer).</summary>
public enum ConnectorFailureKind
{
    /// <summary>Claude Code could not be started, timed out, or the call or a tool reported an error.</summary>
    Unreachable,

    /// <summary>The connector, or one of its reads, is not offered.</summary>
    NotAvailable,

    /// <summary>The call was stopped at its init because Claude Code offered a tool outside the reads.</summary>
    NotReadOnly,
}

/// <summary>Why a connector call gave nothing to read, and the detail for the user.</summary>
/// <param name="Kind">The kind of failure.</param>
/// <param name="Detail">What failed, in plain words; never a tool result's data.</param>
public sealed record ConnectorFailure(ConnectorFailureKind Kind, string Detail);

/// <summary>A connector call as <see cref="ReadOnlyConnector.Check"/> reads it.</summary>
/// <param name="Events">The events, when the call ran read-only to a successful end; null otherwise.</param>
/// <param name="Failure">Why there are no events; null when there are.</param>
/// <param name="Result">The call's final event whenever one came, failed or not, for its cost.</param>
public sealed record ConnectorCall(ClaudeCodeEvents? Events, ConnectorFailure? Failure, ClaudeCodeEnvelope? Result);
