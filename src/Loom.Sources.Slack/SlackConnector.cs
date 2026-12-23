using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Sources.Slack;

/// <summary>The connector's settings.</summary>
/// <param name="Model">The model every call is pinned to: <c>Operations:ReadSlack:Model</c>, by default the calendar read's.</param>
/// <param name="ProjectsFolder">
/// Claude Code's projects folder, where it writes a tool result too large for the stream: loom reads such a file only from
/// the folder of its own call, and deletes it.
/// </param>
internal sealed record SlackConnectorOptions(string Model, string ProjectsFolder);

/// <summary>
/// Slack through Claude Code's Slack connector: <c>claude -p</c> calls in stream mode through the read-only connector every
/// connector read shares, its four read tools alone allowed and every other tool and server denied, its write tools among
/// them. One run per batch of reads, up to <see cref="CallsPerRun"/> tool calls each. Every argument is loom's, and each
/// run's calls are checked by code before any result is read: the tool asked, with exactly its arguments, each once,
/// nothing else. A result is read by code (<see cref="SlackFormat"/>), never from the model's answer.
/// </summary>
[SuppressMessage("Reliability", "CA1001", Justification = "The semaphore's wait handle is never used, so it holds nothing to dispose.")]
internal sealed class SlackConnector : ISlackReader
{
    /// <summary>The connector's name as claude.ai gives it.</summary>
    public const string Server = "Slack";

    /// <summary>The connector's URL pattern, by which Claude Code loads it alone.</summary>
    public const string ServerUrl = "https://mcp.slack.com/*";

    /// <summary>The prefix of the Slack connector's tools in Claude Code.</summary>
    public const string ServerPrefix = "mcp__claude_ai_Slack__";

    /// <summary>The tool that reads a channel's page.</summary>
    public const string ReadChannelTool = ServerPrefix + "slack_read_channel";

    /// <summary>The tool that reads a thread's page.</summary>
    public const string ReadThreadTool = ServerPrefix + "slack_read_thread";

    /// <summary>The tool that reads the user's profile.</summary>
    public const string ProfileTool = ServerPrefix + "slack_read_user_profile";

    /// <summary>The tool that lists the user's channels.</summary>
    public const string ChannelsTool = ServerPrefix + "slack_list_user_channels";

    /// <summary>The most tool calls one run makes.</summary>
    public const int CallsPerRun = 10;

    /// <summary>The most messages a channel page holds, the tool's largest.</summary>
    public const int ChannelPageSize = 100;

    /// <summary>The most messages a thread page holds.</summary>
    public const int ThreadPageSize = 200;

    private readonly ReadOnlyConnector _connector;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public SlackConnector(ClaudeCodeRunner runner, SlackConnectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(options);
        _connector = new ReadOnlyConnector(
            runner, options.Model, Server, [ReadChannelTool, ReadThreadTool, ProfileTool, ChannelsTool], options.ProjectsFolder, ServerUrl);
    }

    public async Task<SlackAnswer<SlackMe>> MeAsync(CancellationToken cancellationToken)
    {
        var answer = await AskAsync([new ToolRequest(ProfileTool, JsonSerializer.SerializeToElement(new { response_format = "detailed" }))], cancellationToken)
            .ConfigureAwait(false);
        return Read(answer, results => SlackFormat.Me(Ok(results[0])));
    }

    public async Task<SlackAnswer<IReadOnlyList<IReadOnlyList<SlackChannel>>>> ChannelsAsync(
        IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        var lists = new List<IReadOnlyList<SlackChannel>>();
        var calls = new List<ProviderCall>();
        foreach (var batch in names.Chunk(CallsPerRun))
        {
            var answer = await AskAsync(
                [.. batch.Select(name => new ToolRequest(ChannelsTool, JsonSerializer.SerializeToElement(
                    new { name_prefix = name, exclude_archived = true, types = "public_channel,private_channel", limit = 200 })))],
                cancellationToken).ConfigureAwait(false);
            var read = Read<IReadOnlyList<IReadOnlyList<SlackChannel>>>(answer, results => [.. results.Select(r => SlackFormat.Channels(Ok(r)))]);
            calls.AddRange(read.Calls);
            if (read.Value is null)
            {
                return new(null, read.Failure, calls);
            }

            lists.AddRange(read.Value);
        }

        return new(lists, null, calls);
    }

    public async Task<SlackAnswer<IReadOnlyList<SlackPage>>> ReadAsync(IReadOnlyList<SlackRead> reads, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reads);
        var pages = new List<SlackPage>();
        var calls = new List<ProviderCall>();
        foreach (var batch in reads.Chunk(CallsPerRun))
        {
            var answer = await AskAsync([.. batch.Select(Request)], cancellationToken).ConfigureAwait(false);
            var read = Read<IReadOnlyList<SlackPage>>(answer, results =>
                [.. results.Select((result, index) => result.Error is { } error
                    ? new SlackPage(batch[index], null, [], null, Refusal(batch[index], error))
                    : Page(batch[index], result.Text!))]);
            calls.AddRange(read.Calls);
            if (read.Value is null)
            {
                return new(null, read.Failure, calls);
            }

            pages.AddRange(read.Value);
        }

        return new(pages, null, calls);
    }

    // A thread's page loom cannot read fails that thread alone: the feed asks again for threads that may be deleted by then, and
    // no answer about one of them may stop the channels. A channel's page not read is a change of the connector's format.
    private static SlackPage Page(SlackRead read, string json)
    {
        try
        {
            return SlackFormat.Page(read, json);
        }
        catch (FormatException ex) when (read.Thread is not null)
        {
            return new SlackPage(read, null, [], null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, ex.Message));
        }
    }

    // Every argument the model might otherwise fill in is written.
    private static ToolRequest Request(SlackRead read)
    {
        var input = new Dictionary<string, object>(StringComparer.Ordinal) { ["channel_id"] = read.Channel };
        if (read.Thread is { } thread)
        {
            input["message_ts"] = thread.ToString();
            input["limit"] = ThreadPageSize;
        }
        else
        {
            input["limit"] = ChannelPageSize;
        }

        if (read.Oldest is { } oldest)
        {
            input["oldest"] = oldest.ToString();
        }

        if (read.Cursor is { } cursor)
        {
            input["cursor"] = cursor;
        }

        return new(read.Thread is null ? ReadChannelTool : ReadThreadTool, JsonSerializer.SerializeToElement(input));
    }

    // A read Slack refused, in words the user can act on; the tool's own words only when they are none loom knows.
    private static SourceFailure Refusal(SlackRead read, string error)
    {
        var what = read.Thread is { } thread ? $"the thread {thread} of channel {read.Channel}" : $"channel {read.Channel}";
        if (error.Contains("not_in_channel", StringComparison.Ordinal))
        {
            return new(SourceFailureKind.Credentials, $"You are not a member of {what}: join it in Slack, or remove it from Sources:Slack:Channels.");
        }

        return error.Contains("channel_not_found", StringComparison.Ordinal) || error.Contains("thread_not_found", StringComparison.Ordinal)
            ? new(SourceFailureKind.NotFound, $"Slack does not know {what}, or you cannot see it: check Sources:Slack:Channels.")
            : new(SourceFailureKind.Unreachable, $"Slack refused to read {what}: " + ReadOnlyConnector.Cut(error));
    }

    private static string Ok(Result result) => result.Text ?? throw new FormatException(
        "The Slack connector answered an error: " + ReadOnlyConnector.Cut(result.Error ?? ""));

    private static SlackAnswer<T> Read<T>(Asked answer, Func<Result[], T> read)
        where T : class
    {
        if (answer.Failure is { } failure)
        {
            return new(null, failure, answer.Calls);
        }

        try
        {
            return new(read(answer.Results!), null, answer.Calls);
        }
        catch (FormatException ex)
        {
            return new(null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, ex.Message), answer.Calls);
        }
    }

    private async Task<Asked> AskAsync(ToolRequest[] requests, CancellationToken cancellationToken)
    {
        // The probe, the call and its check share one deny list.
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await AskOnceAsync(requests, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    // The whole set of tool calls is checked before any result is read.
    private async Task<Asked> AskOnceAsync(ToolRequest[] requests, CancellationToken cancellationToken)
    {
        if (await _connector.EnsureProbedAsync(cancellationToken).ConfigureAwait(false) is { } probe)
        {
            return new(null, Failure(probe), []);
        }

        var prompt = string.Join("\n", requests.Select(request => $"Call {request.Tool} with exactly {request.Input.GetRawText()}."))
            + "\nWhen the requested calls are done, reply DONE.";
        var checkedCall = _connector.Check(await _connector.CallAsync(prompt, requests.Length, cancellationToken).ConfigureAwait(false));
        ProviderCall[] calls = checkedCall.Result is { } final ? [Cost(final)] : [];
        if (checkedCall.Failure is { } failure)
        {
            return new(null, Failure(failure), calls);
        }

        ClaudeCodeToolCall[] used;
        try
        {
            used = Matches(requests, checkedCall.Events!.ToolCalls);
        }
        catch (FormatException ex)
        {
            return new(null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, ex.Message), calls);
        }

        try
        {
            return _connector.Oversized.ReadBatch(
                used.Select(call => call.Result!.IsError ? [] : call.Result.Texts).ToArray(),
                results => new Asked(
                    [.. results.Select((texts, index) => used[index].Result!.IsError
                        ? new Result(null, string.Join(" ", used[index].Result!.Texts))
                        : new Result(string.Concat(texts), null))],
                    null,
                    calls),
                reason => new Asked(null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, reason), calls));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(null, new SourceFailure(SourceFailureKind.Unreachable, "A saved Slack tool result could not be read."), calls);
        }
    }

    private static ClaudeCodeToolCall[] Matches(ToolRequest[] expected, IReadOnlyList<ClaudeCodeToolCall> used)
    {
        if (used.Count != expected.Length || used.Any(call => call.Result is null))
        {
            throw new FormatException("Claude Code did not make exactly the requested Slack tool calls.");
        }

        var ordered = new ClaudeCodeToolCall[expected.Length];
        foreach (var call in used)
        {
            using var input = JsonDocument.Parse(call.Input);
            var index = Array.FindIndex(expected, wanted => string.Equals(call.Name, wanted.Tool, StringComparison.Ordinal)
                && JsonElement.DeepEquals(wanted.Input, input.RootElement));
            if (index < 0 || ordered[index] is not null)
            {
                throw new FormatException("Claude Code used unexpected or repeated arguments for a Slack tool.");
            }

            ordered[index] = call;
        }

        return ordered;
    }

    private static SourceFailure Failure(ConnectorFailure failure) => new(failure.Kind switch
    {
        ConnectorFailureKind.NotAvailable => SourceFailureKind.NotAvailable,
        ConnectorFailureKind.NotReadOnly => SourceFailureKind.NotReadOnly,
        _ => SourceFailureKind.Unreachable,
    }, failure.Detail);

    // Claude Code reports the plan's cost as its API equivalent.
    private static ProviderCall Cost(ClaudeCodeEnvelope result) => new(
        "ClaudeSubscription", ProviderBilling.Plan, result.IsError ? ExtractionStatus.Unavailable : ExtractionStatus.Ok,
        result.Models.Count == 0 ? null : string.Join(", ", result.Models), result.Usage?.InputTokens,
        result.Usage?.CacheReadTokens, result.Usage?.CacheWriteTokens, result.Usage?.OutputTokens, result.Usage?.CostUsd);

    private sealed record ToolRequest(string Tool, JsonElement Input);

    // One tool call's result: its text, or the error the tool answered.
    private sealed record Result(string? Text, string? Error);

    private sealed record Asked(Result[]? Results, SourceFailure? Failure, ProviderCall[] Calls);
}
