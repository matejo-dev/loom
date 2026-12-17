using System.Diagnostics;
using System.Text;

namespace Loom.Cli;

/// <summary>Runs a command-line program once and returns what it wrote (the Claude Code runner's rules).</summary>
public interface ICliProcess
{
    /// <exception cref="OperationCanceledException">The token was cancelled; the process tree was killed first.</exception>
    Task<CliResult> RunAsync(CliInvocation invocation, CancellationToken cancellationToken);
}

/// <param name="FileName">The program to start: a path, or a name looked up on <c>PATH</c>. Never a shell.</param>
/// <param name="Arguments">Passed one by one, each exactly as given: no shell parses them.</param>
/// <param name="StandardInput">Written to the program's standard input as UTF-8, which is then closed; null closes it at once.</param>
/// <param name="RemovedVariables">
/// Environment variables the program must not inherit. A name ending in <c>*</c> removes every variable that starts with
/// the rest of it, compared ordinally ignoring case, since Windows variable names ignore case.
/// </param>
/// <param name="AddedVariables">Environment variables set for the program only, after the removals.</param>
/// <param name="Timeout">After this long the program and every process it started are killed.</param>
/// <param name="StopAtLine">
/// Asked about each line of standard output as it arrives; when it answers true, the program and every process it started
/// are killed at once and the result says so. Null reads the output whole, at the end.
/// </param>
public sealed record CliInvocation(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? StandardInput,
    IReadOnlyList<string> RemovedVariables,
    IReadOnlyDictionary<string, string> AddedVariables,
    TimeSpan Timeout,
    Func<string, bool>? StopAtLine = null);

/// <param name="ExitCode">The exit code; null when the program was killed on timeout.</param>
/// <param name="StandardOutput">Everything written to standard output, decoded as UTF-8.</param>
/// <param name="StandardError">Everything written to standard error, decoded as UTF-8.</param>
/// <param name="TimedOut">True when the timeout elapsed and the process tree was killed.</param>
/// <param name="Stopped">
/// True when <see cref="CliInvocation.StopAtLine"/> answered true and the process tree was killed; the output then ends
/// with that line.
/// </param>
public sealed record CliResult(int? ExitCode, string StandardOutput, string StandardError, bool TimedOut, bool Stopped = false);

/// <summary>
/// The real process wrapper: <see cref="ProcessStartInfo.ArgumentList"/> and no shell, UTF-8 both ways, a new empty work
/// folder for every run, deleted afterwards, and the whole process tree killed if the call ends while it is still running.
/// </summary>
public sealed class CliProcess : ICliProcess
{
    // Without a byte order mark: a BOM written to standard input would reach the program as part of the prompt.
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    // After a kill, how long the output pipes may take to close. A process outside the tree that inherited them
    // would otherwise hold the read open forever.
    private static readonly TimeSpan DrainBound = TimeSpan.FromSeconds(10);

    public async Task<CliResult> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var workFolder = Path.Combine(Path.GetTempPath(), CliWorkFolder.NewName());
        Directory.CreateDirectory(workFolder);
        try
        {
            return await RunInAsync(invocation, workFolder, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteQuietly(workFolder);
        }
    }

    private static async Task<CliResult> RunInAsync(CliInvocation invocation, string workFolder, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = StartInfo(invocation, workFolder) };
        process.Start();

        try
        {
            // Not disposed: the output's reader may still signal it after this method returned, when a killed program's pipes
            // outlive the drain bound. It holds no timer, so there is nothing to release.
            var stop = new CancellationTokenSource();
            var output = invocation.StopAtLine is { } stopAt
                ? ReadWatchingAsync(process.StandardOutput, stopAt, stop)
                : process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeout = new CancellationTokenSource(invocation.Timeout);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token, stop.Token);
            try
            {
                await WriteInputAsync(process, invocation.StandardInput, either.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(either.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (either.IsCancellationRequested && ex is OperationCanceledException or IOException)
            {
                await EndAsync(process).ConfigureAwait(false);
                var (killedOutput, killedError) = await DrainAsync(output, error).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var stopped = stop.IsCancellationRequested;
                return new CliResult(null, killedOutput, killedError, TimedOut: !stopped, Stopped: stopped);
            }
            catch (IOException)
            {
                // The program stopped reading its prompt. End the whole call and report its exit and output.
                await EndAsync(process).ConfigureAwait(false);
            }

            var (standardOutput, standardError) = await DrainAsync(output, error).ConfigureAwait(false);
            return new CliResult(process.ExitCode, standardOutput, standardError, TimedOut: false);
        }
        finally
        {
            await EndAsync(process).ConfigureAwait(false);
        }
    }

    // Standard output line by line, each line asked about as it arrives; the first the caller stops at signals the stop,
    // which kills the program. Lines read after it are kept out, so the output ends with that line.
    private static async Task<string> ReadWatchingAsync(StreamReader reader, Func<string, bool> stopAt, CancellationTokenSource stop)
    {
        var text = new StringBuilder();
        while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
        {
            if (stop.IsCancellationRequested)
            {
                continue;
            }

            text.Append(line).Append('\n');
            if (stopAt(line))
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }
        }

        return text.ToString();
    }

    private static ProcessStartInfo StartInfo(CliInvocation invocation, string workFolder)
    {
        var info = new ProcessStartInfo(invocation.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workFolder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
        foreach (var argument in invocation.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var name in info.Environment.Keys.Where(name => IsRemoved(name, invocation.RemovedVariables)).ToList())
        {
            info.Environment.Remove(name);
        }

        foreach (var (name, value) in invocation.AddedVariables)
        {
            info.Environment[name] = value;
        }

        return info;
    }

    private static bool IsRemoved(string name, IReadOnlyList<string> removed) =>
        removed.Any(pattern => pattern.EndsWith('*')
            ? name.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase));

    private static async Task WriteInputAsync(Process process, string? standardInput, CancellationToken cancellationToken)
    {
        var input = process.StandardInput;
        if (standardInput is not null)
        {
            await input.WriteAsync(standardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
            await input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        input.Close();
    }

    private static async Task EndAsync(Process process)
    {
        if (process.HasExited)
        {
            return;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It ended on its own before the kill.
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<(string Output, string Error)> DrainAsync(Task<string> output, Task<string> error)
    {
        try
        {
            await Task.WhenAll(output, error).WaitAsync(DrainBound).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return (output.IsCompletedSuccessfully ? output.Result : "", error.IsCompletedSuccessfully ? error.Result : "");
        }

        return (await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    // A file a killed program left open can block the delete on Windows for a moment; the folder is empty and in the
    // temp folder, so a leftover is harmless.
    private static void DeleteQuietly(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
