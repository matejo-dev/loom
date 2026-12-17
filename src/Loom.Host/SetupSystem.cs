using System.Diagnostics;
using Loom.Cli;

namespace Loom.Host;

/// <summary>
/// The system as <see cref="LoomSetup"/> touches it: which one it is, where the program and the user's home are, and
/// the few things setup does outside loom's own files. One place, so that the steps are tested without a registry, a
/// systemd or a Claude Code.
/// </summary>
public interface ISetupSystem
{
    /// <summary>True on Windows, where the tray is loom's surface; false where the systemd user service is.</summary>
    bool Windows { get; }

    /// <summary>True when a person can be asked: standard input is a terminal.</summary>
    bool Interactive { get; }

    /// <summary>The folder of the daemon's executable.</summary>
    string ProgramFolder { get; }

    /// <summary>The user's home folder.</summary>
    string Home { get; }

    /// <summary>Runs a program to its end, with no shell.</summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The program is not there to start.</exception>
    Task<CliResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    /// <summary>Starts a program and leaves it running.</summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The program cannot start.</exception>
    void Launch(string program);

    /// <summary>Makes <paramref name="link"/> a symbolic link to <paramref name="target"/>, in place of the one there.</summary>
    /// <exception cref="IOException">Something that is not a link is there, or the link cannot be made.</exception>
    void Link(string link, string target);

    /// <summary><c>Loom.Host open</c> with the configuration <paramref name="settings"/> give: 0 when the browser was asked to open the panel.</summary>
    Task<int> OpenPanelAsync(IReadOnlyList<string> settings, TextWriter error, CancellationToken cancellationToken);

    /// <summary>Waits <paramref name="time"/>.</summary>
    Task WaitAsync(TimeSpan time, CancellationToken cancellationToken);
}

/// <summary>The real system.</summary>
public sealed class SetupSystem : ISetupSystem
{
    // A registry write, a systemctl call, a claude mcp call: none of them takes long when it works.
    private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(60);

    private readonly CliProcess _process = new();

    private SetupSystem(bool windows, bool interactive, string programFolder, string home) =>
        (Windows, Interactive, ProgramFolder, Home) = (windows, interactive, programFolder, home);

    public bool Windows { get; }

    public bool Interactive { get; }

    public string ProgramFolder { get; }

    public string Home { get; }

    /// <summary>The system this process runs on.</summary>
    public static SetupSystem Current() => new(
        OperatingSystem.IsWindows(),
        !Console.IsInputRedirected,
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify));

    // Nothing removed from the environment: Claude Code must find the configuration the user's own sessions read.
    public Task<CliResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        _process.RunAsync(new CliInvocation(program, arguments, null, [], new Dictionary<string, string>(), RunTimeout), cancellationToken);

    public void Launch(string program)
    {
        // From its own folder, as a double click starts it, and with no handle of this process kept open.
        using var started = Process.Start(new ProcessStartInfo(program) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(program) });
    }

    public void Link(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var there = new FileInfo(link);
        if (there.LinkTarget is not null)
        {
            there.Delete();
        }
        else if (there.Exists || Directory.Exists(link))
        {
            throw new IOException($"{link} exists and is not a link; it was left as it is.");
        }

        File.CreateSymbolicLink(link, target);
    }

    public async Task<int> OpenPanelAsync(IReadOnlyList<string> settings, TextWriter error, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        return await new PanelOpener(http, PanelOpener.OpenInBrowser)
            .OpenAsync(PanelOpener.Configuration([.. settings]), error, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task WaitAsync(TimeSpan time, CancellationToken cancellationToken) => Task.Delay(time, TimeProvider.System, cancellationToken);
}
