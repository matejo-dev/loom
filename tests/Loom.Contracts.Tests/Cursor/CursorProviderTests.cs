using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Cli;
using Loom.Core.Extraction;
using Loom.Llm;
using Loom.Llm.Cursor;
using Loom.Testing;

namespace Loom.Contracts.Tests.Cursor;

/// <summary>
/// Recorded: how the Cursor provider builds its call and maps the <c>stream-json</c> output to outcomes.
/// The events are written by hand in the shape <c>cursor-agent</c> 2026.11.05-86047df printed.
/// </summary>
public sealed class CursorProviderTests : IDisposable
{
    private const string Model = "composer-2.5";
    private const string ModelName = "Composer 2.5";
    private static readonly StructuredCompletionRequest Request = new(
        "loom_extraction", "SYSTEM PROMPT", "USER CONTENT", """{"type":"object","required":["steps"]}""");

    private readonly TempFolder _installRoot = new();
    private readonly CursorInstall _install;

    public CursorProviderTests()
    {
        // A pinned version as the Linux installer lays it out; the provider starts it, the fake process answers.
        _install = new CursorInstall(_installRoot.Path, "2026.11.05-86047df", Windows: false);
        Directory.CreateDirectory(_install.VersionFolder);
        File.WriteAllBytes(Path.Combine(_install.VersionFolder, "cursor-agent"), []);
    }

    [Fact]
    public async Task The_call_runs_the_pinned_version_in_ask_mode_on_the_model_given_without_force_and_the_prompt_on_standard_input()
    {
        var process = new InspectingProcess(_ => Answer(Stream(ModelName, """{"steps":[]}""")));

        await Provider(process).CompleteAsync(Request, TestContext.Current.CancellationToken);

        var run = Assert.Single(process.Runs);
        Assert.Equal(Path.Combine(_install.VersionFolder, "cursor-agent"), run.Invocation.FileName);
        var args = run.Invocation.Arguments.ToList();
        Assert.Contains("-p", args);
        AssertFlag(args, "--output-format", "stream-json");
        AssertFlag(args, "--model", Model);
        AssertFlag(args, "--mode", "ask");
        Assert.Contains("--trust", args);
        Assert.DoesNotContain("--force", args);
        Assert.DoesNotContain("--yolo", args);
        Assert.DoesNotContain(args, a => a.Contains("USER CONTENT", StringComparison.Ordinal)); // never on the command line
        var input = run.Invocation.StandardInput!;
        Assert.Contains("SYSTEM PROMPT", input, StringComparison.Ordinal);
        Assert.Contains(Request.JsonSchema, input, StringComparison.Ordinal);
        Assert.Contains("USER CONTENT", input, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_workspace_denies_every_read_write_and_shell_command_while_the_call_runs()
    {
        var process = new InspectingProcess(_ => Answer(Stream(ModelName, "{}")));

        await Provider(process).CompleteAsync(Request, TestContext.Current.CancellationToken);

        var run = Assert.Single(process.Runs);
        var permissions = JsonNode.Parse(run.WorkspaceRules!)!["permissions"]!;
        Assert.Empty(permissions["allow"]!.AsArray());
        var deny = permissions["deny"]!.AsArray().Select(d => d!.GetValue<string>()).ToList();
        Assert.Contains("Read(**)", deny);
        Assert.Contains("Read(/**)", deny);
        Assert.Contains("Write(**)", deny);
        Assert.Contains("Write(/**)", deny);
        Assert.Contains("Shell(*)", deny);
        Assert.Equal([".cursor"], run.WorkspaceEntries); // nothing else to read
    }

    [Fact]
    public async Task The_key_and_a_fresh_configuration_folder_are_passed_and_inherited_cursor_variables_are_removed()
    {
        var process = new InspectingProcess(_ => Answer(Stream(ModelName, "{}")));

        await Provider(process).CompleteAsync(Request, TestContext.Current.CancellationToken);

        var run = Assert.Single(process.Runs);
        Assert.Equal("test-key", run.Invocation.AddedVariables["CURSOR_API_KEY"]);
        Assert.Contains("CURSOR_*", run.Invocation.RemovedVariables);
        Assert.True(run.ConfigFolderExistedEmpty, "CURSOR_CONFIG_DIR must name a new, empty folder");
        Assert.NotEqual(run.Workspace, run.Invocation.AddedVariables["CURSOR_CONFIG_DIR"]);
    }

    [Fact]
    public async Task The_workspace_and_the_configuration_folder_with_the_chat_in_it_are_deleted_after_the_call()
    {
        var process = new InspectingProcess(invocation =>
        {
            // Cursor stores the chat, the analysed text included, under the configuration folder.
            var chat = Path.Combine(invocation.AddedVariables["CURSOR_CONFIG_DIR"], "chats", "h", "s", "store.db");
            Directory.CreateDirectory(Path.GetDirectoryName(chat)!);
            File.WriteAllText(chat, "USER CONTENT", Encoding.UTF8);
            return Answer(Stream(ModelName, "{}"));
        });

        await Provider(process).CompleteAsync(Request, TestContext.Current.CancellationToken);

        var run = Assert.Single(process.Runs);
        Assert.False(Directory.Exists(run.Workspace));
        Assert.False(Directory.Exists(run.Invocation.AddedVariables["CURSOR_CONFIG_DIR"]));
    }

    [Fact]
    public async Task A_successful_result_is_ok_with_the_answer_the_model_name_and_the_usage()
    {
        var response = await Provider(new InspectingProcess(_ => Answer(Stream(ModelName, """{"steps":[]}"""))))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
        Assert.Equal("""{"steps":[]}""", response.Json);
        Assert.Equal(ModelName, response.Model);
        // The result event reports its input apart from the cache reads and writes, and no cost.
        Assert.Equal(new CompletionUsage(InputTokens: 5811, CacheReadTokens: 4032, CacheWriteTokens: 10, OutputTokens: 406, CostUsd: null), response.Usage);
    }

    [Fact]
    public async Task Prose_around_the_answer_is_passed_on_unrepaired_so_the_operation_finds_it_malformed()
    {
        const string answer = "Retrying with full permissions:\n{\"steps\":[]}";

        var response = await Provider(new InspectingProcess(_ => Answer(Stream(ModelName, answer))))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
        Assert.Equal(answer, response.Json);
    }

    [Fact]
    public async Task An_answer_from_another_model_than_the_pinned_one_is_unavailable_and_names_both()
    {
        var response = await Provider(new InspectingProcess(_ => Answer(Stream("Composer 2.5 Fast", "{}"))))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Null(response.Json);
        Assert.Contains("Composer 2.5 Fast", response.Detail, StringComparison.Ordinal);
        Assert.Contains("loom is pinned to Composer 2.5", response.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_that_reports_no_model_is_unavailable_when_a_model_is_pinned()
    {
        var response = await Provider(new InspectingProcess(_ => Answer(Stream(modelName: null, "{}"))))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
    }

    [Fact]
    public async Task An_error_result_a_failed_exit_or_a_timeout_is_unavailable()
    {
        var error = await Provider(new InspectingProcess(_ => Answer(Stream(ModelName, "rate limited", isError: true))))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);
        var failed = await Provider(new InspectingProcess(_ => new CliResult(1, "", "Error: [unavailable] HTTP 502", TimedOut: false)))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);
        var timedOut = await Provider(new InspectingProcess(_ => new CliResult(null, "", "", TimedOut: true)))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, error.Outcome);
        Assert.Equal(CompletionOutcome.Unavailable, failed.Outcome);
        Assert.Contains("HTTP 502", failed.Detail, StringComparison.Ordinal);
        Assert.Equal(CompletionOutcome.Unavailable, timedOut.Outcome);
    }

    [Fact]
    public async Task A_pinned_version_that_is_not_installed_is_unavailable_names_it_and_starts_nothing()
    {
        var process = new InspectingProcess(_ => Answer(Stream(ModelName, "{}")));
        var missing = _install with { Version = "2026.10.01-0000000" };

        var response = await new CursorProvider(process, missing, "test-key", Model, ModelName, TimeSpan.FromMinutes(5))
            .CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Contains("2026.10.01-0000000", response.Detail, StringComparison.Ordinal);
        Assert.Empty(process.Runs);
    }

    public void Dispose() => _installRoot.Dispose();

    [Fact]
    public void The_provider_is_named_cursor_and_billed_through_a_plan()
    {
        var provider = Provider(new InspectingProcess(_ => Answer(Stream(ModelName, "{}"))));

        Assert.Equal(("Cursor", ProviderBilling.Plan), (provider.Name, provider.Billing));
    }

    private CursorProvider Provider(ICliProcess process) =>
        new(process, _install, "test-key", Model, ModelName, TimeSpan.FromMinutes(5));

    private static CliResult Answer(string standardOutput) => new(0, standardOutput, "", TimedOut: false);

    // The events of one call, one JSON object per line: init, the user's turn, a thinking delta, the result.
    private static string Stream(string? modelName, string result, bool isError = false)
    {
        var init = new JsonObject { ["type"] = "system", ["subtype"] = "init", ["apiKeySource"] = "env", ["cwd"] = "/tmp/ws", ["session_id"] = "00000000-0000-4000-8000-000000000003", ["permissionMode"] = "default" };
        if (modelName is not null)
        {
            init["model"] = modelName;
        }

        var user = new JsonObject { ["type"] = "user", ["session_id"] = "00000000-0000-4000-8000-000000000003" };
        var thinking = new JsonObject { ["type"] = "thinking", ["subtype"] = "delta", ["text"] = "…" };
        var end = new JsonObject
        {
            ["type"] = "result", ["subtype"] = isError ? "error" : "success", ["is_error"] = isError, ["duration_ms"] = 2723,
            ["duration_api_ms"] = 2723, ["result"] = result, ["session_id"] = "00000000-0000-4000-8000-000000000003",
            ["request_id"] = "00000000-0000-4000-8000-000000000004",
            ["usage"] = new JsonObject { ["inputTokens"] = 5811, ["outputTokens"] = 406, ["cacheReadTokens"] = 4032, ["cacheWriteTokens"] = 10 },
        };
        return string.Join("\n", new[] { init, user, thinking, end }.Select(e => e.ToJsonString())) + "\n";
    }

    private static void AssertFlag(List<string> args, string flag, string value)
    {
        var at = args.IndexOf(flag);
        Assert.True(at >= 0 && at + 1 < args.Count, $"{flag} is missing");
        Assert.Equal(value, args[at + 1]);
    }

    /// <summary>A process that answers through a function and records what the call's folders held while it ran.</summary>
    private sealed class InspectingProcess(Func<CliInvocation, CliResult> answer) : ICliProcess
    {
        public List<Run> Runs { get; } = [];

        public Task<CliResult> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
        {
            var args = invocation.Arguments.ToList();
            var at = args.IndexOf("--workspace");
            var workspace = at >= 0 ? args[at + 1] : null;
            var rules = workspace is not null && File.Exists(Path.Combine(workspace, ".cursor", "cli.json"))
                ? File.ReadAllText(Path.Combine(workspace, ".cursor", "cli.json"), Encoding.UTF8)
                : null;
            var entries = workspace is not null && Directory.Exists(workspace)
                ? Directory.EnumerateFileSystemEntries(workspace).Select(Path.GetFileName).OfType<string>().ToList()
                : [];
            var config = invocation.AddedVariables.GetValueOrDefault("CURSOR_CONFIG_DIR");
            var configEmpty = config is not null && Directory.Exists(config) && !Directory.EnumerateFileSystemEntries(config).Any();
            Runs.Add(new Run(invocation, workspace, rules, entries, configEmpty));
            return Task.FromResult(answer(invocation));
        }
    }

    private sealed record Run(CliInvocation Invocation, string? Workspace, string? WorkspaceRules, List<string> WorkspaceEntries, bool ConfigFolderExistedEmpty);
}
