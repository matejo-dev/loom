using System.Globalization;

namespace Loom.Shell.Windows.TrayApi;

/// <summary>
/// A shortcut as the setting <c>QuickAddHotkey</c> writes it, "Ctrl+Alt+L": modifiers among
/// <c>Ctrl</c>, <c>Alt</c>, <c>Shift</c> and <c>Win</c>, each at most once, then one key, a letter, a digit or <c>F1</c> to
/// <c>F24</c>, joined by <c>+</c>, any case. At least one of <c>Ctrl</c>, <c>Alt</c> and <c>Win</c> is required, so that
/// the shortcut never takes a key the user types (a bare "L" or "Shift+L"). <c>none</c>, in any case, turns it off.
/// </summary>
/// <param name="Modifiers">Windows' modifier flags (<c>MOD_ALT</c>, <c>MOD_CONTROL</c>, <c>MOD_SHIFT</c>, <c>MOD_WIN</c>).</param>
/// <param name="Key">The key's virtual-key code.</param>
/// <param name="Text">The shortcut as the menu shows it, its modifiers always in the order Ctrl, Alt, Shift, Win.</param>
internal sealed record Shortcut(uint Modifiers, uint Key, string Text)
{
    /// <summary>The shortcut when the setting is not there.</summary>
    public const string Default = "Ctrl+Alt+L";

    private const uint Alt = 0x1;
    private const uint Control = 0x2;
    private const uint Shift = 0x4;
    private const uint Win = 0x8;

    private static readonly (string Name, uint Flag)[] Names = [("Ctrl", Control), ("Alt", Alt), ("Shift", Shift), ("Win", Win)];

    /// <summary>The value that turns the shortcut off, in any case: no shortcut is registered and no notice is given.</summary>
    public const string Off = "none";

    /// <summary>True when <paramref name="text"/> turns the shortcut off (<see cref="Off"/>, in any case, spaces around).</summary>
    public static bool IsOff(string text) => string.Equals(text?.Trim(), Off, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when two values of the setting give the tray the same thing to do: the same shortcut, none both times, or, for
    /// a value that is neither, the same text (its notice was already given). The tray reads the setting again each time it
    /// starts the daemon and registers the shortcut again only when it changed.
    /// </summary>
    public static bool SameSetting(string before, string after)
    {
        if (IsOff(before) || IsOff(after))
        {
            return IsOff(before) && IsOff(after);
        }

        return (Parse(before), Parse(after)) switch
        {
            ({ } one, { } other) => one == other,
            (null, null) => string.Equals(before.Trim(), after.Trim(), StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>The shortcut <paramref name="text"/> writes, or null when it is not one as described above.</summary>
    public static Shortcut? Parse(string text)
    {
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts.Any(p => p.Length == 0))
        {
            return null;
        }

        uint modifiers = 0;
        foreach (var part in parts[..^1])
        {
            var flag = Names.FirstOrDefault(n => string.Equals(n.Name, part, StringComparison.OrdinalIgnoreCase)).Flag;
            if (flag == 0 || (modifiers & flag) != 0)
            {
                return null;
            }

            modifiers |= flag;
        }

        if ((modifiers & (Control | Alt | Win)) == 0 || KeyOf(parts[^1]) is not { } found)
        {
            return null;
        }

        var (key, name) = found;

        var shown = string.Join('+', Names.Where(n => (modifiers & n.Flag) != 0).Select(n => n.Name).Append(name));
        return new Shortcut(modifiers, key, shown);
    }

    // A letter or a digit is its own virtual-key code (its upper-case ASCII code); F1 to F24 are 0x70 to 0x87.
    private static (uint Key, string Name)? KeyOf(string text)
    {
        if (text.Length == 1 && (char.IsAsciiLetter(text[0]) || char.IsAsciiDigit(text[0])))
        {
            var upper = char.ToUpperInvariant(text[0]);
            return (upper, upper.ToString());
        }

        if (text.Length is 2 or 3
            && (text[0] is 'F' or 'f')
            && char.IsAsciiDigit(text[1])
            && text[1] != '0'
            && int.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number is >= 1 and <= 24)
        {
            return ((uint)(0x70 + number - 1), "F" + number.ToString(CultureInfo.InvariantCulture));
        }

        return null;
    }
}
