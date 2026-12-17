using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Core.Mentions;
using Loom.Host;
using Microsoft.Extensions.Configuration;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The model of each operation as the daemon reads it at start: on the Claude
/// subscription the extraction runs on <c>Operations:Extract:Model</c> and the mention matching on
/// <c>Operations:MatchMentions:Model</c>, over the one runner, Sonnet and Haiku by default; extraction takes Sonnet alone.
/// A model not measured for its operation, written by hand, stops the daemon as an unknown provider does. The calls are made against a process that
/// records them and answers nothing: no Claude Code is started.
/// </summary>
public sealed class OperationModelSettingsTests
{
    private static readonly ExtractionRequest Text = new(SourceKind.PastedText, DateTimeOffset.UnixEpoch, "context", "text", "Dario Conti");

    private static readonly MentionMatchRequest Mention = new(
        [new MentionCondition("c1", "Anna is back", "Send the ADR", "pasted text")],
        [new MentionToCheck("m1", "Anna Ferri", DateTimeOffset.UnixEpoch, "I'm back", "chat")]);

    private static readonly RecallRequest Question = new(
        "What did we decide about the retention?",
        [new RecallPassage("P1", "Export sync", DateTimeOffset.UnixEpoch, "Elena Rossi", null, "We keep the retention at ninety days.")],
        []);

    private static readonly RewriteRequest Rewrite = new("Cosa abbiamo deciso sulla conservazione dei dati?", ["English", "Italian"]);

    [Fact]
    public async Task On_the_subscription_the_extraction_runs_on_sonnet_and_the_mentions_on_haiku_by_default()
    {
        var models = await ModelsCalledAsync(new());

        Assert.Equal(("claude-sonnet-5-5", "claude-haiku-5-5"), models);
    }

    [Theory]
    [InlineData("Operations:MatchMentions:Model", "claude-sonnet-5-5", "claude-sonnet-5-5", "claude-sonnet-5-5")]
    public async Task The_model_chosen_for_an_operation_is_the_one_its_calls_run_on(string key, string model, string extract, string mentions)
    {
        var models = await ModelsCalledAsync(new() { [key] = model });

        Assert.Equal((extract, mentions), models);
    }

    [Theory]
    [InlineData("Operations:Extract:Model", "claude-haiku-5-5", "claude-sonnet-5-5")]
    [InlineData("Operations:MatchMentions:Model", "claude-opus-5-5", "claude-haiku-5-5")]
    [InlineData("Operations:AnswerRecall:Model", "claude-opus-5-5", "claude-sonnet-5-5")]
    [InlineData("Operations:RewriteQuestion:Model", "claude-opus-5-5", "claude-haiku-5-5")]
    public void A_model_not_measured_for_its_operation_stops_the_daemon_naming_the_key_and_the_measured_models(string key, string model, string measured)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Read(new() { [key] = model }));

        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
        Assert.Contains(model, ex.Message, StringComparison.Ordinal);
        Assert.Contains(measured, ex.Message, StringComparison.Ordinal);
    }

    // Recall runs on Operations:AnswerRecall:Model, Sonnet by default, Haiku the other choice.
    [Theory]
    [InlineData(null, "claude-sonnet-5-5")]
    [InlineData("claude-haiku-5-5", "claude-haiku-5-5")]
    public async Task On_the_subscription_recall_runs_on_its_own_model_sonnet_by_default(string? chosen, string model)
    {
        var process = new RecordingProcess();
        var settings = Assert.IsType<ClaudeSubscriptionExtractionSettings>(Read(Chosen("Operations:AnswerRecall:Model", chosen))) with
        {
            Runner = new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)),
        };

        var outcome = await settings.CreateOperations().AnswerRecall.AnswerAsync(Question, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Unavailable, outcome.Status);
        Assert.Equal(model, process.Models[^1]);
    }

    // The rewrite runs on Operations:RewriteQuestion:Model, Haiku by default, Sonnet the other choice.
    [Theory]
    [InlineData(null, "claude-haiku-5-5")]
    [InlineData("claude-sonnet-5-5", "claude-sonnet-5-5")]
    public async Task On_the_subscription_the_rewrite_runs_on_its_own_model_haiku_by_default(string? chosen, string model)
    {
        var process = new RecordingProcess();
        var settings = Assert.IsType<ClaudeSubscriptionExtractionSettings>(Read(Chosen("Operations:RewriteQuestion:Model", chosen))) with
        {
            Runner = new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)),
        };

        var outcome = await settings.CreateOperations().RewriteQuestion.RewriteAsync(Rewrite, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Unavailable, outcome.Status);
        Assert.Equal(model, process.Models[^1]);
    }

    [Fact]
    public void The_calendar_read_takes_haiku_alone()
    {
        var configuration = Configuration(new() { ["Operations:ReadCalendar:Model"] = "claude-sonnet-5-5" });

        var ex = Assert.Throws<DaemonConfigurationException>(() => CalendarSettings.Read(configuration));

        Assert.Contains("Operations:ReadCalendar:Model", ex.Message, StringComparison.Ordinal);
        Assert.Equal("claude-haiku-5-5", CalendarSettings.Read(Configuration(new())).Model);
    }

    // The Fireflies read has its own operation and its own key, which defaults to the
    // calendar read's model; the daemon builds the Fireflies transcripts beside the Teams ones whenever the calendar is read.
    [Fact]
    public void The_fireflies_read_takes_operations_read_fireflies_model_by_default_the_calendar_reads_and_is_built_with_the_calendar()
    {
        var settings = CalendarSettings.Read(Configuration(new()));
        var chosen = CalendarSettings.Read(Configuration(new() { ["Operations:ReadFireflies:Model"] = "claude-haiku-5-5" }));
        var runner = new ClaudeCodeRunner(new RecordingProcess(), new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5));

        Assert.Equal(settings.Model, settings.FirefliesModel);
        Assert.Equal("claude-haiku-5-5", chosen.FirefliesModel);
        var port = settings.CreatePort(runner, Path.GetTempPath());
        Assert.Equal(("fireflies-transcripts", "Fireflies transcripts"), (port.Fireflies?.Name.Value, port.Fireflies?.DisplayName));
        Assert.Null((settings with { ReadEvery = TimeSpan.Zero }).CreatePort(runner, Path.GetTempPath()).Fireflies);
    }

    // The model of the extraction's call and of the match's call, each made once through the settings' operations.
    private static async Task<(string Extract, string Mentions)> ModelsCalledAsync(Dictionary<string, string?> values)
    {
        var process = new RecordingProcess();
        var settings = Assert.IsType<ClaudeSubscriptionExtractionSettings>(Read(values)) with
        {
            Runner = new ClaudeCodeRunner(process, new ClaudeCodeCli("claude", []), TimeSpan.FromMinutes(5)),
        };
        var operations = settings.CreateOperations();

        await operations.Extract.ExtractAsync(Text, TestContext.Current.CancellationToken);
        var extract = process.Models[^1];
        await operations.MatchMentions.MatchAsync(Mention, TestContext.Current.CancellationToken);

        return (extract, process.Models[^1]);
    }

    private static ExtractionSettings Read(Dictionary<string, string?> values) => ExtractionSettings.Read(Configuration(values));

    // A model the user never chose is a key left out, as in a loom.json that does not name it: a key given with a null value
    // would hide the shipped pin in appsettings.json, since a later configuration layer wins even with a null.
    private static Dictionary<string, string?> Chosen(string key, string? model) => model is null ? [] : new() { [key] = model };

    // The shipped pins (appsettings.json) under the user's values, as the daemon layers them, on the subscription.
    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Extraction:Provider"] = "ClaudeSubscription" })
            .AddInMemoryCollection(values)
            .Build();

    // Records the model of every call and answers as a Claude Code that failed: the operation reports it unavailable.
    private sealed class RecordingProcess : ICliProcess
    {
        private readonly List<string> _models = [];

        public IReadOnlyList<string> Models
        {
            get
            {
                lock (_models)
                {
                    return [.. _models];
                }
            }
        }

        public Task<CliResult> RunAsync(CliInvocation invocation, CancellationToken cancellationToken)
        {
            var at = invocation.Arguments.ToList().IndexOf("--model");
            lock (_models)
            {
                _models.Add(at >= 0 && at + 1 < invocation.Arguments.Count ? invocation.Arguments[at + 1] : "(no --model)");
            }

            return Task.FromResult(new CliResult(1, "", "recorded, not run", TimedOut: false));
        }
    }
}
