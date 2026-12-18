using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using Loom.Cli;
using Loom.Core;
using Loom.Host;
using Loom.Store.Sqlite;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// <c>Loom.Host setup</c> on a fake system: the settings saved as the panel's Settings saves them, asked only when
/// missing and never while loom runs; the start at login on Windows (the tray in the Run key) and on Linux (the link, the
/// systemd unit, the applications' entry); the registration in Claude Code without the token ever printed; the start
/// and the panel. Every step says what it did, skipped or could not do, and only a step that could not do its work
/// makes the exit code 1.
/// </summary>
public sealed class SetupScenarios : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ConfigDir => Path.Combine(_root.Path, "config");

    private string DataDir => Path.Combine(_root.Path, "data");

    private string Home => Path.Combine(_root.Path, "home");

    private string ProgramFolder => Path.Combine(_root.Path, "Programs", "loom");

    private string Tray => Path.Combine(_root.Path, "Programs", "loom-tray", "loom-tray.exe");

    // The folders of this test, the owner, and Claude Code as a name the fake system knows.
    private string[] Configuration => [$"--LOOM_CONFIG_DIR={ConfigDir}", $"--LOOM_DATA_DIR={DataDir}", "--Owner=dario", "--ClaudeCode:Cli=claude-test"];

    [Fact]
    public async Task A_first_setup_without_a_terminal_and_without_a_name_says_so_exits_2_and_saves_nothing()
    {
        var system = new FakeSystem(Home, ProgramFolder) { Interactive = false };

        var run = await RunAsync(system, Arguments());

        Assert.Equal(2, run.Exit);
        Assert.Contains("--name", run.Error, StringComparison.Ordinal);
        Assert.Empty(Rows());
        Assert.False(File.Exists(Path.Combine(ConfigDir, "loom.json")), "loom.json was written");
        Assert.Empty(system.Runs);
    }

    [Fact]
    public async Task A_first_setup_with_a_name_but_no_provider_and_no_terminal_names_the_choices_and_saves_nothing()
    {
        var system = new FakeSystem(Home, ProgramFolder) { Interactive = false };

        var run = await RunAsync(system, Arguments(name: "Dario Conti"));

        Assert.Equal(2, run.Exit);
        Assert.Contains("--provider", run.Error, StringComparison.Ordinal);
        Assert.Contains("ClaudeSubscription", run.Error, StringComparison.Ordinal);
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task A_first_setup_saves_the_name_and_the_provider_in_the_store_and_in_loom_json_as_the_settings_tab_does()
    {
        var system = new FakeSystem(Home, ProgramFolder) { Interactive = false };

        var run = await RunAsync(system, Arguments(name: "  Dario Conti ", provider: "claudesubscription"));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Settings: saved your name (Dario Conti) and the provider (ClaudeSubscription).", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("secrets.json", run.Output, StringComparison.Ordinal);
        var rows = Rows();
        Assert.Equal("\"Dario Conti\"", rows["UserName"]);
        Assert.Equal("\"ClaudeSubscription\"", rows["Extraction:Provider"]);
        var file = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(ConfigDir, "loom.json"), Ct))!;
        Assert.Equal("Dario Conti", file["UserName"]!.GetValue<string>());
        Assert.Equal("ClaudeSubscription", file["Extraction"]!["Provider"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_provider_that_needs_a_key_is_saved_with_a_line_saying_where_the_key_goes()
    {
        var run = await RunAsync(new FakeSystem(Home, ProgramFolder) { Interactive = false }, Arguments(name: "Dario Conti", provider: "Anthropic"));

        Assert.Equal(0, run.Exit);
        Assert.Contains("secrets.json", run.Output, StringComparison.Ordinal);
        Assert.Equal("\"Anthropic\"", Rows()["Extraction:Provider"]);
    }

    [Fact]
    public async Task An_unknown_provider_is_refused_with_the_reason_and_nothing_is_saved()
    {
        var system = new FakeSystem(Home, ProgramFolder) { Interactive = false };

        var run = await RunAsync(system, Arguments(name: "Dario Conti", provider: "Nowhere", autostart: true, claude: true, start: true));

        Assert.Equal(1, run.Exit);
        Assert.Contains("Nowhere", run.Error, StringComparison.Ordinal);
        Assert.Empty(Rows());
        Assert.Empty(system.Runs);
    }

    [Fact]
    public async Task In_a_terminal_a_first_setup_asks_the_name_and_the_provider_and_an_empty_answer_takes_the_claude_subscription()
    {
        var system = new FakeSystem(Home, ProgramFolder) { Interactive = true };

        var run = await RunAsync(system, Arguments(), input: "Dario Conti\n\n");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Your name", run.Output, StringComparison.Ordinal);
        Assert.Contains("Claude subscription (ClaudeSubscription)", run.Output, StringComparison.Ordinal);
        Assert.Equal("\"Dario Conti\"", Rows()["UserName"]);
        Assert.Equal("\"ClaudeSubscription\"", Rows()["Extraction:Provider"]);
    }

    [Fact]
    public async Task In_a_terminal_the_provider_can_be_chosen_by_its_number_in_the_list()
    {
        var run = await RunAsync(new FakeSystem(Home, ProgramFolder) { Interactive = true }, Arguments(), input: "Dario Conti\n2\n");

        Assert.Equal(0, run.Exit);
        Assert.Contains("  2. Anthropic API (Anthropic)", run.Output, StringComparison.Ordinal);
        Assert.Equal("\"Anthropic\"", Rows()["Extraction:Provider"]);
    }

    [Fact]
    public async Task In_a_terminal_an_empty_name_ends_the_setup_with_exit_2_and_nothing_saved()
    {
        var run = await RunAsync(new FakeSystem(Home, ProgramFolder) { Interactive = true }, Arguments(), input: "\n");

        Assert.Equal(2, run.Exit);
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task A_name_from_a_layer_the_users_settings_override_is_not_a_name_the_user_gave_so_it_is_asked_for()
    {
        // The command line is read before the user's settings, as the unprefixed environment is, where Windows sets
        // USERNAME to the login name: a value there is not the user's answer.
        var run = await RunAsync(
            new FakeSystem(Home, ProgramFolder) { Interactive = true }, Arguments(settings: ["--UserName=dconti"]), input: "Dario Conti\n\n");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Your name", run.Output, StringComparison.Ordinal);
        Assert.Equal("\"Dario Conti\"", Rows()["UserName"]);
    }

    [Fact]
    public async Task A_setup_run_again_asks_nothing_and_leaves_the_settings_as_they_are()
    {
        await RunAsync(new FakeSystem(Home, ProgramFolder) { Interactive = false }, Arguments(name: "Dario Conti", provider: "ClaudeSubscription"));
        var before = Rows();

        var run = await RunAsync(new FakeSystem(Home, ProgramFolder) { Interactive = true }, Arguments(), input: "");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Settings: set already", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Your name", run.Output, StringComparison.Ordinal);
        Assert.Equal(before, Rows());
    }

    [Fact]
    public async Task A_setup_run_again_with_a_new_name_saves_it_and_keeps_the_provider()
    {
        await RunAsync(new FakeSystem(Home, ProgramFolder) { Interactive = false }, Arguments(name: "Dario Conti", provider: "Anthropic"));

        var run = await RunAsync(new FakeSystem(Home, ProgramFolder) { Interactive = false }, Arguments(name: "Dario A. Conti"));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Settings: saved your name (Dario A. Conti).", run.Output, StringComparison.Ordinal);
        Assert.Equal("\"Dario A. Conti\"", Rows()["UserName"]);
        Assert.Equal("\"Anthropic\"", Rows()["Extraction:Provider"]);
    }

    [Fact]
    public async Task While_loom_runs_a_name_or_a_provider_is_refused_and_nothing_is_done()
    {
        var system = new FakeSystem(Home, ProgramFolder) { Interactive = false };
        using var running = SingleInstanceLock.TryAcquire(Path.Combine(DataDir, "loom.lock"));

        var run = await RunAsync(system, Arguments(name: "Dario Conti", autostart: true, claude: true, start: true));

        Assert.Equal(1, run.Exit);
        Assert.Contains("open Settings at the top of the panel", run.Error, StringComparison.Ordinal);
        Assert.Empty(system.Runs);
        Assert.Empty(system.Opened);
    }

    [Fact]
    public async Task While_loom_runs_setup_leaves_its_settings_starts_nothing_and_opens_the_panel()
    {
        var system = new FakeSystem(Home, ProgramFolder) { Interactive = false, Windows = true };
        CreateTray();
        using var running = SingleInstanceLock.TryAcquire(Path.Combine(DataDir, "loom.lock"));

        var run = await RunAsync(system, Arguments(start: true));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Settings: loom is running", run.Output, StringComparison.Ordinal);
        Assert.Contains("Start: loom is running already.", run.Output, StringComparison.Ordinal);
        Assert.Contains("Panel: opened", run.Output, StringComparison.Ordinal);
        Assert.Empty(system.Launched);
    }

    [Fact]
    public async Task On_windows_the_start_at_login_writes_the_trays_quoted_path_in_the_users_run_key()
    {
        await SetUpAsync();
        CreateTray();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true };

        var run = await RunAsync(system, Arguments(autostart: true));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Start at login: the tray starts when you log in", run.Output, StringComparison.Ordinal);
        var reg = Assert.Single(system.Runs);
        Assert.Equal("reg", reg.Program);
        Assert.Equal(["add", LoomSetup.RunKey, "/v", "loom-tray", "/t", "REG_SZ", "/d", $"\"{Tray}\"", "/f"], reg.Arguments);
    }

    [Fact]
    public async Task On_windows_without_a_tray_beside_the_program_the_start_at_login_and_the_start_are_skipped_not_failed()
    {
        await SetUpAsync();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true };

        var run = await RunAsync(system, Arguments(autostart: true, start: true));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Start at login: skipped", run.Output, StringComparison.Ordinal);
        Assert.Contains("Start: skipped", run.Output, StringComparison.Ordinal);
        Assert.Empty(system.Runs);
        Assert.Empty(system.Launched);
    }

    [Fact]
    public async Task On_windows_a_run_key_that_cannot_be_written_fails_the_step_with_what_reg_said_and_the_setup_exits_1()
    {
        await SetUpAsync();
        CreateTray();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true };
        system.Answer("reg", new CliResult(1, "", "ERROR: Access is denied.", TimedOut: false));

        var run = await RunAsync(system, Arguments(autostart: true));

        Assert.Equal(1, run.Exit);
        Assert.Contains("Start at login: FAILED", run.Output, StringComparison.Ordinal);
        Assert.Contains("Access is denied", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_windows_the_start_launches_the_tray_and_opens_the_panel_once_the_daemon_answers()
    {
        await SetUpAsync();
        CreateTray();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true, PanelOpensAtAttempt = 4 };

        var run = await RunAsync(system, Arguments(start: true));

        Assert.Equal(0, run.Exit);
        Assert.Equal([Tray], system.Launched);
        Assert.Contains("Start: loom is started", run.Output, StringComparison.Ordinal);
        Assert.Contains("Panel: opened in your browser.", run.Output, StringComparison.Ordinal);
        Assert.Equal(4, system.Opened.Count);
        Assert.Equal(3, system.Waits);
        Assert.All(system.Opened, settings => Assert.Contains($"--LOOM_CONFIG_DIR={ConfigDir}", settings));
    }

    [Fact]
    public async Task A_panel_that_never_opens_is_said_with_the_last_reason_and_how_to_open_it_but_is_not_a_failure()
    {
        await SetUpAsync();
        CreateTray();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true, PanelOpensAtAttempt = int.MaxValue };

        var run = await RunAsync(system, Arguments(start: true));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Panel: not opened (loom is not running on the fake port). Open it with: loom open", run.Output, StringComparison.Ordinal);
        Assert.Equal(30, system.Opened.Count);
    }

    [Fact]
    public async Task A_tray_that_cannot_start_fails_the_start()
    {
        await SetUpAsync();
        CreateTray();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true, LaunchFails = true };

        var run = await RunAsync(system, Arguments(start: true));

        Assert.Equal(1, run.Exit);
        Assert.Contains("Start: FAILED", run.Output, StringComparison.Ordinal);
        Assert.Empty(system.Opened);
    }

    [Fact]
    public async Task On_linux_the_start_at_login_links_the_program_installs_the_unit_and_the_entry_and_enables_the_service()
    {
        await SetUpAsync();
        await CreateLinuxPackageAsync();
        var system = new FakeSystem(Home, ProgramFolder);

        var run = await RunAsync(system, Arguments(autostart: true, start: true));

        Assert.Equal(0, run.Exit);
        var link = Path.Combine(Home, ".local", "bin", "loom");
        Assert.Equal((link, Path.Combine(ProgramFolder, "Loom.Host")), Assert.Single(system.Links));
        var unit = await File.ReadAllTextAsync(Path.Combine(Home, ".config", "systemd", "user", "loom.service"), Ct);
        Assert.Contains($"ExecStart=\"{Path.Combine(ProgramFolder, "Loom.Host")}\"", unit, StringComparison.Ordinal);
        Assert.Contains("Restart=always", unit, StringComparison.Ordinal);
        var entry = await File.ReadAllTextAsync(Path.Combine(Home, ".local", "share", "applications", "loom.desktop"), Ct);
        Assert.Contains($"Exec={link} open", entry, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(Home, ".local", "share", "icons", "hicolor", "128x128", "apps", "loom.png")), "the icon was not copied");
        Assert.Equal(
            ["systemctl --user daemon-reload", "systemctl --user enable loom", "systemctl --user restart loom"],
            system.Runs.Select(r => $"{r.Program} {string.Join(' ', r.Arguments)}"));
        Assert.Contains("the service loom starts it when you log in", run.Output, StringComparison.Ordinal);
        Assert.Contains("Start: loom is started as the service loom.", run.Output, StringComparison.Ordinal);
        Assert.Contains("Panel: opened", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_linux_without_systemd_the_service_and_the_start_are_skipped_and_the_link_is_still_made()
    {
        await SetUpAsync();
        await CreateLinuxPackageAsync();
        var system = new FakeSystem(Home, ProgramFolder);
        system.Missing("systemctl");

        var run = await RunAsync(system, Arguments(autostart: true, start: true));

        Assert.Equal(0, run.Exit);
        Assert.Single(system.Links);
        Assert.Contains("the service is skipped, systemd does not answer", run.Output, StringComparison.Ordinal);
        Assert.Contains("Start: skipped, there is no service to start.", run.Output, StringComparison.Ordinal);
        Assert.Empty(system.Opened);
    }

    [Fact]
    public async Task On_linux_a_link_that_cannot_be_made_fails_the_step()
    {
        await SetUpAsync();
        var system = new FakeSystem(Home, ProgramFolder) { LinkFails = true };

        var run = await RunAsync(system, Arguments(autostart: true));

        Assert.Equal(1, run.Exit);
        Assert.Contains("Start at login: FAILED", run.Output, StringComparison.Ordinal);
        Assert.Empty(system.Runs);
    }

    [Fact]
    public async Task On_linux_a_failed_service_start_names_its_log()
    {
        await SetUpAsync();
        await CreateLinuxPackageAsync();
        var system = new FakeSystem(Home, ProgramFolder);
        system.Answer("systemctl --user restart loom", new CliResult(1, "", "Job for loom.service failed.", TimedOut: false));

        var run = await RunAsync(system, Arguments(autostart: true, start: true));

        Assert.Equal(1, run.Exit);
        Assert.Contains("Start: FAILED", run.Output, StringComparison.Ordinal);
        Assert.Contains("journalctl --user -u loom", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_first_setup_with_no_switch_sets_up_the_start_at_login()
    {
        CreateTray();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true };

        var run = await RunAsync(system, Arguments(name: "Dario Conti", provider: "ClaudeSubscription", autostart: null));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Start at login: the tray starts when you log in", run.Output, StringComparison.Ordinal);
        Assert.Equal("reg", Assert.Single(system.Runs).Program);
    }

    [Fact]
    public async Task On_windows_a_later_setup_with_no_switch_leaves_the_start_at_login_as_the_user_has_it()
    {
        await SetUpAsync();
        CreateTray();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true };

        var run = await RunAsync(system, Arguments(autostart: null, start: true));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Start at login: left as it is; setup --autostart", run.Output, StringComparison.Ordinal);
        Assert.Empty(system.Runs);
        Assert.Equal([Tray], system.Launched);
    }

    [Fact]
    public async Task On_linux_a_later_setup_with_no_switch_gives_an_installed_service_this_packages_unit_without_enabling_it_and_restarts_it()
    {
        await SetUpAsync();
        await CreateLinuxPackageAsync();
        var unitPath = Path.Combine(Home, ".config", "systemd", "user", "loom.service");
        Directory.CreateDirectory(Path.GetDirectoryName(unitPath)!);
        await File.WriteAllTextAsync(unitPath, "[Service]\nExecStart=\"/an/older/loom/Loom.Host\"\n", Encoding.UTF8, Ct);
        var system = new FakeSystem(Home, ProgramFolder);

        var run = await RunAsync(system, Arguments(autostart: null, start: true));

        Assert.Equal(0, run.Exit);
        Assert.Single(system.Links);
        Assert.Contains($"ExecStart=\"{Path.Combine(ProgramFolder, "Loom.Host")}\"", await File.ReadAllTextAsync(unitPath, Ct), StringComparison.Ordinal);
        Assert.Equal(
            ["systemctl --user daemon-reload", "systemctl --user restart loom"],
            system.Runs.Select(r => $"{r.Program} {string.Join(' ', r.Arguments)}"));
        Assert.Contains("whether it starts when you log in is left as it is", run.Output, StringComparison.Ordinal);
        Assert.Contains("Start: loom is started as the service loom.", run.Output, StringComparison.Ordinal);
        // No entry among the applications was there, and none is added.
        Assert.False(File.Exists(Path.Combine(Home, ".local", "share", "applications", "loom.desktop")), "an entry was added");
    }

    [Fact]
    public async Task On_linux_a_later_setup_with_no_switch_and_no_service_installs_none_and_starts_nothing()
    {
        await SetUpAsync();
        await CreateLinuxPackageAsync();
        var system = new FakeSystem(Home, ProgramFolder);

        var run = await RunAsync(system, Arguments(autostart: null, start: true));

        Assert.Equal(0, run.Exit);
        Assert.Single(system.Links);
        Assert.False(File.Exists(Path.Combine(Home, ".config", "systemd", "user", "loom.service")), "a service was installed");
        Assert.Empty(system.Runs);
        Assert.Contains("left as it is, with no service: setup --autostart installs it", run.Output, StringComparison.Ordinal);
        Assert.Contains("Start: skipped, there is no service to start.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_unit_is_kept_as_it_is_when_the_program_is_where_it_says()
    {
        var setup = new LoomSetup(new FakeSystem(Home, ProgramFolder), TimeProvider.System);
        const string shipped = "[Service]\nExecStart=%h/.local/lib/loom/Loom.Host\nRestart=always\n";

        Assert.Equal(shipped, setup.ServiceUnit(shipped, Path.Combine(Home, ".local", "lib", "loom", "Loom.Host")));
    }

    [Fact]
    public void Elsewhere_the_unit_names_the_program_quoted_with_its_percent_signs_doubled_and_its_line_endings_kept()
    {
        var setup = new LoomSetup(new FakeSystem(Home, ProgramFolder), TimeProvider.System);
        const string shipped = "[Service]\r\nExecStart=%h/.local/lib/loom/Loom.Host\r\nRestart=always\r\n";

        var unit = setup.ServiceUnit(shipped, "/opt/loom 100%/Loom.Host");

        Assert.Equal("[Service]\r\nExecStart=\"/opt/loom 100%%/Loom.Host\"\r\nRestart=always\r\n", unit);
    }

    [Fact]
    public async Task Claude_code_gets_loom_for_the_user_replacing_the_entry_and_the_token_is_never_printed()
    {
        await SetUpAsync();
        var system = new FakeSystem(Home, ProgramFolder);
        system.Answer("claude-test mcp remove", new CliResult(1, "", "No MCP server named loom.", TimedOut: false));

        var run = await RunAsync(system, Arguments(claude: true, settings: ["--Port=47900"]));

        Assert.Equal(0, run.Exit);
        var token = LocalApiToken.LoadOrCreate(Path.Combine(ConfigDir, "secrets.json"));
        Assert.Equal(
            [
                ["mcp", "remove", "--scope", "user", "loom"],
                ["mcp", "add", "--transport", "http", "--scope", "user", "loom", "http://127.0.0.1:47900/mcp", "--header", $"Authorization: Bearer {token}"],
            ],
            system.Runs.Select(r => r.Arguments));
        Assert.All(system.Runs, r => Assert.Equal("claude-test", r.Program));
        Assert.Contains("Claude Code: loom is registered for your user at http://127.0.0.1:47900/mcp", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(token, run.Output + run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_registration_says_what_claude_code_said_with_the_token_hidden_and_the_setup_exits_1()
    {
        await SetUpAsync();
        var system = new FakeSystem(Home, ProgramFolder);
        var token = LocalApiToken.LoadOrCreate(Path.Combine(ConfigDir, "secrets.json"));
        system.Answer("claude-test mcp add", new CliResult(1, "", $"Invalid header: Authorization: Bearer {token}", TimedOut: false));

        var run = await RunAsync(system, Arguments(claude: true));

        Assert.Equal(1, run.Exit);
        Assert.Contains("Claude Code: FAILED", run.Output, StringComparison.Ordinal);
        Assert.Contains("Bearer <token>", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(token, run.Output + run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_claude_code_the_registration_is_skipped_with_how_to_do_it_and_is_not_a_failure()
    {
        await SetUpAsync();
        var system = new FakeSystem(Home, ProgramFolder);
        system.Missing("claude-test");

        var run = await RunAsync(system, Arguments(claude: true));

        Assert.Equal(0, run.Exit);
        Assert.Contains("Claude Code: skipped, it was not found.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_no_switches_leave_their_steps_out()
    {
        await SetUpAsync();
        CreateTray();
        var system = new FakeSystem(Home, ProgramFolder) { Windows = true };

        var run = await RunAsync(system, Arguments());

        Assert.Equal(0, run.Exit);
        Assert.Equal(["Settings: set already; they are left as they are."], run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.Empty(system.Runs);
        Assert.Empty(system.Launched);
        Assert.Empty(system.Opened);
    }

    [Theory]
    [InlineData(new[] { "--name", "Dario Conti", "--provider", "Anthropic" }, "Dario Conti", "Anthropic")]
    [InlineData(new[] { "--name=Dario Conti", "--PROVIDER=Anthropic" }, "Dario Conti", "Anthropic")]
    [InlineData(new string[0], null, null)]
    public void The_name_and_the_provider_are_read_after_their_option_or_after_an_equals_sign(string[] args, string? name, string? provider)
    {
        using var error = new StringWriter();

        var arguments = SetupArguments.Parse(args, error);

        Assert.NotNull(arguments);
        Assert.Equal((name, provider), (arguments.Name, arguments.Provider));
        Assert.True(arguments.Claude && arguments.Start, "a step was left out with no switch");
        Assert.Null(arguments.Autostart);
    }

    [Fact]
    public void The_autostart_switch_asks_for_the_start_at_login_whatever_was_set_before()
    {
        using var error = new StringWriter();

        var arguments = SetupArguments.Parse(["--autostart"], error);

        Assert.NotNull(arguments);
        Assert.True(arguments.Autostart);
    }

    [Fact]
    public void The_switches_turn_their_steps_off_and_any_other_option_is_the_daemons_configuration()
    {
        using var error = new StringWriter();

        var arguments = SetupArguments.Parse(["--no-autostart", "--Port=47900", "--no-claude", "--no-start", "--LOOM_CONFIG_DIR=/tmp/c"], error);

        Assert.NotNull(arguments);
        Assert.False(arguments.Autostart);
        Assert.False(arguments.Claude || arguments.Start, "a switch did not turn its step off");
        Assert.Equal(["--Port=47900", "--LOOM_CONFIG_DIR=/tmp/c"], arguments.Settings);
    }

    [Theory]
    [InlineData(new[] { "--name" }, "--name needs a value")]
    [InlineData(new[] { "--provider=" }, "--provider needs a value")]
    [InlineData(new[] { "Dario" }, "does not know what \"Dario\" is")]
    public void A_command_line_setup_cannot_use_is_refused_with_the_reason_and_the_usage(string[] args, string reason)
    {
        using var error = new StringWriter();

        Assert.Null(SetupArguments.Parse(args, error));
        Assert.Contains(reason, error.ToString(), StringComparison.Ordinal);
        Assert.Contains("Loom.Host setup", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Setup_is_a_verb_of_the_executable()
    {
        Assert.Equal(LoomVerbs.Setup, LoomVerbs.Of(["setup", "--name", "Dario Conti"]));
    }

    // A setup that only saves the settings, so that a test about a later step starts from a loom that has them.
    private async Task SetUpAsync()
    {
        var run = await RunAsync(new FakeSystem(Home, ProgramFolder) { Interactive = false }, Arguments(name: "Dario Conti", provider: "ClaudeSubscription"));
        Assert.True(run.Exit == 0, run.Error);
    }

    private void CreateTray()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Tray)!);
        File.WriteAllText(Tray, "", Encoding.UTF8);
    }

    // What the Linux package holds beside the program, as package.sh copies it.
    private async Task CreateLinuxPackageAsync()
    {
        Directory.CreateDirectory(ProgramFolder);
        await File.WriteAllTextAsync(
            Path.Combine(ProgramFolder, "loom.service"),
            "[Service]\nExecStart=%h/.local/lib/loom/Loom.Host\nRestart=always\n\n[Install]\nWantedBy=default.target\n",
            Encoding.UTF8,
            Ct);
        await File.WriteAllTextAsync(
            Path.Combine(ProgramFolder, "loom.desktop"), "[Desktop Entry]\nName=loom\nExec=loom open\nIcon=loom\n", Encoding.UTF8, Ct);
        await File.WriteAllBytesAsync(Path.Combine(ProgramFolder, "loom.png"), [0x89, 0x50, 0x4E, 0x47], Ct);
    }

    // Every step off unless named; autostart null is setup with neither --autostart nor --no-autostart.
    private SetupArguments Arguments(
        string? name = null, string? provider = null, bool? autostart = false, bool claude = false, bool start = false, string[]? settings = null) =>
        new(name, provider, autostart, claude, start, [.. Configuration, .. settings ?? []]);

    private static async Task<(int Exit, string Output, string Error)> RunAsync(FakeSystem system, SetupArguments arguments, string input = "")
    {
        using var reader = new StringReader(input);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await new LoomSetup(system, TimeProvider.System).RunAsync(arguments, reader, output, error, Ct);
        return (exit, output.ToString(), error.ToString());
    }

    private IReadOnlyDictionary<string, string> Rows() =>
        File.Exists(Path.Combine(DataDir, "loom.db"))
            ? SqliteStore.Open(Path.Combine(DataDir, "loom.db")).Settings(Dario).Read()
            : new Dictionary<string, string>();

    /// <summary>
    /// The system as the test scripts it: every run answers exit 0 unless a prefix of its command line was given another
    /// answer, or its program was made missing; the panel opens at the given attempt; nothing waits.
    /// </summary>
    private sealed class FakeSystem(string home, string programFolder) : ISetupSystem
    {
        private readonly Dictionary<string, CliResult> _answers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _missing = new(StringComparer.Ordinal);

        public bool Windows { get; init; }

        public bool Interactive { get; init; }

        public string ProgramFolder { get; } = programFolder;

        public string Home { get; } = home;

        public int PanelOpensAtAttempt { get; init; } = 1;

        public bool LaunchFails { get; init; }

        public bool LinkFails { get; init; }

        public List<(string Program, IReadOnlyList<string> Arguments)> Runs { get; } = [];

        public List<string> Launched { get; } = [];

        public List<(string Link, string Target)> Links { get; } = [];

        public List<IReadOnlyList<string>> Opened { get; } = [];

        public int Waits { get; private set; }

        public void Answer(string commandPrefix, CliResult result) => _answers[commandPrefix] = result;

        public void Missing(string program) => _missing.Add(program);

        public Task<CliResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            if (_missing.Contains(program))
            {
                throw new Win32Exception(2, "The system cannot find the file specified.");
            }

            Runs.Add((program, arguments));
            var line = $"{program} {string.Join(' ', arguments)}";
            var answer = _answers.Where(a => line.StartsWith(a.Key, StringComparison.Ordinal)).OrderByDescending(a => a.Key.Length).Select(a => a.Value).FirstOrDefault();
            return Task.FromResult(answer ?? new CliResult(0, "", "", TimedOut: false));
        }

        public void Launch(string program)
        {
            if (LaunchFails)
            {
                throw new Win32Exception(5, "Access is denied.");
            }

            Launched.Add(program);
        }

        public void Link(string link, string target)
        {
            if (LinkFails)
            {
                throw new IOException($"{link} exists and is not a link; it was left as it is.");
            }

            Links.Add((link, target));
        }

        public async Task<int> OpenPanelAsync(IReadOnlyList<string> settings, TextWriter error, CancellationToken cancellationToken)
        {
            Opened.Add(settings);
            if (Opened.Count >= PanelOpensAtAttempt)
            {
                return 0;
            }

            await error.WriteLineAsync("loom is not running on the fake port");
            return 1;
        }

        public Task WaitAsync(TimeSpan time, CancellationToken cancellationToken)
        {
            Waits++;
            return Task.CompletedTask;
        }
    }
}
