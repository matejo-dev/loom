using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Loom.Host;

/// <summary>
/// <c>Loom.Host open</c>, the panel's opener on every system: it starts no daemon. It
/// reads the configuration as the daemon does (<see cref="LoomConfiguration"/>), asks the daemon on its port for a code
/// with the local API token, and opens the browser on <c>/panel/login?code=…</c>, which signs it in. The token never
/// leaves this process and the daemon, and is never written out.
/// </summary>
/// <param name="http">The client that reaches the daemon.</param>
/// <param name="openBrowser">Opens an address in the user's browser; <see cref="OpenInBrowser"/> outside tests.</param>
public sealed class PanelOpener(HttpClient http, Action<Uri> openBrowser)
{
    /// <summary>What the opener prints, then exits 1, when the daemon does not answer.</summary>
    public const string NotRunning = "loom is not running";

    /// <summary>The verb as the executable runs it: <paramref name="args"/> are configuration, as the daemon's are.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        return await new PanelOpener(http, OpenInBrowser).OpenAsync(Configuration(args), Console.Error, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The configuration as the daemon reads it: <c>appsettings.json</c> beside the executable, the environment and
    /// <paramref name="args"/>, then the user's files and the <c>LOOM_</c> variables.
    /// </summary>
    public static IConfiguration Configuration(string[] args) => Manager(args);

    // The same, as the object the daemon's start changes when it makes the store the source of the settings.
    internal static ConfigurationManager Manager(string[] args)
    {
        var configuration = new ConfigurationManager();
        configuration
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args);
        LoomConfiguration.AddUserSources(configuration);
        return configuration;
    }

    /// <summary>Opens the panel signed in: 0 when the browser was asked to open it, 1 with a message otherwise.</summary>
    public async Task<int> OpenAsync(IConfiguration configuration, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(error);

        var local = new LocalDaemon(http, configuration);
        var daemon = local.Address;
        string? code;
        try
        {
            using var response = await local.SendAsync(HttpMethod.Post, TrayApi.PanelCodePath, null, error, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                return 1;
            }

            if (!response.IsSuccessStatusCode)
            {
                await error.WriteLineAsync(string.Create(
                    CultureInfo.InvariantCulture, $"loom on {daemon} answered {(int)response.StatusCode} when asked for the panel.")).ConfigureAwait(false);
                return 1;
            }

            code = (await response.Content.ReadFromJsonAsync<PanelCode>(LoomJson.Options, cancellationToken).ConfigureAwait(false))?.Code;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await error.WriteLineAsync($"{NotRunning} on {daemon}.").ConfigureAwait(false);
            return 1;
        }
        catch (JsonException)
        {
            code = null;
        }

        if (string.IsNullOrEmpty(code))
        {
            await error.WriteLineAsync($"loom on {daemon} answered something loom open cannot read.").ConfigureAwait(false);
            return 1;
        }

        var login = new Uri(daemon, $"{PanelApi.LoginPath}?code={Uri.EscapeDataString(code)}");
        try
        {
            openBrowser(login);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // The code is good once and for a minute, so the address can be shown: it is not the token.
            await error.WriteLineAsync($"No browser could be opened ({ex.Message}). Open this address within a minute: {login}").ConfigureAwait(false);
            return 1;
        }

        return 0;
    }

    /// <summary>Opens <paramref name="address"/> in the user's browser: the shell on Windows, <c>open</c> on macOS, <c>xdg-open</c> elsewhere.</summary>
    public static void OpenInBrowser(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            start = new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true };
        }
        else
        {
            start = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
            start.ArgumentList.Add(address.AbsoluteUri);
        }

        using var process = Process.Start(start);
    }
}

/// <summary>What <c>POST /tray/panel-code</c> answers: a code good once and for a minute.</summary>
public sealed record PanelCode(string Code);
