using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Loom.Testing;

/// <summary>
/// Linear's GraphQL API as the key route sees it, in memory: an
/// <see cref="HttpMessageHandler"/> that answers each request by the name of the operation its query document declares
/// (<c>query Teams …</c> is <c>Teams</c>), with the answers the test scripts, served in order, the last one repeating. A request
/// whose operation is not scripted is answered 500. It records every request, with its method, address, <c>Authorization</c>
/// header and body. The shapes it serves are the test's, written from Linear's documentation.
/// </summary>
public sealed partial class FakeLinearApi : HttpMessageHandler
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<FakeLinearAnswer>> _answers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FakeLinearAnswer> _last = new(StringComparer.Ordinal);
    private readonly List<FakeLinearRequest> _requests = [];

    /// <summary>Every request received, in order.</summary>
    public IReadOnlyList<FakeLinearRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>The requests of <paramref name="operation"/> are answered <paramref name="answers"/>, in order, the last one repeating.</summary>
    public FakeLinearApi Answers(string operation, params FakeLinearAnswer[] answers)
    {
        ArgumentOutOfRangeException.ThrowIfZero(answers.Length);
        lock (_lock)
        {
            _answers[operation] = new Queue<FakeLinearAnswer>(answers);
            _last.Remove(operation);
        }

        return this;
    }

    /// <summary>The requests of <paramref name="operation"/> are answered 200 with <paramref name="body"/>.</summary>
    public FakeLinearApi Answers(string operation, string body) => Answers(operation, new FakeLinearAnswer(HttpStatusCode.OK, body));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var operation = OperationOf(body);
        FakeLinearAnswer answer;
        lock (_lock)
        {
            _requests.Add(new FakeLinearRequest(
                request.Method, request.RequestUri!, request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : null, body, operation));
            if (operation is not null && _answers.TryGetValue(operation, out var queue) && queue.Count > 0)
            {
                answer = queue.Dequeue();
                _last[operation] = answer;
            }
            else
            {
                answer = operation is not null && _last.TryGetValue(operation, out var last)
                    ? last
                    : new FakeLinearAnswer(HttpStatusCode.InternalServerError, """{"errors":[{"message":"the fake has no answer"}]}""");
            }
        }

        var response = new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") };
        if (answer.RetryAfter is { } wait)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
        }

        return response;
    }

    // The operation the query document declares: "query Teams { … }" is Teams; null for a body that is not a GraphQL request.
    private static string? OperationOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("query", out var query) && query.ValueKind == JsonValueKind.String
                && OperationName().Match(query.GetString()!) is { Success: true } match
                    ? match.Groups[1].Value
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^\s*(?:query|mutation)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex OperationName();
}

/// <summary>One scripted answer of <see cref="FakeLinearApi"/>.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Body">The JSON body.</param>
/// <param name="RetryAfter">The <c>Retry-After</c> header, if any.</param>
public sealed record FakeLinearAnswer(HttpStatusCode Status, string Body, TimeSpan? RetryAfter = null);

/// <summary>One request <see cref="FakeLinearApi"/> received.</summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Uri">The address.</param>
/// <param name="Authorization">The <c>Authorization</c> header as sent, or null.</param>
/// <param name="Body">The body as sent.</param>
/// <param name="Operation">The operation its query document declares, or null.</param>
public sealed record FakeLinearRequest(HttpMethod Method, Uri Uri, string? Authorization, string Body, string? Operation);
