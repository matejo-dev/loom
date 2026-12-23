using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Store.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Loom.Host;

/// <summary>
/// <c>Loom.Host setup</c>: the steps of an installation that <c>docs/install.md</c> used to ask for by hand, in one
/// command that can be run again. In order: the settings without which the daemon does not start (the user's name) or
/// does nothing useful (the extraction provider), saved as the panel's Settings saves them
/// (<see cref="PanelSettings.ChangeAsync"/>), so that a valid setting has one rule; the start at login; loom's
/// registration in Claude Code; the start, and the panel. Every step prints one line: what it did, skipped or could not
/// do.
/// </summary>
/// <remarks>
/// The settings are changed only while no daemon runs, under the daemon's own instance lock: a running loom is set up
/// already, and its settings are the tab's to change. Everything that touches the system goes through
/// <see cref="ISetupSystem"/>.
/// </remarks>
public sealed class LoomSetup(ISetupSystem system, TimeProvider time)
{
    /// <summary>The name loom has in Claude Code, and of its value in the Windows <c>Run</c> key's sibling, the tray.</summary>
    public const string McpName = "loom";

    /// <summary>The value of the tray in the user's <c>Run</c> key.</summary>
    public const string RunValue = "loom-tray";

    /// <summary>The user's <c>Run</c> key, as <c>reg.exe</c> names it.</summary>
    public const string RunKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";

    // How long the panel is waited for after the start: the daemon opens its store and binds its port first.
    private const int OpenAttempts = 30;
    private static readonly TimeSpan BetweenAttempts = TimeSpan.FromSeconds(1);

    /// <summary>The verb as the executable runs it.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        if (SetupArguments.Parse(args, Console.Error) is not { } arguments)
        {
            return LoomVerbs.UsageExitCode;
        }

        return await new LoomSetup(SetupSystem.Current(), TimeProvider.System)
            .RunAsync(arguments, Console.In, Console.Out, Console.Error, CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the steps <paramref name="arguments"/> ask for: 0 when none failed, 1 when one did, 2 when a setting is
    /// missing and cannot be asked for. A step skipped (no systemd, no Claude Code) is not a failure.
    /// </summary>
    public async Task<int> RunAsync(SetupArguments arguments, TextReader input, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        var configuration = PanelOpener.Manager([.. arguments.Settings]);
        var paths = LoomPaths.Resolve(configuration);

        var (settings, running, first) = await SettingsAsync(configuration, paths, arguments, input, output, error, cancellationToken).ConfigureAwait(false);
        if (settings != 0)
        {
            return settings;
        }

        var failed = false;
        var service = false;
        if (arguments.Autostart is not false)
        {
            // Asked for, or a first setup: set up. Otherwise the user's choice is kept, whatever it was.
            (var ok, service) = arguments.Autostart is true || first
                ? await AutostartAsync(output, cancellationToken).ConfigureAwait(false)
                : await KeepAutostartAsync(output, cancellationToken).ConfigureAwait(false);
            failed |= !ok;
        }

        if (arguments.Claude)
        {
            failed |= !await ClaudeCodeAsync(configuration, paths, output, cancellationToken).ConfigureAwait(false);
        }

        if (arguments.Start)
        {
            failed |= !await StartAsync(arguments, running, service, output, cancellationToken).ConfigureAwait(false);
        }

        return failed ? 1 : 0;
    }

    // The settings: 0, whether a daemon runs and whether this is a first setup; or the exit code that ends the setup.
    private async Task<(int Exit, bool Running, bool First)> SettingsAsync(
        ConfigurationManager configuration, LoomPaths paths, SetupArguments arguments, TextReader input, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        using var alone = SingleInstanceLock.TryAcquire(paths.LockFile);
        if (alone is null)
        {
            if (arguments.Name is not null || arguments.Provider is not null)
            {
                await error.WriteLineAsync(
                    "loom is running, so its settings are the panel's to change: open Settings at the top of the panel, or quit loom and run setup again. Nothing was done.")
                    .ConfigureAwait(false);
                return (1, true, false);
            }

            await output.WriteLineAsync("Settings: loom is running, so it is set up; they are left as they are.").ConfigureAwait(false);
            return (0, true, false);
        }

        SettingTable table;
        SettingsOrigin origin;
        try
        {
            (_, table, origin) = StoredSettings.Start(configuration, paths, SqliteStore.Open(paths.DatabaseFile), time);
        }
        catch (StoreOpenException ex)
        {
            await error.WriteLineAsync($"loom cannot be set up: {ex.Message}").ConfigureAwait(false);
            return (1, false, false);
        }

        using var panel = new PanelSettings(configuration, paths, time, origin, table, NullLogger<PanelSettings>.Instance);

        // A first setup is one where the user never gave a name: in loom's settings or a LOOM_ variable, not a value of
        // a layer those override, such as the command line. The provider is asked for then, unless the user has chosen one already: the one shipped as the default needs an
        // endpoint and a key, so on a first setup it is nobody's choice.
        var layers = new ConfigurationLayers(configuration, paths);
        var first = layers.SourceOf("UserName").Source == SettingSource.Default || string.IsNullOrWhiteSpace(configuration["UserName"]);
        var chosen = layers.SourceOf("Extraction:Provider").Source != SettingSource.Default;
        var choices = ExtractionChoices.Of(configuration);

        var name = arguments.Name;
        var provider = arguments.Provider;
        if (first && name is null)
        {
            if (!system.Interactive)
            {
                await error.WriteLineAsync("loom setup needs your name, as it appears in your sources: pass --name \"<your name>\".").ConfigureAwait(false);
                return (LoomVerbs.UsageExitCode, false, false);
            }

            name = await AskNameAsync(input, output).ConfigureAwait(false);
            if (name is null)
            {
                await error.WriteLineAsync("loom setup needs your name; nothing was done.").ConfigureAwait(false);
                return (LoomVerbs.UsageExitCode, false, false);
            }
        }

        if (first && !chosen && provider is null)
        {
            if (!system.Interactive)
            {
                await error.WriteLineAsync(
                    $"loom setup needs the extraction provider: pass --provider with one of {string.Join(", ", choices.Select(c => c.Value))}.")
                    .ConfigureAwait(false);
                return (LoomVerbs.UsageExitCode, false, false);
            }

            provider = await AskProviderAsync(choices, input, output).ConfigureAwait(false);
        }

        // The provider as loom spells it, whatever the case it was typed in; an unknown one is refused below, with the reason.
        provider = provider is null ? null : choices.FirstOrDefault(c => string.Equals(c.Value, provider.Trim(), StringComparison.OrdinalIgnoreCase))?.Value ?? provider.Trim();

        Dictionary<string, JsonNode?> values = new(StringComparer.Ordinal);
        if (name is not null)
        {
            values["UserName"] = JsonValue.Create(name.Trim());
        }

        if (provider is not null)
        {
            values["Extraction:Provider"] = JsonValue.Create(provider);
        }

        if (values.Count == 0)
        {
            await output.WriteLineAsync("Settings: set already; they are left as they are.").ConfigureAwait(false);
            return (0, false, false);
        }

        var change = await panel.ChangeAsync(values, cancellationToken).ConfigureAwait(false);
        if (change.Page is null)
        {
            await error.WriteLineAsync("loom setup could not save the settings; nothing was done:").ConfigureAwait(false);
            foreach (var reason in change.Reasons)
            {
                await error.WriteLineAsync($"  {reason.Reason}").ConfigureAwait(false);
            }

            return (1, false, false);
        }

        var saved = (name, provider) switch
        {
            ({ } n, { } p) => $"your name ({n.Trim()}) and the provider ({p})",
            ({ } n, null) => $"your name ({n.Trim()})",
            _ => $"the provider ({provider})",
        };
        await output.WriteLineAsync($"Settings: saved {saved}.").ConfigureAwait(false);
        if (provider is not null && !string.Equals(provider, ExtractionSettings.ClaudeSubscription, StringComparison.Ordinal))
        {
            await output.WriteLineAsync("  This provider needs its key in secrets.json: see https://github.com/matejo-dev/loom/blob/main/docs/configuration.md#keys-and-tokens").ConfigureAwait(false);
        }

        return (0, false, first);
    }

    private static async Task<string?> AskNameAsync(TextReader input, TextWriter output)
    {
        await output.WriteAsync("Your name, as it appears in your sources (for example \"Dario Conti\"): ").ConfigureAwait(false);
        var line = await input.ReadLineAsync().ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(line) ? null : line.Trim();
    }

    // The provider by its number in the list or by its name; an empty answer takes the Claude subscription, which needs no
    // key, when it is in the list.
    private static async Task<string> AskProviderAsync(IReadOnlyList<SettingChoice> choices, TextReader input, TextWriter output)
    {
        var preferred = Math.Max(0, choices.ToList().FindIndex(c => string.Equals(c.Value, ExtractionSettings.ClaudeSubscription, StringComparison.Ordinal)));
        await output.WriteLineAsync("Where loom has the texts it reads analysed:").ConfigureAwait(false);
        for (var index = 0; index < choices.Count; index++)
        {
            await output.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture, $"  {index + 1}. {choices[index].Label} ({choices[index].Value}): {choices[index].Detail}")).ConfigureAwait(false);
        }

        await output.WriteAsync(string.Create(CultureInfo.InvariantCulture, $"Provider [{preferred + 1}]: ")).ConfigureAwait(false);
        var line = (await input.ReadLineAsync().ConfigureAwait(false))?.Trim();
        if (string.IsNullOrEmpty(line))
        {
            return choices[preferred].Value;
        }

        return int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= choices.Count
            ? choices[number - 1].Value
            : line;
    }

    // The start at login: whether nothing failed, and whether the systemd service is there to be started.
    private async Task<(bool Ok, bool Service)> AutostartAsync(TextWriter output, CancellationToken cancellationToken)
    {
        if (system.Windows)
        {
            var tray = TrayPath();
            if (!File.Exists(tray))
            {
                await output.WriteLineAsync($"Start at login: skipped, there is no tray at {tray} (a build from source has none beside it).").ConfigureAwait(false);
                return (true, false);
            }

            // The value is the quoted path, as Windows wants a path with spaces in the Run key.
            var added = await RunAsync("reg", ["add", RunKey, "/v", RunValue, "/t", "REG_SZ", "/d", $"\"{tray}\"", "/f"], cancellationToken).ConfigureAwait(false);
            if (added is { ExitCode: 0 })
            {
                await output.WriteLineAsync("Start at login: the tray starts when you log in (your Run key).").ConfigureAwait(false);
                return (true, false);
            }

            await output.WriteLineAsync($"Start at login: FAILED, the Run key was not written ({Why(added)}).").ConfigureAwait(false);
            return (false, false);
        }

        if (await LinkAsync(output).ConfigureAwait(false) is not { } link)
        {
            return (false, false);
        }

        await DesktopEntryAsync(link, cancellationToken).ConfigureAwait(false);

        if (!await WriteUnitAsync(cancellationToken).ConfigureAwait(false))
        {
            await output.WriteLineAsync($"Start at login: {link} links to the program; no service, since loom.service is not beside it (a build from source).").ConfigureAwait(false);
            return (true, false);
        }

        var reloaded = await RunAsync("systemctl", ["--user", "daemon-reload"], cancellationToken).ConfigureAwait(false);
        var enabled = reloaded is { ExitCode: 0 } ? await RunAsync("systemctl", ["--user", "enable", "loom"], cancellationToken).ConfigureAwait(false) : reloaded;
        if (enabled is { ExitCode: 0 })
        {
            await output.WriteLineAsync($"Start at login: {link} links to the program, and the service loom starts it when you log in (systemctl --user).").ConfigureAwait(false);
            return (true, true);
        }

        await output.WriteLineAsync(
            $"Start at login: {link} links to the program; the service is skipped, systemd does not answer for your user ({Why(enabled)}). Start loom by running it in a terminal.")
            .ConfigureAwait(false);
        return (true, false);
    }

    /// <summary>
    /// The start at login on a later run, without <c>--autostart</c>: left as the user has it. On Linux the link is made
    /// again, and a service that is installed gets the unit of this package and is reloaded, so that it starts this
    /// program; whether it starts at login is not touched. Whether nothing failed, and whether the service is there.
    /// </summary>
    private async Task<(bool Ok, bool Service)> KeepAutostartAsync(TextWriter output, CancellationToken cancellationToken)
    {
        if (system.Windows)
        {
            await output.WriteLineAsync("Start at login: left as it is; setup --autostart makes the tray start when you log in.").ConfigureAwait(false);
            return (true, false);
        }

        if (await LinkAsync(output).ConfigureAwait(false) is not { } link)
        {
            return (false, false);
        }

        // An entry among the applications that is there is kept pointing at the program; one that is not stays away.
        if (File.Exists(Path.Combine(system.Home, ".local", "share", "applications", "loom.desktop")))
        {
            await DesktopEntryAsync(link, cancellationToken).ConfigureAwait(false);
        }

        if (!File.Exists(UnitPath()))
        {
            await output.WriteLineAsync($"Start at login: {link} links to the program; left as it is, with no service: setup --autostart installs it.")
                .ConfigureAwait(false);
            return (true, false);
        }

        if (!await WriteUnitAsync(cancellationToken).ConfigureAwait(false))
        {
            await output.WriteLineAsync($"Start at login: {link} links to the program; the service is left as it is, since loom.service is not beside it.")
                .ConfigureAwait(false);
            return (true, true);
        }

        var reloaded = await RunAsync("systemctl", ["--user", "daemon-reload"], cancellationToken).ConfigureAwait(false);
        if (reloaded is { ExitCode: 0 })
        {
            await output.WriteLineAsync(
                $"Start at login: {link} links to the program; the service loom has this package's unit, and whether it starts when you log in is left as it is.")
                .ConfigureAwait(false);
            return (true, true);
        }

        await output.WriteLineAsync(
            $"Start at login: {link} links to the program; the service's unit is updated, but systemd does not answer for your user ({Why(reloaded)}).")
            .ConfigureAwait(false);
        return (true, false);
    }

    // ~/.local/bin/loom made a link to the program; its path, or null when it could not be made, with the line that says so.
    private async Task<string?> LinkAsync(TextWriter output)
    {
        var link = Path.Combine(system.Home, ".local", "bin", "loom");
        try
        {
            system.Link(link, ProgramPath());
            return link;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await output.WriteLineAsync($"Start at login: FAILED, {link} could not be linked to the program ({ex.Message}).").ConfigureAwait(false);
            return null;
        }
    }

    // The user's unit written from the one shipped beside the program; false when the package has none (a build from source).
    private async Task<bool> WriteUnitAsync(CancellationToken cancellationToken)
    {
        var shipped = Path.Combine(system.ProgramFolder, "loom.service");
        if (!File.Exists(shipped))
        {
            return false;
        }

        var unit = UnitPath();
        Directory.CreateDirectory(Path.GetDirectoryName(unit)!);
        var text = ServiceUnit(await File.ReadAllTextAsync(shipped, Encoding.UTF8, cancellationToken).ConfigureAwait(false), ProgramPath());
        await File.WriteAllTextAsync(unit, text, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private string ProgramPath() => Path.Combine(system.ProgramFolder, "Loom.Host");

    private string UnitPath() => Path.Combine(system.Home, ".config", "systemd", "user", "loom.service");

    /// <summary>
    /// The unit to install from the one shipped in the package: as it is when the program is where the unit says,
    /// <c>~/.local/lib/loom</c>; else with <c>ExecStart</c> naming <paramref name="program"/>, quoted, its <c>%</c> doubled
    /// as systemd wants a literal one.
    /// </summary>
    public string ServiceUnit(string shipped, string program)
    {
        ArgumentNullException.ThrowIfNull(shipped);
        ArgumentNullException.ThrowIfNull(program);
        if (string.Equals(program, Path.Combine(system.Home, ".local", "lib", "loom", "Loom.Host"), StringComparison.Ordinal))
        {
            return shipped;
        }

        var lines = shipped.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            if (lines[index].StartsWith("ExecStart=", StringComparison.Ordinal))
            {
                lines[index] = $"ExecStart=\"{program.Replace("%", "%%", StringComparison.Ordinal)}\"" + (lines[index].EndsWith('\r') ? "\r" : "");
            }
        }

        return string.Join('\n', lines);
    }

    // loom among the applications, when the package's entry and icon are beside the program: best effort, never a failure.
    private async Task DesktopEntryAsync(string link, CancellationToken cancellationToken)
    {
        var entry = Path.Combine(system.ProgramFolder, "loom.desktop");
        var icon = Path.Combine(system.ProgramFolder, "loom.png");
        if (!File.Exists(entry) || !File.Exists(icon))
        {
            return;
        }

        try
        {
            var applications = Path.Combine(system.Home, ".local", "share", "applications");
            var icons = Path.Combine(system.Home, ".local", "share", "icons", "hicolor", "128x128", "apps");
            Directory.CreateDirectory(applications);
            Directory.CreateDirectory(icons);
            var text = await File.ReadAllTextAsync(entry, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                Path.Combine(applications, "loom.desktop"), text.Replace("Exec=loom ", $"Exec={link} ", StringComparison.Ordinal), new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);
            File.Copy(icon, Path.Combine(icons, "loom.png"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The applications' list is a convenience: loom works without it.
        }
    }

    // loom in Claude Code, for the user: the entry is replaced, so that a token or a port that changed is taken.
    private async Task<bool> ClaudeCodeAsync(ConfigurationManager configuration, LoomPaths paths, TextWriter output, CancellationToken cancellationToken)
    {
        var token = LocalApiToken.LoadOrCreate(paths.SecretsFile);
        var address = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{LoomConfiguration.Port(configuration)}/mcp");
        var cli = ClaudeCodeCli.FromSetting(configuration["ClaudeCode:Cli"]);

        var removed = await RunAsync(cli.FileName, [.. cli.LeadingArguments, "mcp", "remove", "--scope", "user", McpName], cancellationToken).ConfigureAwait(false);
        if (removed is null)
        {
            await output.WriteLineAsync(
                "Claude Code: skipped, it was not found. Install it, or set ClaudeCode:Cli in loom.json to where it is, and run setup again.")
                .ConfigureAwait(false);
            return true;
        }

        // The name and the address before the header: the header's option takes every argument after it.
        var added = await RunAsync(
            cli.FileName,
            [.. cli.LeadingArguments, "mcp", "add", "--transport", "http", "--scope", "user", McpName, address, "--header", $"Authorization: Bearer {token}"],
            cancellationToken).ConfigureAwait(false);
        if (added is { ExitCode: 0 })
        {
            await output.WriteLineAsync($"Claude Code: loom is registered for your user at {address} (claude mcp add, scope user). Start a new session to see its tools.")
                .ConfigureAwait(false);
            return true;
        }

        await output.WriteLineAsync($"Claude Code: FAILED, claude mcp add did not register loom ({Why(added).Replace(token, "<token>", StringComparison.Ordinal)}).")
            .ConfigureAwait(false);
        return false;
    }

    // The start, then the panel. A daemon found running is left running.
    private async Task<bool> StartAsync(SetupArguments arguments, bool running, bool service, TextWriter output, CancellationToken cancellationToken)
    {
        if (running)
        {
            await output.WriteLineAsync("Start: loom is running already.").ConfigureAwait(false);
        }
        else if (system.Windows)
        {
            var tray = TrayPath();
            if (!File.Exists(tray))
            {
                await output.WriteLineAsync("Start: skipped, there is no tray to start. Run Loom.Host, then Loom.Host open.").ConfigureAwait(false);
                return true;
            }

            try
            {
                system.Launch(tray);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                await output.WriteLineAsync($"Start: FAILED, the tray did not start ({ex.Message}).").ConfigureAwait(false);
                return false;
            }

            await output.WriteLineAsync("Start: loom is started; its icon is in the notification area.").ConfigureAwait(false);
        }
        else if (service)
        {
            var started = await RunAsync("systemctl", ["--user", "restart", "loom"], cancellationToken).ConfigureAwait(false);
            if (started is not { ExitCode: 0 })
            {
                await output.WriteLineAsync($"Start: FAILED, the service did not start ({Why(started)}). Its log: journalctl --user -u loom").ConfigureAwait(false);
                return false;
            }

            await output.WriteLineAsync("Start: loom is started as the service loom.").ConfigureAwait(false);
        }
        else
        {
            await output.WriteLineAsync("Start: skipped, there is no service to start. Run loom in a terminal, then loom open in another.").ConfigureAwait(false);
            return true;
        }

        // The panel, as soon as the daemon answers. Its configuration is read at each try: the token may be written by the
        // daemon that is starting.
        using var last = new StringWriter(CultureInfo.InvariantCulture);
        for (var attempt = 0; attempt < OpenAttempts; attempt++)
        {
            last.GetStringBuilder().Clear();
            if (await system.OpenPanelAsync(arguments.Settings, last, cancellationToken).ConfigureAwait(false) == 0)
            {
                await output.WriteLineAsync("Panel: opened in your browser.").ConfigureAwait(false);
                return true;
            }

            await system.WaitAsync(BetweenAttempts, cancellationToken).ConfigureAwait(false);
        }

        await output.WriteLineAsync($"Panel: not opened ({last.ToString().Trim()}). Open it with: loom open").ConfigureAwait(false);
        return true;
    }

    // The tray of the package: the folder loom-tray beside the daemon's own, as the package unpacks them.
    private string TrayPath() => Path.GetFullPath(Path.Combine(system.ProgramFolder, "..", "loom-tray", "loom-tray.exe"));

    // A program's run, or null when the program is not there to start.
    private async Task<CliResult?> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await system.RunAsync(program, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    // Why a run did not do its work, in one line.
    private static string Why(CliResult? result)
    {
        if (result is null)
        {
            return "the program was not found";
        }

        if (result.TimedOut)
        {
            return "it did not answer in time";
        }

        var said = (result.StandardError.Trim() is { Length: > 0 } error ? error : result.StandardOutput.Trim()).ReplaceLineEndings(" ");
        return string.Create(CultureInfo.InvariantCulture, $"exit {result.ExitCode}{(said.Length > 0 ? ": " + said[..Math.Min(said.Length, 300)] : "")}");
    }
}

/// <summary>What <c>Loom.Host setup</c> was asked.</summary>
/// <param name="Name">The user's name to save; null to keep the one set, or to ask for it when none is.</param>
/// <param name="Provider">The extraction provider to save; null likewise.</param>
/// <param name="Autostart">
/// True with <c>--autostart</c>, false with <c>--no-autostart</c>; null leaves it to setup: set up on a first setup,
/// kept as the user has it on a later run.
/// </param>
/// <param name="Claude">False with <c>--no-claude</c>.</param>
/// <param name="Start">False with <c>--no-start</c>.</param>
/// <param name="Settings">The daemon's configuration given on the command line (<c>--Port=47900</c>), as the other verbs take it.</param>
public sealed record SetupArguments(string? Name, string? Provider, bool? Autostart, bool Claude, bool Start, IReadOnlyList<string> Settings)
{
    /// <summary>
    /// Reads the arguments after the verb: <c>--name</c> and <c>--provider</c> with their value as the next argument or
    /// after <c>=</c>, <c>--autostart</c> and the three <c>--no-…</c> switches, and the daemon's configuration, any other argument that starts
    /// with <c>-</c>. Null, with the reason and the usage on <paramref name="error"/>, for anything else.
    /// </summary>
    public static SetupArguments? Parse(IReadOnlyList<string> args, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(error);
        string? name = null;
        string? provider = null;
        bool? autostart = null;
        var (claude, start) = (true, true);
        List<string> settings = [];
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            var (option, inline) = argument.IndexOf('=', StringComparison.Ordinal) is var at and > 0 ? (argument[..at], argument[(at + 1)..]) : (argument, null);
            if (Is(option, "--name") || Is(option, "--provider"))
            {
                var value = inline ?? (index + 1 < args.Count ? args[++index] : null);
                if (string.IsNullOrWhiteSpace(value))
                {
                    error.WriteLine($"loom setup: {option} needs a value.");
                    LoomVerbs.Usage(error);
                    return null;
                }

                (name, provider) = Is(option, "--name") ? (value, provider) : (name, value);
            }
            else if (Is(argument, "--autostart"))
            {
                autostart = true;
            }
            else if (Is(argument, "--no-autostart"))
            {
                autostart = false;
            }
            else if (Is(argument, "--no-claude"))
            {
                claude = false;
            }
            else if (Is(argument, "--no-start"))
            {
                start = false;
            }
            else if (argument.StartsWith('-'))
            {
                settings.Add(argument);
            }
            else
            {
                error.WriteLine($"loom setup does not know what \"{argument}\" is.");
                LoomVerbs.Usage(error);
                return null;
            }
        }

        return new SetupArguments(name, provider, autostart, claude, start, settings);
    }

    private static bool Is(string argument, string option) => string.Equals(argument, option, StringComparison.OrdinalIgnoreCase);
}
