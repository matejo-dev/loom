using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Loom.Host;

/// <summary>
/// The codes that open the panel signed in: given to an opener that presents the local
/// API token (<c>POST /tray/panel-code</c>), each random, kept in the daemon's memory only, good once and for
/// <see cref="Lifetime"/> (<c>GET /panel/login?code=…</c>). The browser carries a code in its address, never the token,
/// so the token never reaches the browser's history; a code left there is spent or expired.
/// </summary>
public sealed class PanelCodes(TimeProvider time)
{
    /// <summary>How long a code signs in after it was given.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _expiries = new(StringComparer.Ordinal);

    /// <summary>A new code: 256 random bits, written with the characters of an address only.</summary>
    public string Issue()
    {
        var now = time.GetUtcNow();

        // Codes never used are forgotten once expired, so that they do not pile up in a daemon that runs for weeks.
        foreach (var entry in _expiries)
        {
            if (entry.Value <= now)
            {
                _expiries.TryRemove(entry);
            }
        }

        var code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _expiries[code] = now + Lifetime;
        return code;
    }

    /// <summary>True when <paramref name="code"/> was given and is neither used nor expired; it is spent either way.</summary>
    public bool TryRedeem(string? code) =>
        code is { Length: > 0 } && _expiries.TryRemove(code, out var expires) && time.GetUtcNow() < expires;
}
