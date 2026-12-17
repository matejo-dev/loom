using System.Net;
using System.Text;

namespace Loom.Scenarios.Tests;

public sealed class McpAccessTests : IDisposable
{
    private static readonly Uri Endpoint = new("http://127.0.0.1/mcp");

    private readonly DaemonFactory _daemon = new();

    public void Dispose() => _daemon.Dispose();

    [Fact]
    public async Task get_status_returns_the_start_time_of_the_daemon()
    {
        var startedAt = _daemon.Time.GetUtcNow();
        await using var mcp = await _daemon.ConnectAsync();
        _daemon.Time.Advance(TimeSpan.FromHours(3));

        var status = await mcp.CallAsync("get_status");

        Assert.Equal(startedAt, status.GetProperty("startedAt").GetDateTimeOffset());
        Assert.False(string.IsNullOrEmpty(status.GetProperty("version").GetString()));
    }

    [Fact]
    public async Task A_request_without_the_token_is_rejected()
    {
        var status = await PostInitializeAsync(authorization: null, origin: null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task A_request_with_a_wrong_token_is_rejected()
    {
        var status = await PostInitializeAsync(authorization: "Bearer not-the-token", origin: null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task A_request_from_a_non_loopback_origin_is_rejected_even_with_the_token()
    {
        var status = await PostInitializeAsync($"Bearer {_daemon.Token}", origin: "https://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, status);
    }

    [Fact]
    public async Task A_request_from_the_daemons_own_origin_with_the_token_is_accepted()
    {
        var status = await PostInitializeAsync($"Bearer {_daemon.Token}", origin: "http://127.0.0.1");

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task A_request_from_a_loopback_origin_on_another_port_is_rejected_even_with_the_token()
    {
        var status = await PostInitializeAsync($"Bearer {_daemon.Token}", origin: "http://localhost:3000");

        Assert.Equal(HttpStatusCode.Forbidden, status);
    }

    private async Task<HttpStatusCode> PostInitializeAsync(string? authorization, string? origin)
    {
        using var http = _daemon.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }
}
