using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Loom.Core.Extraction;
using Loom.Llm;
using Loom.Llm.AnthropicApi;

namespace Loom.Contracts.Tests.Llm;

/// <summary>
/// Recorded: how the Anthropic provider builds its Messages API request and maps HTTP responses to outcomes.
/// The response bodies are hand-written in the shape the Messages API returns.
/// </summary>
public class AnthropicProviderTests
{
    private const string Model = "claude-haiku-5-5";
    private static readonly StructuredCompletionRequest Request = new(
        "loom_extraction", "system prompt", "user content",
        """{"type":"object","properties":{"steps":{"type":"array"}},"required":["steps"],"additionalProperties":false}""");

    [Fact]
    public async Task A_completed_answer_is_ok_with_the_reported_model_and_usage_including_cached_input()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Message("end_turn", """{\"steps\":[]}"""));

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
        Assert.Equal("""{"steps":[]}""", response.Json);
        Assert.Equal(Model, response.Model);
        // The API reports its input apart from the cache reads and writes, and no cost.
        Assert.Equal(new CompletionUsage(InputTokens: 900, CacheReadTokens: 50, CacheWriteTokens: 100, OutputTokens: 20, CostUsd: null), response.Usage);
    }

    [Fact]
    public async Task The_request_goes_to_the_messages_api_with_the_key_the_model_and_the_schema_as_structured_output()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Message("end_turn", "{}"));

        await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(new Uri("https://api.anthropic.com/v1/messages"), handler.LastUri);
        Assert.Equal("test-key", handler.LastApiKey);
        var body = JsonNode.Parse(handler.LastBody!)!;
        Assert.Equal(Model, body["model"]!.GetValue<string>());
        Assert.True(body["max_tokens"]!.GetValue<int>() > 0);
        Assert.Equal("system prompt", Text(body["system"]));
        var message = Assert.Single(body["messages"]!.AsArray());
        Assert.Equal("user", message!["role"]!.GetValue<string>());
        Assert.Equal("user content", Text(message["content"]));
        var format = body["output_config"]!["format"]!;
        Assert.Equal("json_schema", format["type"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Request.JsonSchema), format["schema"]));
    }

    [Fact]
    public async Task An_answer_cut_by_the_token_limit_is_truncated()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Message("max_tokens", """{\"steps\":[{\"act"""));

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Truncated, response.Outcome);
        Assert.Null(response.Json);
    }

    [Fact]
    public async Task A_refusal_is_refused()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Message("refusal", text: null));

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Refused, response.Outcome);
        Assert.Null(response.Json);
    }

    [Fact]
    public async Task A_rejected_call_is_unavailable_not_bad_output()
    {
        var handler = new StubHandler(HttpStatusCode.Unauthorized,
            """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"},"request_id":"req_1"}""");

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Contains("invalid x-api-key", response.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_network_failure_is_unavailable()
    {
        var response = await Provider(new FailingHandler()).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
    }

    [Fact]
    public async Task An_answer_from_the_pinned_model_is_ok()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Message("end_turn", "{}"));

        var response = await Provider(handler, pinnedModel: Model).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
    }

    [Fact]
    public async Task An_answer_from_another_model_than_the_pinned_one_is_unavailable_and_names_both()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Message("end_turn", "{}"));

        var response = await Provider(handler, pinnedModel: "claude-sonnet-5-5").CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Null(response.Json);
        Assert.Contains(Model, response.Detail, StringComparison.Ordinal);
        Assert.Contains("claude-sonnet-5-5", response.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void The_provider_is_named_anthropic_and_billed_per_token()
    {
        using var provider = Provider(new StubHandler(HttpStatusCode.OK, Message("end_turn", "{}")));

        Assert.Equal(("Anthropic", ProviderBilling.PerToken), (provider.Name, provider.Billing));
    }

    private static AnthropicProvider Provider(HttpMessageHandler handler, string? pinnedModel = null) =>
        new(Model, "test-key", pinnedModel, new HttpClient(handler), maxRetries: 0);

    // The callers pass text already escaped for a JSON string; null leaves the content empty.
    private static string Message(string stopReason, string? text) => $$$"""
        {"id":"msg_01","type":"message","role":"assistant","model":"{{{Model}}}",
         "content":[{{{(text is null ? "" : $$"""{"type":"text","text":"{{text}}"}""")}}}],
         "stop_reason":"{{{stopReason}}}","stop_sequence":null,
         "usage":{"input_tokens":900,"cache_creation_input_tokens":100,"cache_read_input_tokens":50,"output_tokens":20}}
        """;

    // A string, or an array of text blocks: the API accepts both, so the test does not depend on the SDK's choice.
    private static string Text(JsonNode? node) => node switch
    {
        JsonValue value => value.GetValue<string>(),
        JsonArray blocks => string.Concat(blocks.Select(b => b!["text"]!.GetValue<string>())),
        _ => throw new InvalidOperationException($"not text: {node?.ToJsonString()}"),
    };

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        public string? LastBody { get; private set; }

        public string? LastApiKey { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            // The SDK sends the key either as x-api-key or, with API version 2026-10-21, as a bearer token.
            LastApiKey = request.Headers.TryGetValues("x-api-key", out var keys) ? keys.Single()
                : request.Headers.Authorization is { Scheme: "Bearer" } bearer ? bearer.Parameter
                : null;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("No such host is known. (api.anthropic.com:443)");
    }
}
