using System.Diagnostics;
using System.Text.Json;
using Loom.Cli;

namespace Loom.Contracts.Tests.Cli;

/// <summary>
/// The process wrapper every CLI call goes through, run against a real stand-in program
/// (<c>Loom.CliDouble</c>) started with <c>dotnet</c>, so the same tests hold on Windows and Linux.
/// </summary>
public class CliProcessTests
{
    private static readonly string Double = Path.Combine(AppContext.BaseDirectory, "Loom.CliDouble.dll");
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Every_argument_arrives_as_given_because_no_shell_parses_them()
    {
        string[] arguments =
        [
            "",
            "two words",
            "\"quoted\"",
            """{"type":"object","properties":{"a":{"type":"string"}}}""",
            "a & b | c ; d",
            "$(whoami) `id` %PATH% !x!",
            "trailing backslash\\",
            "Perché è già",
        ];

        var result = await RunAsync(["args", .. arguments]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(arguments, JsonSerializer.Deserialize<string[]>(result.StandardOutput));
    }

    [Fact]
    public async Task Standard_input_reaches_the_program_as_utf8_and_its_output_is_read_as_utf8()
    {
        const string text = "Riunione: Dario Conti scriverà l'ADR entro venerdì. 東京 ✓\nSecond line";

        var result = await RunAsync(["stdin"], standardInput: text);

        Assert.Equal(text, JsonSerializer.Deserialize<string>(result.StandardOutput));
    }

    [Fact]
    public async Task Removed_variables_are_not_inherited_by_name_or_by_prefix_and_others_are()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        string exact = "LOOMTEST_EXACT_" + suffix, prefixed = "LOOMTEST_PREFIX_" + suffix + "_A", kept = "LOOMTEST_KEPT_" + suffix;
        Environment.SetEnvironmentVariable(exact, "1");
        Environment.SetEnvironmentVariable(prefixed, "1");
        Environment.SetEnvironmentVariable(kept, "1");
        try
        {
            var result = await RunAsync(
                ["env", exact, prefixed, kept, "LOOMTEST_ADDED"],
                removed: [exact, "loomtest_prefix_" + suffix.ToLowerInvariant() + "*"],
                added: new Dictionary<string, string> { ["LOOMTEST_ADDED"] = "yes" });

            var seen = JsonSerializer.Deserialize<Dictionary<string, string?>>(result.StandardOutput)!;
            Assert.Null(seen[exact]);
            Assert.Null(seen[prefixed]);
            Assert.Equal("1", seen[kept]);
            Assert.Equal("yes", seen["LOOMTEST_ADDED"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(exact, null);
            Environment.SetEnvironmentVariable(prefixed, null);
            Environment.SetEnvironmentVariable(kept, null);
        }
    }

    [Fact]
    public async Task The_program_runs_in_an_empty_folder_that_is_gone_afterwards()
    {
        var result = await RunAsync(["cwd"]);

        using var seen = JsonDocument.Parse(result.StandardOutput);
        var cwd = seen.RootElement.GetProperty("cwd").GetString()!;
        Assert.Equal(0, seen.RootElement.GetProperty("entries").GetInt32());
        Assert.NotEqual(Path.GetFullPath(Directory.GetCurrentDirectory()), Path.GetFullPath(cwd));
        Assert.False(Directory.Exists(cwd));
    }

    [Fact]
    public async Task The_exit_code_and_standard_error_are_reported()
    {
        var result = await RunAsync(["exit", "3", "plan limit reached"]);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("plan limit reached", result.StandardError);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task A_program_that_does_not_end_in_time_is_killed_with_the_processes_it_started()
    {
        var watch = Stopwatch.StartNew();

        var result = await RunAsync(["hang-with-child"], timeout: TimeSpan.FromSeconds(3));

        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"the timeout took {watch.Elapsed} to act");
        AssertGone(JsonSerializer.Deserialize<int>(result.StandardOutput));
    }

    [Fact]
    public async Task Cancelling_kills_the_program_and_throws()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CliProcess().RunAsync(Invocation(["hang"], null, [], new Dictionary<string, string>(), Generous), cancel.Token));
    }

    [Fact]
    public async Task A_line_the_caller_stops_at_kills_the_program_at_once_and_the_output_ends_with_that_line()
    {
        var watch = Stopwatch.StartNew();
        var invocation = Invocation(["lines", "first", "stop here", "never read"], null, [], new Dictionary<string, string>(), Generous)
            with { StopAtLine = line => line == "stop here" };

        var result = await new CliProcess().RunAsync(invocation, TestContext.Current.CancellationToken);

        Assert.True(result.Stopped);
        Assert.False(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.Equal(["first", "stop here"], result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"the stop took {watch.Elapsed} to act");
    }

    [Fact]
    public async Task A_program_whose_lines_the_caller_never_stops_at_runs_to_its_end()
    {
        var invocation = Invocation(["args", "a", "b"], null, [], new Dictionary<string, string>(), Generous) with { StopAtLine = _ => false };

        var result = await new CliProcess().RunAsync(invocation, TestContext.Current.CancellationToken);

        Assert.False(result.Stopped);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["a", "b"], JsonSerializer.Deserialize<string[]>(result.StandardOutput)!);
    }

    // A program that stops reading its standard input while the prompt is still being
    // written is killed with the processes it started, at once, and its result is that of a program that ended, which the
    // callers answer as a call that failed; no way out of the call leaves it running beside the next one.
    [Fact]
    public async Task A_program_that_stops_reading_its_input_early_is_killed_with_its_child_and_its_result_is_that_of_a_program_that_ended()
    {
        var watch = Stopwatch.StartNew();

        // Far more than a pipe holds, so that the write is still under way when the program closes its input.
        var result = await RunAsync(["close-stdin-with-child"], standardInput: new string('x', 4 * 1024 * 1024));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"the call took {watch.Elapsed} to return");
        Assert.False(result.TimedOut);
        Assert.False(result.Stopped);
        Assert.NotNull(result.ExitCode);
        Assert.NotEqual(0, result.ExitCode);
        var started = JsonSerializer.Deserialize<int[]>(result.StandardOutput)!;
        Assert.Equal(2, started.Length);
        AssertGone(started[0]);
        AssertGone(started[1]);
    }

    private static Task<CliResult> RunAsync(
        string[] arguments,
        string? standardInput = null,
        string[]? removed = null,
        Dictionary<string, string>? added = null,
        TimeSpan? timeout = null) =>
        new CliProcess().RunAsync(
            Invocation(arguments, standardInput, removed ?? [], added ?? new Dictionary<string, string>(), timeout ?? Generous),
            TestContext.Current.CancellationToken);

    private static CliInvocation Invocation(
        string[] arguments, string? standardInput, string[] removed, Dictionary<string, string> added, TimeSpan timeout) =>
        new("dotnet", [Double, .. arguments], standardInput, removed, added, timeout);

    // The child may take a moment to be reaped after the kill; a bounded wait, never a sleep.
    private static void AssertGone(int processId)
    {
        var gone = SpinWait.SpinUntil(
            () =>
            {
                try
                {
                    using var process = Process.GetProcessById(processId);
                    return process.HasExited;
                }
                catch (ArgumentException)
                {
                    return true;
                }
            },
            TimeSpan.FromSeconds(10));
        Assert.True(gone, $"process {processId}, started by the program, is still running");
    }
}
