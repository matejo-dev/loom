using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Loom.Cli;

namespace Loom.Contracts.Tests.ClaudeCode;

/// <summary>
/// A process that answers its runs with canned results, in order, the last one repeating; records the invocations; can
/// hold runs open; and stops a run at the first line of its output the invocation's <see cref="CliInvocation.StopAtLine"/>
/// answers true for, as the real wrapper does, so that nothing after that line is ever printed. At the end of a run that keeps
/// no session, the files of its saved tool results are gone, as Claude Code deletes them when it exits.
/// </summary>
internal sealed partial class FakeCliProcess(params CliResult[] results) : ICliProcess
{
    private readonly List<CliInvocation> _invocations = [];
    private int _running;

    public IReadOnlyList<CliInvocation> Invocations
    {
        get
        {
            lock (_invocations)
            {
                return [.. _invocations];
            }
        }
    }

    /// <summary>The most runs seen at the same time.</summary>
    public int MostAtOnce { get; private set; }

    /// <summary>When set, every run waits for it before answering.</summary>
    public TaskCompletionSource? Hold { get; set; }

    public static FakeCliProcess Printing(params string[] standardOutputs) =>
        new([.. standardOutputs.Select(output => new CliResult(0, output, "", TimedOut: false))]);

    public async Task<CliResult> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        CliResult result;
        lock (_invocations)
        {
            result = results[Math.Min(_invocations.Count, results.Length - 1)];
            _invocations.Add(invocation);
            MostAtOnce = Math.Max(MostAtOnce, ++_running);
        }

        try
        {
            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            return invocation.StopAtLine is { } stop ? StoppedAt(result, stop) : result;
        }
        finally
        {
            if (invocation.Arguments.Contains("--no-session-persistence"))
            {
                DeleteSaved(result.StandardOutput);
            }

            lock (_invocations)
            {
                _running--;
            }
        }
    }

    // The files the output names in a call folder of loom's; the call's project folder stays, as Claude Code leaves it.
    private static void DeleteSaved(string output)
    {
        foreach (var name in SavedTo().Matches(output).Select(m => m.Groups["path"].Value.Replace(@"\\", @"\", StringComparison.Ordinal)))
        {
            if (name.Contains("loom-cli-", StringComparison.Ordinal) && File.Exists(name))
            {
                File.Delete(name);
            }
        }
    }

    [GeneratedRegex(@"(?:Full output saved to:|Output has been saved to) *(?<path>.+?\.txt)")]
    private static partial Regex SavedTo();

    // The output up to and including the first line the caller stops at, killed there; the whole result when there is none.
    private static CliResult StoppedAt(CliResult result, Func<string, bool> stop)
    {
        var printed = new StringBuilder();
        foreach (var line in result.StandardOutput.Split('\n'))
        {
            if (line.Length == 0)
            {
                continue;
            }

            printed.Append(line).Append('\n');
            if (stop(line))
            {
                return new CliResult(null, printed.ToString(), result.StandardError, TimedOut: false, Stopped: true);
            }
        }

        return result;
    }
}

/// <summary>The recorded <c>claude -p</c> envelope (in the shape of CLI 2.1.96, ids and answer invented), and variants of it.</summary>
internal static class Envelope
{
    public static string Success() => Read().ToJsonString();

    /// <summary>The recorded envelope with some fields replaced; a null value removes the field.</summary>
    public static string With(params (string Field, JsonNode? Value)[] changes)
    {
        var envelope = Read();
        foreach (var (field, value) in changes)
        {
            if (value is null)
            {
                envelope.Remove(field);
            }
            else
            {
                envelope[field] = value;
            }
        }

        return envelope.ToJsonString();
    }

    /// <summary>The recorded envelope with these models in <c>modelUsage</c>.</summary>
    public static string WithModels(params string[] models)
    {
        var usage = new JsonObject();
        foreach (var model in models)
        {
            usage[model] = new JsonObject { ["inputTokens"] = 6, ["outputTokens"] = 876 };
        }

        return With(("modelUsage", usage));
    }

    private static JsonObject Read() =>
        JsonNode.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "ClaudeCode", "Fixtures", "claude-p-success.json"), Encoding.UTF8))!.AsObject();
}
