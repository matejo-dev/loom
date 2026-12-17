using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Host;
using Loom.Llm.ClaudeCode;
using Loom.Llm.Cursor;
using Microsoft.Extensions.Configuration;

namespace Loom.Scenarios.Tests;

/// <summary>Which extraction provider the daemon uses, and what it does with a value it cannot use.</summary>
public sealed class ExtractionSettingsTests
{
    private const string Endpoint = "https://loom-test.example.com/";

    [Fact]
    public void With_an_endpoint_and_a_key_the_extraction_runs_on_Foundry_with_the_pinned_deployment_and_model()
    {
        var settings = Read(new() { ["Extraction:Foundry:Endpoint"] = Endpoint, ["FoundryApiKey"] = "test-key" });

        var foundry = Assert.IsType<FoundryExtractionSettings>(settings);
        Assert.Equal(new Uri(Endpoint), foundry.Endpoint);
        Assert.Equal("gpt-6.1-terra", foundry.Deployment);
        Assert.Equal("gpt-6.1-terra-2026-10-26", foundry.ModelVersion);
        Assert.Equal("none", foundry.ReasoningEffort);
        Assert.Equal("test-key", foundry.ApiKey);
    }

    [Fact]
    public void Without_an_endpoint_the_daemon_starts_and_the_reason_names_the_key_to_set()
    {
        var settings = Read(new() { ["FoundryApiKey"] = "test-key" });

        var none = Assert.IsType<ExtractionNotConfigured>(settings);
        Assert.Contains("Extraction:Foundry:Endpoint", none.Reason, StringComparison.Ordinal);
        Assert.Contains("loom.json", none.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_api_key_the_daemon_starts_and_the_reason_names_the_secret_and_its_file()
    {
        var settings = Read(new() { ["Extraction:Foundry:Endpoint"] = Endpoint });

        var none = Assert.IsType<ExtractionNotConfigured>(settings);
        Assert.Contains("FoundryApiKey", none.Reason, StringComparison.Ordinal);
        Assert.Contains("secrets.json", none.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_provider_every_analysis_is_unavailable_with_the_reason_so_the_text_stays_pending()
    {
        var operation = new ExtractionNotConfigured("set Extraction:Foundry:Endpoint in loom.json").CreateOperation();

        var outcome = await operation.ExtractAsync(
            new ExtractionRequest(SourceKind.PastedText, DateTimeOffset.UnixEpoch, "context", "text", "Dario Conti"),
            TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionStatus.Unavailable, outcome.Status);
        Assert.Null(outcome.Result);
        Assert.Contains("set Extraction:Foundry:Endpoint in loom.json", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_provider_loom_does_not_know_stops_the_daemon_and_names_the_ones_it_knows()
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() =>
            Read(new() { ["Extraction:Provider"] = "OpenRouter", ["Extraction:Foundry:Endpoint"] = Endpoint, ["FoundryApiKey"] = "test-key" }));

        Assert.Contains("OpenRouter", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Foundry", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Anthropic", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ClaudeSubscription", ex.Message, StringComparison.Ordinal);
        Assert.Contains("File", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Cursor", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not an address")]
    [InlineData("loom-test.example.com")]
    [InlineData("http://loom-test.example.com/")]
    public void An_endpoint_that_is_not_an_https_address_stops_the_daemon(string endpoint)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() =>
            Read(new() { ["Extraction:Foundry:Endpoint"] = endpoint, ["FoundryApiKey"] = "test-key" }));

        Assert.Contains("Extraction:Foundry:Endpoint", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Extraction:Foundry:Deployment")]
    [InlineData("Extraction:Foundry:ModelVersion")]
    public void Without_a_pinned_deployment_or_model_version_the_daemon_does_not_start(string key)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() =>
            Read(new() { [key] = "", ["Extraction:Foundry:Endpoint"] = Endpoint, ["FoundryApiKey"] = "test-key" }));

        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_api_key_never_appears_in_the_settings_text()
    {
        var settings = Read(new() { ["Extraction:Foundry:Endpoint"] = Endpoint, ["FoundryApiKey"] = "secret-test-key" });

        Assert.DoesNotContain("secret-test-key", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void With_the_anthropic_key_the_extraction_runs_on_the_Anthropic_api_with_the_pinned_model()
    {
        var settings = Read(new() { ["Extraction:Provider"] = "Anthropic", ["AnthropicApiKey"] = "test-key" });

        var anthropic = Assert.IsType<AnthropicExtractionSettings>(settings);
        Assert.Equal("claude-sonnet-5-5", anthropic.Model);
        Assert.Equal("test-key", anthropic.ApiKey);
    }

    [Fact]
    public void Without_the_anthropic_key_the_daemon_starts_and_the_reason_names_the_secret_and_its_file()
    {
        var settings = Read(new() { ["Extraction:Provider"] = "Anthropic" });

        var none = Assert.IsType<ExtractionNotConfigured>(settings);
        Assert.Contains("AnthropicApiKey", none.Reason, StringComparison.Ordinal);
        Assert.Contains("secrets.json", none.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_anthropic_key_never_appears_in_the_settings_text()
    {
        var settings = Read(new() { ["Extraction:Provider"] = "Anthropic", ["AnthropicApiKey"] = "secret-test-key" });

        Assert.DoesNotContain("secret-test-key", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_subscription_mode_needs_no_key_and_runs_the_pinned_model_through_claude_on_the_path()
    {
        var settings = Read(new() { ["Extraction:Provider"] = "ClaudeSubscription" });

        var subscription = Assert.IsType<ClaudeSubscriptionExtractionSettings>(settings);
        Assert.Equal("claude-sonnet-5-5", subscription.Model);
        var onThePath = ClaudeCodeCli.FromSetting(null);
        Assert.Equal(onThePath.FileName, subscription.Cli.FileName);
        Assert.Equal(onThePath.LeadingArguments, subscription.Cli.LeadingArguments);
    }

    [Fact]
    public void The_subscription_mode_runs_the_cli_named_by_the_claude_code_setting()
    {
        var script = Path.Combine(Path.GetTempPath(), "npm", "node_modules", "@anthropic-ai", "claude-code", "cli.js");

        var settings = Read(new() { ["Extraction:Provider"] = "ClaudeSubscription", ["ClaudeCode:Cli"] = script });

        var subscription = Assert.IsType<ClaudeSubscriptionExtractionSettings>(settings);
        Assert.Equal("node", subscription.Cli.FileName);
        Assert.Equal([script], subscription.Cli.LeadingArguments);
    }

    [Fact]
    public void With_a_folder_the_file_mode_serves_recordings_from_it()
    {
        var folder = Path.Combine(Path.GetTempPath(), "loom-recordings");

        var settings = Read(new() { ["Extraction:Provider"] = "File", ["Extraction:File:Folder"] = folder });

        Assert.Equal(folder, Assert.IsType<FileExtractionSettings>(settings).Folder);
    }

    [Fact]
    public void Without_a_folder_the_file_mode_starts_and_the_reason_names_the_key_to_set()
    {
        var settings = Read(new() { ["Extraction:Provider"] = "File" });

        var none = Assert.IsType<ExtractionNotConfigured>(settings);
        Assert.Contains("Extraction:File:Folder", none.Reason, StringComparison.Ordinal);
        Assert.Contains("loom.json", none.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_relative_folder_for_the_file_mode_stops_the_daemon()
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() =>
            Read(new() { ["Extraction:Provider"] = "File", ["Extraction:File:Folder"] = "recordings" }));

        Assert.Contains("Extraction:File:Folder", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Anthropic", "Extraction:Anthropic:Model")]
    [InlineData("ClaudeSubscription", "Extraction:ClaudeSubscription:Model")]
    public void Without_its_pinned_model_a_provider_does_not_start(string provider, string key)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() =>
            Read(new() { ["Extraction:Provider"] = provider, [key] = "", ["AnthropicApiKey"] = "test-key" }));

        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_selected_providers_values_are_required()
    {
        var settings = Read(new()
        {
            ["Extraction:Provider"] = "Anthropic",
            ["AnthropicApiKey"] = "test-key",
            ["Extraction:Foundry:Deployment"] = "",
            ["Extraction:Foundry:ModelVersion"] = "",
            ["Extraction:ClaudeSubscription:Model"] = "",
        });

        Assert.IsType<AnthropicExtractionSettings>(settings);
    }

    [Theory]
    [InlineData("Foundry")]
    [InlineData("Anthropic")]
    [InlineData("ClaudeSubscription")]
    [InlineData("File")]
    [InlineData("Cursor")]
    public void Every_configured_provider_builds_its_extract_operation(string provider)
    {
        var settings = Read(new()
        {
            ["Extraction:Provider"] = provider,
            ["Extraction:Foundry:Endpoint"] = Endpoint,
            ["FoundryApiKey"] = "test-key",
            ["AnthropicApiKey"] = "test-key",
            ["CursorApiKey"] = "test-key",
            ["Extraction:File:Folder"] = Path.Combine(Path.GetTempPath(), "loom-recordings"),
        });

        Assert.IsNotType<ExtractionNotConfigured>(settings);
        Assert.NotNull(settings.CreateOperation());
    }

    [Fact]
    public void With_the_cursor_key_the_extraction_runs_on_the_pinned_cli_version_and_model_from_the_installers_folder()
    {
        var settings = Read(new() { ["Extraction:Provider"] = "Cursor", ["CursorApiKey"] = "test-key" });

        var cursor = Assert.IsType<CursorExtractionSettings>(settings);
        Assert.Equal("grok-4.7-high", cursor.Model);
        Assert.Equal("Grok 4.7 256K High", cursor.ModelName);
        Assert.Equal(CursorInstall.OnThisMachine("2026.11.05-86047df"), cursor.Install);
        Assert.Equal("test-key", cursor.ApiKey);
    }

    [Fact]
    public void Without_the_cursor_key_the_daemon_starts_and_the_reason_names_the_secret_and_its_file()
    {
        var settings = Read(new() { ["Extraction:Provider"] = "Cursor" });

        var none = Assert.IsType<ExtractionNotConfigured>(settings);
        Assert.Contains("CursorApiKey", none.Reason, StringComparison.Ordinal);
        Assert.Contains("secrets.json", none.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_cursor_key_never_appears_in_the_settings_text()
    {
        var settings = Read(new() { ["Extraction:Provider"] = "Cursor", ["CursorApiKey"] = "secret-test-key" });

        Assert.DoesNotContain("secret-test-key", settings.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Extraction:Cursor:Model")]
    [InlineData("Extraction:Cursor:ModelName")]
    [InlineData("Extraction:Cursor:Version")]
    public void Without_a_cursor_pin_the_daemon_does_not_start(string key)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() =>
            Read(new() { ["Extraction:Provider"] = "Cursor", [key] = "", ["CursorApiKey"] = "test-key" }));

        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
    }

    // The shipped pins (appsettings.json) under the user's values, as the daemon layers them.
    private static ExtractionSettings Read(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Extraction:Provider"] = "Foundry",
                ["Extraction:Foundry:Deployment"] = "gpt-6.1-terra",
                ["Extraction:Foundry:ModelVersion"] = "gpt-6.1-terra-2026-10-26",
                ["Extraction:Foundry:ReasoningEffort"] = "none",
                ["Extraction:Anthropic:Model"] = "claude-sonnet-5-5",
                ["Extraction:ClaudeSubscription:Model"] = "claude-sonnet-5-5",
                ["Extraction:Cursor:Model"] = "grok-4.7-high",
                ["Extraction:Cursor:ModelName"] = "Grok 4.7 256K High",
                ["Extraction:Cursor:Version"] = "2026.11.05-86047df",
            })
            .AddInMemoryCollection(values)
            .Build();
        return ExtractionSettings.Read(configuration);
    }
}
