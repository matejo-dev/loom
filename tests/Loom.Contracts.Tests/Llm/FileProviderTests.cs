using System.Text;
using Loom.Core.Extraction;
using Loom.Llm;
using Loom.Llm.FileMode;
using Loom.Testing;

namespace Loom.Contracts.Tests.Llm;

/// <summary>The file mode serves recorded answers by operation and source fingerprint.</summary>
public sealed class FileProviderTests : IDisposable
{
    private const string Operation = "loom_extraction";
    private readonly TempFolder _folder = new();

    [Fact]
    public void The_fingerprint_is_the_sha256_of_the_user_content_as_utf8_in_lowercase_hex()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", FileProvider.Fingerprint("abc"));
        Assert.Equal(64, FileProvider.Fingerprint("Perché è già").Length);
        Assert.NotEqual(FileProvider.Fingerprint("a\nb"), FileProvider.Fingerprint("a\r\nb"));
    }

    [Fact]
    public async Task A_recorded_json_answer_is_served_as_its_text_with_the_model_it_names()
    {
        Record("user content", """{"outcome":"ok","answer":{"steps":[]},"model":"gpt-5.4-2026-03-05"}""");

        var response = await Complete("user content");

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
        Assert.Equal("""{"steps":[]}""", response.Json);
        Assert.Equal("gpt-5.4-2026-03-05", response.Model);
    }

    [Fact]
    public async Task A_recorded_string_answer_is_served_verbatim_so_a_malformed_capture_stays_malformed()
    {
        Record("user content", """{"outcome":"ok","answer":"{\"steps\":[{\"act"}""");

        var response = await Complete("user content");

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
        Assert.Equal("""{"steps":[{"act""", response.Json);
        Assert.Equal(FileProvider.DefaultModel, response.Model);
    }

    [Theory]
    [InlineData("truncated", CompletionOutcome.Truncated)]
    [InlineData("refused", CompletionOutcome.Refused)]
    [InlineData("unavailable", CompletionOutcome.Unavailable)]
    public async Task A_recorded_failure_is_served_with_its_outcome_and_detail(string recorded, CompletionOutcome expected)
    {
        Record("user content", $$"""{"outcome":"{{recorded}}","answer":null,"detail":"recorded on 2026-11-07"}""");

        var response = await Complete("user content");

        Assert.Equal(expected, response.Outcome);
        Assert.Null(response.Json);
        Assert.Equal("recorded on 2026-11-07", response.Detail);
    }

    [Fact]
    public async Task Without_a_recording_the_answer_is_unavailable_and_names_the_file_expected()
    {
        var response = await Complete("never recorded");

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Contains(FileProvider.Fingerprint("never recorded") + ".json", response.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sequence_is_served_in_order_and_its_last_answer_repeats()
    {
        Record("user content", """{"outcome":"truncated","answer":null}""", sequence: 1);
        Record("user content", """{"outcome":"ok","answer":{"steps":[]}}""", sequence: 2);
        var provider = new FileProvider(_folder.Path);

        var first = await Complete("user content", provider);
        var second = await Complete("user content", provider);
        var third = await Complete("user content", provider);

        Assert.Equal(CompletionOutcome.Truncated, first.Outcome);
        Assert.Equal(CompletionOutcome.Ok, second.Outcome);
        Assert.Equal(CompletionOutcome.Ok, third.Outcome);
    }

    [Fact]
    public async Task Recordings_are_kept_apart_by_operation()
    {
        Record("user content", """{"outcome":"ok","answer":{"steps":[]}}""", operation: "loom_mention_matching");

        var response = await Complete("user content");

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
    }

    [Fact]
    public async Task A_recording_that_cannot_be_read_is_unavailable_and_names_the_file()
    {
        Record("user content", "not json");

        var response = await Complete("user content");

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Contains(FileProvider.Fingerprint("user content"), response.Detail, StringComparison.Ordinal);
    }

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task The_provider_is_named_file_and_not_billed_and_reports_no_usage()
    {
        Record("user content", """{"outcome":"ok","answer":{"steps":[]}}""");
        var provider = new FileProvider(_folder.Path);

        var response = await Complete("user content", provider);

        Assert.Equal(("File", ProviderBilling.None), (provider.Name, provider.Billing));
        Assert.Null(response.Usage);
    }

    private Task<StructuredCompletionResponse> Complete(string userContent, FileProvider? provider = null) =>
        (provider ?? new FileProvider(_folder.Path)).CompleteAsync(
            new StructuredCompletionRequest(Operation, "system prompt", userContent, "{}"),
            TestContext.Current.CancellationToken);

    private void Record(string userContent, string recording, int? sequence = null, string operation = Operation)
    {
        var folder = Path.Combine(_folder.Path, operation);
        Directory.CreateDirectory(folder);
        var name = FileProvider.Fingerprint(userContent) + (sequence is { } n ? $".{n}" : "") + ".json";
        File.WriteAllText(Path.Combine(folder, name), recording, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
