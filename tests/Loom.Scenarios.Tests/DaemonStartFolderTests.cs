using System.Diagnostics;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The daemon's own executable, started as its user starts it: from any folder, on an account that may be new. The
/// daemon in memory cannot show this, since the test host gives it its folders.
/// </summary>
public sealed class DaemonStartFolderTests : IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_daemon_started_from_another_folder_reads_the_settings_shipped_beside_its_executable()
    {
        var elsewhere = Folder("elsewhere");

        var output = await StartAsync(elsewhere, new()
        {
            ["LOOM_CONFIG_DIR"] = Folder("config"),
            ["LOOM_DATA_DIR"] = Folder("data"),
        });

        Assert.Contains("loom started", output, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task On_an_account_without_the_per_user_folders_the_daemon_creates_them_in_the_home_folder()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows creates the per-user folders with the account; the Linux gate runs this.");
        }

        var elsewhere = Folder("elsewhere");
        var home = Folder("home");

        var output = await StartAsync(elsewhere, new() { ["HOME"] = home });

        Assert.Contains("loom started", output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(home, ".local", "share", "loom", "loom.db")), "the database is not in the home folder");
        Assert.True(File.Exists(Path.Combine(home, ".config", "loom", "secrets.json")), "the secrets file is not in the home folder");
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    private string Folder(string name) => Directory.CreateDirectory(_root.File(name)).FullName;

    // Starts the executable in the folder and returns what it printed, up to the line that says it started or to its exit,
    // then stops it. It reads no source: the sessions are switched off, the calendar and the chats are never read, and no
    // variable of whoever runs the tests reaches it.
    private static async Task<string> StartAsync(string workingFolder, Dictionary<string, string> environment)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Loom.Host.exe" : "Loom.Host"))
        {
            WorkingDirectory = workingFolder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "--Port=0", "--UserName=Dario Conti", "--Extraction:Provider=File", "--Sources:ClaudeCode:Enabled=false",
            "--Sources:Codex:Enabled=false", "--Calendar:ReadEveryMinutes=0", "--Chats:ReadEveryMinutes=0",
        })
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var name in start.Environment.Keys.Where(IsOfTheRunner).ToList())
        {
            start.Environment.Remove(name);
        }

        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        using var daemon = Process.Start(start)!;
        try
        {
            var errors = daemon.StandardError.ReadToEndAsync(limit.Token);
            var output = new List<string>();
            while (await daemon.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                output.Add(line);
                if (line.Contains("loom started", StringComparison.Ordinal))
                {
                    return string.Join('\n', output);
                }
            }

            return string.Join('\n', [.. output, await errors]);
        }
        finally
        {
            daemon.Kill(entireProcessTree: true);
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }

    private static bool IsOfTheRunner(string variable) =>
        variable.StartsWith("LOOM_", StringComparison.OrdinalIgnoreCase)
        || variable.StartsWith("XDG_", StringComparison.OrdinalIgnoreCase)
        || variable.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase);
}
