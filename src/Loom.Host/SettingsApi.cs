using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Loom.Host;

/// <summary>
/// The Settings tab's routes, under the tray API and its access rules: the token or the panel's
/// cookie, <c>Host</c> and <c>Origin</c> checked.
/// </summary>
public static class SettingsApi
{
    /// <summary>
    /// The mark a restart asked from the panel leaves in the data folder as the daemon stops: the
    /// Windows tray, which sees the daemon stop, starts it again when it finds the mark, and takes it then. Its name is
    /// also in the tray's <c>RestartMarker</c>, which references no project of the daemon's.
    /// </summary>
    public const string RestartMarkFile = "loom.restart";

    /// <summary>
    /// Maps <c>GET /tray/settings</c> (200 with every setting, its value in use, where it comes from, when a change applies
    /// and the value saved for the next start, and where the settings come from); <c>GET /tray/settings/source</c> (200 with
    /// <c>{source, reason, line, secrets}</c>, the line the tray's tooltip gains on the fallback, and whether <c>secrets.json</c>
    /// changed since the start); <c>PUT /tray/settings</c> with
    /// <c>{"values": {"&lt;key&gt;": value}}</c>, a text, a list of texts, or null to clear and so reset to the default (200
    /// with the settings once they are saved, in the store then its copy <c>loom.json</c>, or in <c>loom.json</c> on the
    /// fallback; 400 with
    /// <c>{"reasons": [{"key", "reason"}]}</c> and nothing written when any value is refused, a key that is not a setting
    /// or one the environment sets included); <c>POST /tray/restart</c> (202, then the daemon stops, leaving
    /// <see cref="RestartMarkFile"/>).
    /// </summary>
    public static void MapSettings(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var tray = endpoints.MapGroup(TrayApi.Prefix).WithLocalCredential(LocalCredential.TokenOrPanelSession);

        tray.MapGet("/settings", (PanelSettings settings) => Results.Json(settings.Read(), LoomJson.Options));

        // Where the settings come from, for the tray's tooltip: a line of the daemon's on the fallback.
        // And whether secrets.json changed since the daemon started.
        tray.MapGet("/settings/source", (SettingsOrigin origin, SecretsFileChange secrets) =>
            Results.Json(new SettingsSourceAnswer(origin.Source, origin.Reason, origin.TrayLine, secrets.Now()), LoomJson.Options));

        tray.MapPut("/settings", async (HttpRequest request, PanelSettings settings, CancellationToken cancellationToken) =>
        {
            SettingsRequest? body;
            try
            {
                body = await request.ReadFromJsonAsync<SettingsRequest>(LoomJson.Options, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                return Refused([new SettingReason(null, ex.Message)]);
            }

            if (body?.Values is not { } values)
            {
                return Refused([new SettingReason(null, "The change names its settings under \"values\".")]);
            }

            var change = await settings.ChangeAsync(values, cancellationToken).ConfigureAwait(false);
            return change.Page is { } page ? Results.Json(page, LoomJson.Options) : Refused(change.Reasons);
        });

        // Restart: the panel's, so the cookie is enough, unlike "Quit loom". The mark is left first, so
        // that the tray finds it once the daemon has stopped; without it the daemon is not stopped.
        tray.MapPost("/restart", (HttpContext context, LoomPaths paths, TimeProvider time, IHostApplicationLifetime lifetime, ILoggerFactory loggers) =>
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(paths.DataDir, RestartMarkFile),
                    string.Create(CultureInfo.InvariantCulture, $"restart asked at {time.GetUtcNow():O}\n"),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Problem(
                    detail: $"loom could not leave the mark of a restart in its data folder ({ex.Message}); it keeps running.",
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            var logger = loggers.CreateLogger(typeof(SettingsApi).FullName!);
            DaemonLog.RestartAsked(logger);
            context.Response.OnCompleted(() =>
            {
                lifetime.StopApplication();
                return Task.CompletedTask;
            });
            return Results.Accepted();
        });
    }

    /// <summary>
    /// Removes a restart mark left by a daemon that stopped before this one started: the tray takes the mark when it starts
    /// the daemon again, so one still here belongs to a restart nobody followed (no tray, or a daemon started by hand), and
    /// must not make a tray restart a later stop.
    /// </summary>
    public static void ForgetRestart(LoomPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        try
        {
            File.Delete(Path.Combine(paths.DataDir, RestartMarkFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left: at worst a tray starts this daemon again once after a later stop.
        }
    }

    private static IResult Refused(IReadOnlyList<SettingReason> reasons) =>
        Results.Json(new SettingsRefusal(reasons), LoomJson.Options, statusCode: StatusCodes.Status400BadRequest);
}

/// <summary>
/// What <c>GET /tray/settings/source</c> answers: <c>store</c> or <c>loom.json</c>, the reason of the fallback, and the line
/// the tray's tooltip gains then; reason and line are null while the store is the source. <paramref name="Secrets"/> is
/// null while <c>secrets.json</c> holds what it held as the daemon started.
/// </summary>
public sealed record SettingsSourceAnswer(string Source, string? Reason, string? Line, SecretsChangeAnswer? Secrets);

/// <summary>What the Settings tab sends: the values changed, by setting key.</summary>
public sealed record SettingsRequest(Dictionary<string, JsonNode?>? Values);

/// <summary>Why a change was refused, one reason per value refused; nothing was written.</summary>
public sealed record SettingsRefusal(IReadOnlyList<SettingReason> Reasons);
