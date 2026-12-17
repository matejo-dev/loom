using Loom.Shell.Windows.TrayApi;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The tray's reading of <c>QuickAddHotkey</c>: the shortcut it registers, <c>none</c> that turns
/// it off without a notice, and whether a value read again when the tray starts the daemon is the shortcut it has.
/// </summary>
public sealed class ShortcutTests
{
    [Theory]
    [InlineData("Ctrl+Alt+L", "Ctrl+Alt+L")]
    [InlineData("ctrl + alt + l", "Ctrl+Alt+L")]
    [InlineData("Win+Ctrl+F7", "Ctrl+Win+F7")]
    public void A_shortcut_is_read_in_one_form(string text, string shown) =>
        Assert.Equal(shown, Shortcut.Parse(text)?.Text);

    [Theory]
    [InlineData("none")]
    [InlineData("NONE")]
    [InlineData(" None ")]
    public void None_in_any_case_turns_the_shortcut_off_and_is_no_shortcut(string text)
    {
        Assert.True(Shortcut.IsOff(text));
        Assert.Null(Shortcut.Parse(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Alt+L")]
    [InlineData("Shift+L")]
    [InlineData("nothing")]
    [InlineData("none+L")]
    public void Anything_else_does_not_turn_it_off(string text) => Assert.False(Shortcut.IsOff(text));

    [Theory]
    [InlineData("Ctrl+Alt+L", "ctrl+alt+l", true)]
    [InlineData("none", "NONE", true)]
    [InlineData("Shift+L", "Shift+L", true)]
    [InlineData("Ctrl+Alt+L", "Ctrl+Alt+K", false)]
    [InlineData("Ctrl+Alt+L", "none", false)]
    [InlineData("none", "Ctrl+Alt+L", false)]
    [InlineData("Shift+L", "Shift+K", false)]
    [InlineData("Shift+L", "Ctrl+Alt+L", false)]
    public void A_value_read_again_is_the_same_setting_when_it_gives_the_same_shortcut_or_none_or_the_same_text(string before, string after, bool same) =>
        Assert.Equal(same, Shortcut.SameSetting(before, after));
}
