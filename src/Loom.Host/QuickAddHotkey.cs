using System.Globalization;

namespace Loom.Host;

/// <summary>
/// The quick-add shortcut, setting <c>QuickAddHotkey</c>: the Windows tray registers it; the daemon only
/// checks its form when the panel writes it, so that <c>loom.json</c> never holds one the tray cannot read.
/// </summary>
internal static class QuickAddHotkey
{
    public const string Key = "QuickAddHotkey";

    public const string Default = "Ctrl+Alt+L";

    /// <summary>The value that turns the shortcut off: the tray registers none and gives no notice.</summary>
    public const string Off = "none";

    // In the order the written form gives them.
    private static readonly string[] Modifiers = ["Ctrl", "Alt", "Shift", "Win"];

    /// <summary>
    /// The shortcut in its one written form (<c>"ctrl + alt + l"</c> is <c>Ctrl+Alt+L</c>), or null when it is not one or
    /// more different modifiers among Ctrl, Alt, Shift and Win, then one key: a letter, a digit or F1 to F24, joined by
    /// <c>+</c>. Shift alone is refused: it would take a key from typing. <c>none</c>, in any case, is <see cref="Off"/>.
    /// </summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (string.Equals(text.Trim(), Off, StringComparison.OrdinalIgnoreCase))
        {
            return Off;
        }

        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        var modifiers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts[..^1])
        {
            var modifier = Array.Find(Modifiers, m => string.Equals(m, part, StringComparison.OrdinalIgnoreCase));
            if (modifier is null || !modifiers.Add(modifier))
            {
                return null;
            }
        }

        if (modifiers.Count == 1 && modifiers.Contains("Shift"))
        {
            return null;
        }

        return KeyName(parts[^1]) is { } key ? string.Join('+', Modifiers.Where(modifiers.Contains).Append(key)) : null;
    }

    /// <exception cref="DaemonConfigurationException">The shortcut set is not one the tray can register.</exception>
    public static void Check(IConfiguration configuration)
    {
        var text = configuration[Key];
        if (!string.IsNullOrWhiteSpace(text) && Normalize(text) is null)
        {
            throw new DaemonConfigurationException(
                $"{Key} \"{text}\" is not a shortcut loom can register: write modifiers among Ctrl, Alt, Shift and Win, then a "
                + $"letter, a digit or F1 to F24, joined by \"+\", for example \"{Default}\"; or \"{Off}\" for no shortcut.");
        }
    }

    private static string? KeyName(string text)
    {
        if (text.Length == 1 && char.IsAsciiLetterOrDigit(text[0]))
        {
            return new string(char.ToUpperInvariant(text[0]), 1);
        }

        return text.Length is 2 or 3
            && (text[0] is 'F' or 'f')
            && text[1] != '0'
            && int.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number is >= 1 and <= 24
                ? string.Create(CultureInfo.InvariantCulture, $"F{number}")
                : null;
    }
}
