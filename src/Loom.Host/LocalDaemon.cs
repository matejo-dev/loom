using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace Loom.Host;

/// <summary>
/// The running daemon as the executable's verbs reach it: on <c>127.0.0.1</c> at the
/// port the configuration names, with the local API token where the daemon keeps it, both read as the daemon reads them
/// (<see cref="LoomConfiguration"/>). The token never leaves this process and the daemon, and is never written out.
/// </summary>
/// <param name="http">The client that reaches the daemon.</param>
/// <param name="configuration">The configuration as the daemon reads it.</param>
internal sealed class LocalDaemon(HttpClient http, IConfiguration configuration)
{
    /// <summary>The daemon's address, <c>http://127.0.0.1:&lt;port&gt;/</c>.</summary>
    public Uri Address { get; } = new(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{LoomConfiguration.Port(configuration)}/"));

    private string SecretsFile => LoomPaths.Resolve(configuration).SecretsFile;

    /// <summary>
    /// Sends a request with the token and answers the daemon's response, whatever its status but 401; or null, the reason
    /// written on <paramref name="error"/>, when no token was ever written, nothing answers, or the token is refused.
    /// </summary>
    public async Task<HttpResponseMessage?> SendAsync(
        HttpMethod method, string path, HttpContent? content, TextWriter error, CancellationToken cancellationToken)
    {
        if (configuration[LocalApiToken.Key] is not { Length: > 0 } token)
        {
            // The daemon writes its token at its first start: none means it never ran with this configuration folder.
            await error.WriteLineAsync($"{PanelOpener.NotRunning}: there is no local API token in {SecretsFile}.").ConfigureAwait(false);
            return null;
        }

        using var request = new HttpRequestMessage(method, new Uri(Address, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await error.WriteLineAsync($"{PanelOpener.NotRunning} on {Address}.").ConfigureAwait(false);
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            await error.WriteLineAsync(
                $"loom on {Address} refused the local API token in {SecretsFile}: is it started with another LOOM_CONFIG_DIR?").ConfigureAwait(false);
            return null;
        }

        return response;
    }
}
