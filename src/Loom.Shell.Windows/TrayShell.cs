using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;
using Loom.Shell.Windows.TrayApi;
using Forms = System.Windows.Forms;

namespace Loom.Shell.Windows;

/// <summary>
/// The tray: the icon with its menu, the read of the tray API about every 30 seconds,
/// and the flyout window. What is on screen is what the daemon last answered: the tray opens the window for a flyout,
/// redraws it when the flyout changes, closes it without a word when the daemon answers that nothing must be on screen,
/// and reports what it shows and how the user closed it. Every read the daemon answers clears on the window the reasons
/// the tray wrote because it did not. It decides nothing.
/// </summary>
/// <remarks>
/// The tray owns the daemon: when the daemon does not answer the tray's first read,
/// the tray starts it, with no window; afterwards "Start loom" is in the menu while it does not answer. "Open the panel"
/// (or a double click with no flyout open) opens the panel signed in with a one-time code; "Quit loom" asks
/// the daemon to stop, then closes the tray. A daemon that stopped because the panel asked for a restart is started again
/// once.
/// <para>
/// The capture box opens from the global shortcut <c>QuickAddHotkey</c>, a single click on the icon
/// (once the system's double-click time has passed without a second click) and the menu's "Write something down…". A
/// shortcut that does not parse or that Windows refuses is said on the icon's tooltip and in one balloon; the tray works
/// without it.
/// </para>
/// </remarks>
internal sealed class TrayShell : IDisposable
{
    private static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(30);

    // After starting the daemon, the tray reads once a second until it answers, for this long at most.
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(30);

    private readonly TrayClient _client;
    private readonly Func<string> _daemonPath;
    private readonly Action _quit;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _start;
    private readonly Forms.ToolStripMenuItem _restart;
    private readonly System.Drawing.Icon _answering;
    private readonly System.Drawing.Icon _notAnswering;
    private readonly DispatcherTimer _timer = new() { Interval = ReadEvery };
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    // A single click opens the capture box only once a double click can no longer follow it.
    private readonly DispatcherTimer _singleClick = new() { Interval = TimeSpan.FromMilliseconds(Forms.SystemInformation.DoubleClickTime) };

    // One call to the daemon at a time: a read must not reopen a flyout whose closing is still being reported.
    private readonly SemaphoreSlim _oneCall = new(1, 1);

    private FlyoutWindow? _window;
    private bool _reportingFlyoutClose;
    private CaptureWindow? _capture;
    private GlobalHotkey? _hotkey;

    // The menu item the shortcut is shown beside, the setting's text the shortcut was last registered from, and where the
    // tray reads the setting again each time it starts the daemon.
    private readonly Forms.ToolStripMenuItem _writeDown;
    private readonly Func<string> _quickAddHotkey;
    private string _shortcutText;

    // Why the quick-add shortcut is not registered, on the tooltip under the daemon's state; null when it is.
    private string? _hotkeyNotice;

    // The daemon's line when it fell back to loom.json for its settings, on the tooltip under the
    // daemon's state; null while its store is the source, or when the daemon does not say.
    private string? _settingsNotice;

    // The daemon's line when secrets.json changed since it started, on the tooltip;
    // whether the next start would take the file, and so whether the menu offers "Restart loom"; and the change last told
    // in a balloon, so that each change is told once.
    private string? _secretsNotice;
    private bool _secretsRestart;
    private string? _secretsTold;
    private Flyout? _onScreen;
    private string? _drawn;
    private string? _reportedShown;
    private bool _disposed;

    // Why the last read failed, null when the daemon answered it.
    private Exception? _failure;

    // The daemon this tray started last; kept to tell whether it stopped at its start.
    private Process? _daemon;
    private bool _starting;
    private readonly TrayLog _log;

    // The last state written to the log, so that the 30-second reads write only its changes.
    private string? _loggedState;

    /// <param name="daemonPath">The daemon's executable, read when the tray starts it.</param>
    /// <param name="quit">Ends the tray; called by the menu's "Quit loom" once the daemon was asked to stop.</param>
    /// <param name="quickAddHotkey">Reads the setting <c>QuickAddHotkey</c>'s text (DaemonFiles): when the tray starts, and
    /// again each time it starts the daemon.</param>
    /// <param name="log">The tray's own log, <c>tray.log</c>: the daemon found or not, started, stopped, the shortcut refused.</param>
    public TrayShell(TrayClient client, System.Drawing.Icon icon, Func<string> daemonPath, Action quit, Func<string> quickAddHotkey, TrayLog log)
    {
        _log = log;
        _quickAddHotkey = quickAddHotkey;
        _client = client;
        _daemonPath = daemonPath;
        _quit = quit;
        _answering = icon;
        _notAnswering = Grayed(icon);

        var menu = new Forms.ContextMenuStrip();
        _writeDown = new Forms.ToolStripMenuItem("Write something down…", null, (_, _) => OpenCapture());
        menu.Items.Add(_writeDown);
        menu.Items.Add("Open the panel", null, (_, _) => OpenPanel());
        _start = new Forms.ToolStripMenuItem("Start loom", null, async (_, _) => await StartDaemonAsync()) { Available = false };
        menu.Items.Add(_start);
        _restart = new Forms.ToolStripMenuItem("Restart loom", null, async (_, _) => await RestartDaemonAsync()) { Available = false };
        menu.Items.Add(_restart);
        menu.Items.Add("Quit loom", null, (_, _) => QuitLoom());
        _icon = new Forms.NotifyIcon { Icon = _answering, Text = "loom", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                _singleClick.Stop();
                _singleClick.Start();
            }
        };
        _singleClick.Tick += (_, _) =>
        {
            _singleClick.Stop();
            OpenCapture();
        };
        _icon.DoubleClick += (_, _) =>
        {
            _singleClick.Stop();
            FlyoutOrPanel();
        };

        _timer.Tick += async (_, _) => await ReadAsync(skipWhenBusy: true);
        _shortcutText = quickAddHotkey();
        RegisterShortcut(_shortcutText);
    }

    /// <summary>
    /// Reads the flyout now, then about every 30 seconds. A daemon that does not answer the first read is started: the
    /// tray is what starts at login.
    /// </summary>
    public async Task StartAsync()
    {
        _timer.Start();
        await ReadAsync(skipWhenBusy: true);
        if (IsNotRunning(_failure))
        {
            await StartDaemonAsync();
        }
    }

    /// <summary>
    /// Quitting closes the window without a report: the user did not close the flyout, so its decisions stay presented
    /// and come back when the tray starts again.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _singleClick.Stop();
        _hotkey?.Dispose();
        _capture?.Close();
        _window?.CloseQuietly();
        _icon.Visible = false;
        _icon.Dispose();
        _notAnswering.Dispose();
        _daemon?.Dispose();

        // The semaphore is left to the process: a call still in flight releases it after this.
    }

    // The quick-add shortcut: registered for the whole session, its text beside the menu's "Write
    // something down…". One that does not parse or that Windows refuses is on the tooltip and in one balloon.
    // "none" turns the shortcut off: nothing is registered and nothing is said.
    private void RegisterShortcut(string text)
    {
        if (Shortcut.IsOff(text))
        {
            return;
        }

        if (Shortcut.Parse(text) is not { } shortcut)
        {
            var shown = text.Length <= 24 ? text : text[..23] + "…";
            ShortcutNotice(
                $"Shortcut \"{shown}\" not understood (QuickAddHotkey).",
                $"loom cannot read the shortcut \"{shown}\" in QuickAddHotkey: write it as {Shortcut.Default}.");
            return;
        }

        _hotkey = GlobalHotkey.Register(shortcut, OpenCapture, out var error);
        if (_hotkey is null)
        {
            var why = error == GlobalHotkey.AlreadyRegistered ? "another program has it" : $"Windows refused it (error {error})";
            ShortcutNotice(
                $"Shortcut {shortcut.Text} not set: {why}.",
                $"loom could not take the shortcut {shortcut.Text}: {why}. Set another one in QuickAddHotkey.");
            return;
        }

        _writeDown.ShortcutKeyDisplayString = shortcut.Text;
    }

    // The setting read again as the tray starts the daemon: a shortcut changed in the panel, then Restart, is
    // the shortcut from now on. Unchanged (the same shortcut, none both times, the same unreadable text), nothing is done,
    // so that a notice already given is not given again at each start.
    private void ReadShortcutAgain()
    {
        var text = _quickAddHotkey();
        if (Shortcut.SameSetting(_shortcutText, text))
        {
            return;
        }

        _shortcutText = text;
        _hotkey?.Dispose();
        _hotkey = null;
        _writeDown.ShortcutKeyDisplayString = null;
        _hotkeyNotice = null;
        Answering(_failure);
        RegisterShortcut(text);
    }

    // Once per value of the setting: the notice stays on the tooltip, the balloon is shown now only.
    private void ShortcutNotice(string notice, string balloon)
    {
        _log.Write(balloon);
        _hotkeyNotice = notice;
        Answering(_failure);
        _icon.ShowBalloonTip(
            10_000,
            "loom: no shortcut to write something down",
            balloon + " A single click on the icon opens the box.",
            Forms.ToolTipIcon.Warning);
    }

    // The capture box, one at most: brought to the front with its line as it was when it is open.
    private void OpenCapture()
    {
        if (_disposed)
        {
            return;
        }

        if (_capture is { } open)
        {
            open.BringToFront();
            return;
        }

        var capture = _capture = new CaptureWindow(_client, ex =>
        {
            Answering(ex);
            return NotAnswering(ex);
        });
        capture.Closed += (_, _) =>
        {
            if (_capture == capture)
            {
                _capture = null;
            }
        };
        capture.Show();
    }

    // A double click: the flyout to the front when one is open, the panel otherwise.
    private void FlyoutOrPanel()
    {
        if (_window is { } window)
        {
            window.Activate();
            return;
        }

        OpenPanel();
    }

    // "Open the panel": the browser on the daemon's login address with a one-time code, signed in. When the
    // daemon does not answer, the icon says so and "Start loom" is in the menu.
    private async void OpenPanel()
    {
        Uri address;
        try
        {
            address = await _client.PanelLoginAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Answering(ex);
            return;
        }

        try
        {
            using var browser = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // No browser is registered for http: nothing the tray can do about it.
        }
    }

    // Starts the daemon with no window, then reads once a second until it answers, stops, or StartWait has passed. A
    // daemon that stops at its start (a bad setting, a database it refuses) says why in loom.log; the tooltip points there.
    private async Task StartDaemonAsync()
    {
        if (_starting || _disposed)
        {
            return;
        }

        _starting = true;
        _start.Enabled = false;
        try
        {
            _daemon?.Dispose();
            _daemon = null;
            try
            {
                ReadShortcutAgain();
                var path = _daemonPath();
                _log.Write($"Starting loom: {path}");
                _daemon = DaemonProcess.Start(path);
                _daemon.EnableRaisingEvents = true;
                _daemon.Exited += DaemonExited;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                _log.Write($"loom could not be started: {ex.Message}");
                Answering(new DaemonNotStartedException("loom could not be started: check DaemonPath in loom.json.", ex));
                return;
            }

            var deadline = TimeProvider.System.GetTimestamp() + (long)(StartWait.TotalSeconds * TimeProvider.System.TimestampFrequency);
            while (!_disposed && IsNotRunning(_failure) && !_daemon.HasExited && TimeProvider.System.GetTimestamp() < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System);
                await ReadAsync(skipWhenBusy: false);
            }

            if (_daemon.HasExited)
            {
                _log.Write($"loom stopped as it started (exit {_daemon.ExitCode}): the reason is in loom.log.");
                Answering(new DaemonNotStartedException(
                    $"loom stopped as it started (exit {_daemon.ExitCode}): the reason is in loom.log, in its data folder.", null));
            }
        }
        finally
        {
            _starting = false;
            _start.Enabled = true;
        }
    }

    // "Quit loom": the daemon is asked to stop, then the tray closes, whether the daemon heard it
    // or not (it may already be down). Quitting closes the window without a report, as before.
    private async void QuitLoom()
    {
        _log.Write("Quit loom, from the menu.");
        try
        {
            await _client.ShutdownAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Not running, or the token refused: the tray closes all the same.
        }

        _quit();
    }

    private async Task ReadAsync(bool skipWhenBusy)
    {
        if (!skipWhenBusy)
        {
            await _oneCall.WaitAsync();
        }
        else if (!await _oneCall.WaitAsync(0))
        {
            return;
        }

        try
        {
            await ReadOnceAsync();
        }
        finally
        {
            _oneCall.Release();
        }

        await RestartIfAskedAsync();
    }

    // A restart the panel asked for: the daemon left its mark in its data folder as it stopped. The
    // tray takes the mark, then starts the daemon, so it does so once; any other stop leaves "Start loom".
    // NOTE: for a daemon this tray did not start, the restart rides on the 30-second read; a read that falls between the old
    // daemon closing its port and releasing its lock starts a daemon that exits at once ("already running"), and the tooltip
    // then says loom stopped as it started. Rare; not handled.
    private async Task RestartIfAskedAsync()
    {
        if (!_starting && !_disposed && IsNotRunning(_failure) && RestartMarker.Take(DaemonFiles.DataDir()))
        {
            await StartDaemonAsync();
        }
    }

    // The daemon this tray started has stopped: read at once rather than at the next 30-second read, so that a restart
    // asked from the panel is followed within seconds.
    private void DaemonExited(object? sender, EventArgs e)
    {
        _log.Write(sender is Process { HasExited: true } stopped
            ? $"The loom this tray started has stopped (exit {stopped.ExitCode})."
            : "The loom this tray started has stopped.");
        _ = _dispatcher.InvokeAsync(() => ReadAsync(skipWhenBusy: false));
    }

    private async Task ReadOnceAsync()
    {
        Flyout? flyout;
        try
        {
            flyout = await _client.GetFlyoutAsync(CancellationToken.None);
            var source = await SettingsSourceAsync();
            _settingsNotice = source?.Line;
            SecretsNotice(source?.Secrets);
            Answering(null);
            _window?.DaemonAnswered();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // The window stays as it is: what it shows is still the user's to answer once the daemon is back.
            Answering(ex);
            return;
        }

        if (_disposed)
        {
            // The tray quit while the daemon was answering.
            return;
        }

        // A close waits for the same lock as this read. Only a read after its report may reopen the flyout.
        if (_reportingFlyoutClose)
        {
            return;
        }

        if (flyout is null)
        {
            CloseWindow();
            return;
        }

        var drawn = JsonSerializer.Serialize(flyout);
        if (_window is null)
        {
            _window = new FlyoutWindow(AnswerAsync, AnswerCandidateAsync, MergeCandidatesAsync, UndoAnswerAsync, ReadImageAsync, Later, Dismissed);
            _window.Render(flyout);
            _window.Show();
        }
        else if (drawn != _drawn)
        {
            _window.Render(flyout);
        }

        _onScreen = flyout;
        _drawn = drawn;

        // Reported when what is on screen changes; the daemon tells a redraw from a new flyout itself.
        var shown = string.Join(
            ' ',
            flyout.Decisions.Select(d => d.Id).Append(flyout.Digest?.Until ?? string.Empty).Concat(flyout.Digest?.Candidates.Select(c => c.Id) ?? []));
        if (shown != _reportedShown)
        {
            try
            {
                await _client.ReportAsync(FlyoutReportKind.Shown, flyout, CancellationToken.None);
                _reportedShown = shown;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Reported again at the next read.
                Answering(ex);
            }
        }
    }

    private Task<Refusal?> AnswerAsync(string decisionId, IReadOnlyList<TrayStepAnswer> answers) =>
        ForwardAsync(() => _client.AnswerAsync(decisionId, answers, CancellationToken.None));

    // A candidate of the digest answered from its card.
    private Task<Refusal?> AnswerCandidateAsync(string planId, string option) =>
        ForwardAsync(() => _client.AnswerCandidateAsync(planId, option, CancellationToken.None));

    // Candidates of the digest merged from a card's "Merge with…".
    private Task<Refusal?> MergeCandidatesAsync(IReadOnlyList<string> planIds) =>
        ForwardAsync(() => _client.MergeCandidatesAsync(planIds, CancellationToken.None));

    // "Undo" on an answered card of the flyout: the daemon puts back what the answer changed.
    private Task<Refusal?> UndoAnswerAsync(string answerId) =>
        ForwardAsync(() => _client.UndoAnswerAsync(answerId, CancellationToken.None));

    // An image of a card, read through the daemon, never from its data folder: its bytes, none
    // when the daemon keeps no such image, or why it could not be read.
    private async Task<(byte[]? Bytes, Refusal? Refusal)> ReadImageAsync(string imageId)
    {
        try
        {
            return ((await _client.GetImageAsync(imageId, CancellationToken.None))?.Bytes, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Answering(ex);
            return (null, new Refusal(NotAnswering(ex), WrittenByTray: true));
        }
    }

    // One answer, or one undo, to the daemon, then a read: null when it was taken, or why it was not.
    private async Task<Refusal?> ForwardAsync(Func<Task<string?>> answer)
    {
        await _oneCall.WaitAsync();
        try
        {
            string? refused;
            try
            {
                refused = await answer();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                // The tray's own reason: the next read the daemon answers clears it.
                Answering(ex);
                return new Refusal(NotAnswering(ex), WrittenByTray: true);
            }

            if (refused is not null)
            {
                // The daemon's reason: it stays until the decision or the candidate leaves the flyout.
                return new Refusal(refused, WrittenByTray: false);
            }

            // What is left on screen is the daemon's to say.
            await ReadOnceAsync();
            return null;
        }
        finally
        {
            _oneCall.Release();
        }
    }

    private void Later() => _ = CloseReportedAsync(FlyoutReportKind.Later);

    private void Dismissed() => _ = CloseReportedAsync(FlyoutReportKind.Dismissed);

    // The window is already closed. A report that fails leaves the decisions presented: they come back at a later read,
    // never lost.
    private async Task CloseReportedAsync(FlyoutReportKind kind)
    {
        var flyout = _onScreen;
        Forget();
        if (flyout is null)
        {
            return;
        }

        _reportingFlyoutClose = true;
        await _oneCall.WaitAsync();
        try
        {
            await _client.ReportAsync(kind, flyout, CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Answering(ex);
        }
        finally
        {
            _reportingFlyoutClose = false;
            _oneCall.Release();
        }
    }

    // Nothing must be on screen, the last card answered included: the window goes once the answer on its way has its reply.
    private void CloseWindow()
    {
        var window = _window;
        Forget();
        window?.Withdraw();
    }

    private void Forget()
    {
        _window = null;
        _onScreen = null;
        _drawn = null;
        _reportedShown = null;
    }

    // Where the daemon's settings come from, read with the flyout: a daemon that does not say (an older one, or a failure of
    // this read alone) gives no line, and the flyout is read all the same.
    private async Task<SettingsSource?> SettingsSourceAsync()
    {
        try
        {
            return await _client.GetSettingsSourceAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    // The icon turns gray and its tooltip says why while the daemon does not answer or refuses the token; "Start loom" is
    // in the menu while it does not answer. Why the daemon the tray started stopped stays in the tooltip until it answers.
    // The tooltip's next lines say that the daemon took its settings from loom.json, when it did, and why the quick-add
    // shortcut is not registered, when it is not.
    private void Answering(Exception? failure)
    {
        if (_disposed)
        {
            return;
        }

        if (failure is not null && IsNotRunning(failure) && _failure is DaemonNotStartedException)
        {
            failure = _failure;
        }

        _failure = failure;
        var state = failure is null ? "loom answers." : NotAnswering(failure);
        if (state != _loggedState)
        {
            _loggedState = state;
            _log.Write(failure is null ? state : $"{state} ({failure.GetType().Name}: {failure.Message})");
        }

        _icon.Icon = failure is null ? _answering : _notAnswering;
        var text = (failure is null ? "loom" : NotAnswering(failure))
            + (failure is null && _settingsNotice is not null ? "\n" + _settingsNotice : string.Empty)
            + (failure is null && _secretsNotice is not null ? "\n" + _secretsNotice : string.Empty)
            + (_hotkeyNotice is null ? string.Empty : "\n" + _hotkeyNotice);
        _icon.Text = text.Length <= 127 ? text : text[..126] + "…";
        _start.Available = IsNotRunning(failure);
        _restart.Available = failure is null && _secretsRestart;
    }

    // secrets.json changed since the daemon started: the line stays on
    // the tooltip and, when the next start would take the file, "Restart loom" in the menu; a balloon tells each change once,
    // with the reason when loom would not start with the file, which tray.log keeps too.
    private void SecretsNotice(SecretsChange? change)
    {
        _secretsNotice = change?.Line;
        _secretsRestart = change?.Restart == true;
        var told = change is null ? null : $"{change.Line} {change.Reason}";
        if (told == _secretsTold)
        {
            return;
        }

        _secretsTold = told;
        if (change is null)
        {
            return;
        }

        _log.Write(told!);
        var (title, text) = change.Restart
            ? ("loom: secrets.json changed", "Restart loom, in this icon's menu, puts it in use.")
            : ("loom would not start with secrets.json", $"{change.Reason} loom keeps the keys it started with.");
        _icon.ShowBalloonTip(
            10_000, title, text.Length <= 255 ? text : text[..254] + "…", change.Restart ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
    }

    // "Restart loom", offered while secrets.json changed: asked as the panel's button asks it, so the
    // daemon stops leaving its mark and this tray starts it again once it sees it stopped.
    private async Task RestartDaemonAsync()
    {
        _log.Write("Restart loom, from the menu: secrets.json changed.");
        _restart.Enabled = false;
        try
        {
            await _client.RestartAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _log.Write($"loom was not restarted: {ex.Message}");
            Answering(ex);
        }
        finally
        {
            _restart.Enabled = true;
        }
    }

    // Nothing answers on the daemon's port (or it hangs): the case where the tray starts the daemon. A daemon that answers
    // with an error, a 401 included, is running.
    private static bool IsNotRunning(Exception? failure) =>
        failure is HttpRequestException { StatusCode: null } or TaskCanceledException or DaemonNotStartedException;

    // The tooltip holds 127 characters at most.
    private static string NotAnswering(Exception failure) => failure switch
    {
        DaemonNotStartedException => failure.Message.Length <= 127 ? failure.Message : failure.Message[..126] + "…",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => "loom refused the tray's local API token.",
        HttpRequestException { StatusCode: { } status } => $"loom answered {(int)status}.",
        JsonException => "loom answered something the tray cannot read.",
        _ => "loom is not answering.",
    };

    // Why the daemon the tray started is not running: the tray's own reason, kept until the daemon answers.
    private sealed class DaemonNotStartedException(string message, Exception? inner) : Exception(message, inner);

    // The handle of the grayed copy is never destroyed: one icon made once, released with the process.
    private static System.Drawing.Icon Grayed(System.Drawing.Icon icon)
    {
        using var bitmap = icon.ToBitmap();
        using var gray = Forms.ToolStripRenderer.CreateDisabledImage(bitmap);
        using var copy = new System.Drawing.Bitmap(gray);
        return System.Drawing.Icon.FromHandle(copy.GetHicon());
    }
}
