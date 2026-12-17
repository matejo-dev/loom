using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Loom.Host;

/// <summary>
/// The panel's session: the browser cannot read the local API token from the
/// secrets file, so the user enters it once and the daemon answers with the cookie <see cref="CookieName"/>, which the page
/// then sends instead of the token. Its value is an expiry and an HMAC-SHA256 of it keyed by the token: the daemon keeps no
/// session, so the cookie survives a restart of the daemon and dies with a new token or after <see cref="Lifetime"/>.
/// </summary>
public sealed class PanelSession(LocalApiTokenHolder token, TimeProvider time)
{
    /// <summary>The cookie's name.</summary>
    public const string CookieName = "loom_panel";

    /// <summary>How long a session lasts from the moment the token was entered.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    /// <summary>True when <paramref name="candidate"/> is the local API token, compared in fixed time.</summary>
    public bool IsToken(string? candidate) =>
        candidate is { Length: > 0 }
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(token.Value));

    /// <summary>
    /// Opens a session: sets the cookie, unreadable by the page's scripts (<c>HttpOnly</c>) and never sent with a request
    /// started by another site (<c>SameSite=Strict</c>).
    /// </summary>
    /// <remarks>
    /// The browser keeps the cookie for <see cref="Lifetime"/> from when it receives it (<c>Max-Age</c>, not an
    /// <c>Expires</c> date in the daemon's clock); the daemon refuses it after the expiry signed in its value.
    /// </remarks>
    public void Open(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var expires = time.GetUtcNow().Add(Lifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        response.Cookies.Append(CookieName, $"{expires}.{Sign(expires)}", Options(maxAge: Lifetime));
    }

    /// <summary>Closes the session: the browser drops the cookie.</summary>
    public static void Close(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Cookies.Delete(CookieName, Options(maxAge: null));
    }

    /// <summary>True when the request carries a cookie this daemon signed with its current token and not yet expired.</summary>
    public bool IsOpen(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Cookies[CookieName] is not { } value
            || value.Split('.') is not [var expires, var signature]
            || !long.TryParse(expires, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return false;
        }

        var signed = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature), Encoding.ASCII.GetBytes(Sign(expires)));
        return signed && time.GetUtcNow().ToUnixTimeSeconds() < seconds;
    }

    private string Sign(string expires) =>
        Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token.Value), Encoding.ASCII.GetBytes(expires)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static CookieOptions Options(TimeSpan? maxAge) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        MaxAge = maxAge,
        IsEssential = true,
    };
}
