using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Loom.Core.Extraction;
using Loom.Llm;
using Loom.Llm.Foundry;

namespace Loom.Contracts.Tests.Llm;

/// <summary>
/// Recorded: how the Foundry provider builds its request and maps HTTP responses to outcomes.
/// The response bodies are hand-written in the shape the v1 chat completions endpoint returns.
/// </summary>
public class FoundryProviderTests
{
    private static readonly StructuredCompletionRequest Request = new("loom_extraction", "system prompt", "user content", """{"type":"object"}""");

    [Fact]
    public async Task A_completed_answer_is_ok_with_the_reported_model_and_usage()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("stop", content: """{\"steps\":[]}"""));

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
        Assert.Equal("""{"steps":[]}""", response.Json);
        Assert.Equal("gpt-5.4-2026-03-05", response.Model);
        // The prompt tokens include the cached ones, which the service reports apart; it reports no cache write and no cost.
        Assert.Equal(new CompletionUsage(InputTokens: 300, CacheReadTokens: 600, CacheWriteTokens: null, OutputTokens: 20, CostUsd: null), response.Usage);
    }

    [Fact]
    public async Task The_request_goes_to_the_v1_endpoint_with_a_strict_json_schema()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("stop", content: "{}"));

        await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(new Uri("https://loom-test.example.com/openai/v1/chat/completions"), handler.LastUri);
        var body = JsonNode.Parse(handler.LastBody!)!;
        Assert.Equal("gpt-5.4", body["model"]!.GetValue<string>());
        Assert.Equal("json_schema", body["response_format"]!["type"]!.GetValue<string>());
        Assert.True(body["response_format"]!["json_schema"]!["strict"]!.GetValue<bool>());
        Assert.Equal("loom_extraction", body["response_format"]!["json_schema"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task No_reasoning_effort_is_sent_unless_one_is_set()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("stop", content: "{}"));

        await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Null(JsonNode.Parse(handler.LastBody!)!["reasoning_effort"]);
    }

    [Fact]
    public async Task A_set_reasoning_effort_is_sent_with_the_request()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("stop", content: "{}"));

        await Provider(handler, reasoningEffort: "medium").CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal("medium", JsonNode.Parse(handler.LastBody!)!["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_answer_cut_by_the_token_limit_is_truncated()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("length", content: """{\"steps\":[{\"act"""));

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Truncated, response.Outcome);
        Assert.Null(response.Json);
    }

    [Fact]
    public async Task A_refusal_is_refused()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("stop", content: null, refusal: "I can't help with that."));

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Refused, response.Outcome);
    }

    [Fact]
    public async Task An_input_blocked_by_the_content_filter_is_refused()
    {
        var handler = new StubHandler(HttpStatusCode.BadRequest,
            """{"error":{"message":"The response was filtered","type":null,"param":"prompt","code":"content_filter","status":400}}""");

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Refused, response.Outcome);
    }

    [Fact]
    public async Task A_rejected_call_is_unavailable_not_bad_output()
    {
        var handler = new StubHandler(HttpStatusCode.Unauthorized,
            """{"error":{"code":"401","message":"Access denied due to invalid subscription key."}}""");

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
    }

    [Fact]
    public async Task An_answer_from_the_pinned_model_is_ok()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("stop", content: "{}"));

        var response = await Provider(handler, pinnedModel: "gpt-5.4-2026-03-05").CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Ok, response.Outcome);
    }

    [Fact]
    public async Task An_answer_from_another_model_than_the_pinned_one_is_unavailable_and_names_both()
    {
        // The deployment was upgraded behind loom's back: its output was never measured, so it is not used.
        var handler = new StubHandler(HttpStatusCode.OK, Completion("stop", content: "{}"));

        var response = await Provider(handler, pinnedModel: "gpt-5.4-2025-12-01").CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(CompletionOutcome.Unavailable, response.Outcome);
        Assert.Null(response.Json);
        Assert.Contains("gpt-5.4-2026-03-05", response.Detail, StringComparison.Ordinal);
        Assert.Contains("gpt-5.4-2025-12-01", response.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_without_cached_token_details_reports_its_prompt_tokens_as_input_and_its_cache_read_as_not_reported()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("stop", content: "{}", cachedDetails: false));

        var response = await Provider(handler).CompleteAsync(Request, TestContext.Current.CancellationToken);

        Assert.Equal(new CompletionUsage(InputTokens: 900, CacheReadTokens: null, CacheWriteTokens: null, OutputTokens: 20, CostUsd: null), response.Usage);
    }

    [Fact]
    public void The_provider_is_named_foundry_and_billed_per_token()
    {
        var provider = Provider(new StubHandler(HttpStatusCode.OK, Completion("stop", content: "{}")));

        Assert.Equal(("Foundry", ProviderBilling.PerToken), (provider.Name, provider.Billing));
    }

    private static FoundryProvider Provider(StubHandler handler, string? pinnedModel = null, string? reasoningEffort = null) =>
        new(new Uri("https://loom-test.example.com/"), "gpt-5.4", "test-key", pinnedModel,
            new HttpClientPipelineTransport(new HttpClient(handler)), reasoningEffort);

    private static string Completion(string finishReason, string? content, string? refusal = null, bool cachedDetails = true) => $$$"""
        {"id":"chatcmpl-1","object":"chat.completion","created":1762246800,"model":"gpt-5.4-2026-03-05",
         "choices":[{"index":0,"finish_reason":"{{{finishReason}}}",
                     "message":{"role":"assistant","content":{{{Quoted(content)}}},"refusal":{{{Quoted(refusal)}}}}}],
         "usage":{"prompt_tokens":900,{{{(cachedDetails ? CachedDetails : "")}}}"completion_tokens":20,"total_tokens":920}}
        """;

    private const string CachedDetails = "\"prompt_tokens_details\":{\"cached_tokens\":600},";

    // The callers pass content already escaped for a JSON string.
    private static string Quoted(string? s) => s is null ? "null" : $"\"{s}\"";

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
