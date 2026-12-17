using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Loom.Host;

/// <summary>
/// <c>Loom.Host add "&lt;line&gt;"</c> (<c>loom add</c> on Linux): writes something down in one
/// line through the running daemon, as the capture box does, and prints what loom read in it; with <c>--preview</c> it only
/// prints the reading. Like <c>open</c> it starts no daemon, reads the configuration as the daemon does and reaches the daemon
/// on its port with the local API token (<see cref="LocalDaemon"/>).
/// </summary>
/// <param name="http">The client that reaches the daemon.</param>
public sealed class TerminalCapture(HttpClient http)
{
    private const string PreviewFlag = "--preview";

    /// <summary>The verb as the executable runs it: <paramref name="args"/> are the line, <c>--preview</c> and configuration.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        var parsed = Arguments(args);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        return await new TerminalCapture(http)
            .AddAsync(PanelOpener.Configuration([.. parsed.Settings]), parsed.Line, parsed.Preview, Console.Out, Console.Error, CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Splits the arguments after the verb: <c>--preview</c>; the daemon's configuration, an argument that starts with
    /// <c>-</c> (<c>--Port=47900</c>); and the line, every other argument joined by one space, so that both
    /// <c>add "call Luca tomorrow"</c> and <c>add call Luca tomorrow</c> write the same line.
    /// </summary>
    public static AddArguments Arguments(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var preview = args.Any(a => string.Equals(a, PreviewFlag, StringComparison.OrdinalIgnoreCase));
        var settings = args.Where(a => a.StartsWith('-') && !string.Equals(a, PreviewFlag, StringComparison.OrdinalIgnoreCase)).ToList();
        var line = string.Join(' ', args.Where(a => !a.StartsWith('-')));
        return new AddArguments(line, preview, settings);
    }

    /// <summary>
    /// Writes <paramref name="line"/> down, or with <paramref name="preview"/> only reads it, and prints the reading on
    /// <paramref name="output"/>: 0 when done, 1 with the reason on <paramref name="error"/> when the daemon does not answer,
    /// refuses the token or refuses the line, 2 with the usage for an empty line.
    /// </summary>
    public async Task<int> AddAsync(
        IConfiguration configuration, string line, bool preview, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (string.IsNullOrWhiteSpace(line))
        {
            await error.WriteLineAsync("loom add needs the line to write down.").ConfigureAwait(false);
            return LoomVerbs.Usage(error);
        }

        var local = new LocalDaemon(http, configuration);
        var path = preview ? TrayApi.Prefix + "/capture/preview" : TrayApi.Prefix + "/capture";
        using var body = JsonContent.Create(new TrayCapture(line, null, null), options: LoomJson.Options);
        try
        {
            using var response = await local.SendAsync(HttpMethod.Post, path, body, error, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                return 1;
            }

            if (!response.IsSuccessStatusCode)
            {
                await error.WriteLineAsync(await ReasonAsync(response, local.Address, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
                return 1;
            }

            var reading = (await response.Content.ReadFromJsonAsync<ReadingOnly>(LoomJson.Options, cancellationToken).ConfigureAwait(false))?.Reading;
            if (reading is null)
            {
                await error.WriteLineAsync($"loom on {local.Address} answered something loom add cannot read.").ConfigureAwait(false);
                return 1;
            }

            await output.WriteLineAsync(preview ? reading : $"Saved: {reading}").ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            await error.WriteLineAsync($"loom on {local.Address} did not answer as loom add expects ({ex.Message}).").ConfigureAwait(false);
            return 1;
        }
    }

    // A refusal says why (a problem's detail); anything else says its status.
    private static async Task<string> ReasonAsync(HttpResponseMessage response, Uri daemon, CancellationToken cancellationToken)
    {
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
        {
            try
            {
                using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                if (problem.RootElement.TryGetProperty("detail", out var detail) && detail.GetString() is { Length: > 0 } reason)
                {
                    return reason;
                }
            }
            catch (JsonException)
            {
                // Not a problem document: the status says it.
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"loom on {daemon} answered {(int)response.StatusCode}.");
    }

    // What both answers carry: the line's reading in words.
    private sealed record ReadingOnly(string? Reading);
}

/// <summary>The arguments of <c>add</c>, split.</summary>
/// <param name="Line">The line to write down; empty when none was given.</param>
/// <param name="Preview">True with <c>--preview</c>: the line is only read.</param>
/// <param name="Settings">The daemon's configuration given on the command line, as <c>open</c> takes it.</param>
public sealed record AddArguments(string Line, bool Preview, IReadOnlyList<string> Settings);
