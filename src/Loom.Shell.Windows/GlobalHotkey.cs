using System.Runtime.InteropServices;
using System.Windows.Interop;
using Loom.Shell.Windows.TrayApi;

namespace Loom.Shell.Windows;

/// <summary>
/// A shortcut registered for the whole Windows session (<c>RegisterHotKey</c>) on a message-only window of the tray's own
/// thread, so that pressing it calls back on the tray's dispatcher. Disposing it gives the shortcut back.
/// </summary>
internal sealed class GlobalHotkey : IDisposable
{
    // ERROR_HOTKEY_ALREADY_REGISTERED: another program has the shortcut.
    public const int AlreadyRegistered = 1409;

    private const int WmHotkey = 0x0312;
    private const uint NoRepeat = 0x4000;
    private const int Id = 1;

    // HWND_MESSAGE: a window that only receives messages, never shown.
    private static readonly IntPtr MessageOnly = new(-3);

    private readonly HwndSource _window;
    private readonly Action _pressed;
    private bool _disposed;

    private GlobalHotkey(HwndSource window, Action pressed)
    {
        _window = window;
        _pressed = pressed;
        _window.AddHook(Hook);
    }

    /// <summary>
    /// Registers <paramref name="shortcut"/>, which calls <paramref name="pressed"/> once per press (held down, it does not
    /// repeat). Returns null and Windows' error when Windows refuses it (<see cref="AlreadyRegistered"/> when another
    /// program has it).
    /// </summary>
    public static GlobalHotkey? Register(Shortcut shortcut, Action pressed, out int error)
    {
        var window = new HwndSource(new HwndSourceParameters("loom shortcut") { ParentWindow = MessageOnly, WindowStyle = 0 });
        if (!RegisterHotKey(window.Handle, Id, shortcut.Modifiers | NoRepeat, shortcut.Key))
        {
            error = Marshal.GetLastPInvokeError();
            window.Dispose();
            return null;
        }

        error = 0;
        return new GlobalHotkey(window, pressed);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnregisterHotKey(_window.Handle, Id);
        _window.RemoveHook(Hook);
        _window.Dispose();
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == Id)
        {
            handled = true;
            _pressed();
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
