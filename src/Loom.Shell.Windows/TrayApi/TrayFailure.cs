using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Loom.Shell.Windows.TrayApi;

/// <summary>Why the daemon did not answer the tray, in the words of the icon's tooltip, which holds 127 characters.</summary>
internal static class TrayFailure
{
    /// <summary>The line for <paramref name="failure"/>, which a call of <see cref="TrayClient"/> threw.</summary>
    /// <remarks>
    /// The tray reads the token from <c>secrets.json</c> at every request and the daemon as it starts, so a 401 always means
    /// that the file does not hold the token in use. The daemon's own explanation needs the token to be asked for.
    /// </remarks>
    public static string Line(Exception failure) => failure switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } =>
            "loom refused the tray: secrets.json does not hold the LocalApiToken in use. Put back the one loom started with.",
        HttpRequestException { StatusCode: { } status } => string.Create(CultureInfo.InvariantCulture, $"loom answered {(int)status}."),
        JsonException => "loom answered something the tray cannot read.",
        _ => "loom is not answering.",
    };
}
