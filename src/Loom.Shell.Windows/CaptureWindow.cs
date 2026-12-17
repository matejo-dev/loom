using System.IO;
using System.Media;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Loom.Shell.Windows.TrayApi;
using static Loom.Shell.Windows.WindowParts;

namespace Loom.Shell.Windows;

/// <summary>
/// The capture box: one line to write something down, with what loom reads in it under the line as
/// the user types (the preview, read again 150 ms after the last key), the quick times as buttons (<c>Alt+1</c> to
/// <c>Alt+4</c>) and "No reminder" while the daemon offers it. <c>Ctrl+V</c> of an image takes it into the box, a thumbnail
/// beside the reading with an X that removes it; a second one replaces the first. Enter saves
/// the line with its image, Esc closes and drops both; once saved, "✓ Saved: <reading>" with "Undo" for five seconds, then
/// it closes. For a line that waits on a meeting with someone, Tab moves the reading to the next meeting found, and once
/// saved the daemon's offer to remember a name shows with "Yes". It sits at the bottom right
/// of the primary screen's work area, above other windows, and unlike the flyout it takes the focus.
/// </summary>
/// <remarks>
/// Every text of the preview, and whether Enter may save, is the daemon's: the box keeps only the line, the quick time
/// or "No reminder" the user picked, and which preview answers the line now on screen. A line the daemon does not take, or
/// a daemon that does not answer, shows the "Not sent" band and keeps the line, as the flyout does.
/// </remarks>
internal sealed class CaptureWindow : Window
{
    private const double Gap = 12;

    // The preview is read again this long after the last key.
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(150);

    // How long "✓ Saved" stays with "Undo" before the box closes, the flyout's undo moment.
    private static readonly TimeSpan UndoMoment = TimeSpan.FromSeconds(5);

    private readonly Brush _muted = Themed("TextFillColorSecondaryBrush", Brushes.DimGray);
    private readonly Brush _refusedText = Themed("SystemFillColorCriticalBrush", Brushes.Firebrick);
    private readonly Brush _refusedBackground = Themed("SystemFillColorCriticalBackgroundBrush", new SolidColorBrush(Color.FromRgb(0xFD, 0xE7, 0xE9)));
    private readonly Brush _taken = Themed("SystemFillColorSuccessBrush", Brushes.SeaGreen);

    // The theme's accent button marks the quick time applied and "No reminder" picked; bold when the theme is off.
    private readonly Style? _picked = Application.Current?.TryFindResource("AccentButtonStyle") as Style;

    private readonly TrayClient _client;
    private readonly Func<Exception, string> _notAnswering;

    private readonly TextBox _line = new() { VerticalContentAlignment = VerticalAlignment.Center, FontSize = 15 };
    private readonly TextBlock _readingLine = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Image _thumbnail = new() { MaxWidth = 120, MaxHeight = 80, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    private readonly Button _removeImage = new()
    {
        Content = "×",
        ToolTip = "Remove the image",
        Padding = new Thickness(6, 0, 6, 1),
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
    };
    private readonly Grid _imageBox = new() { Margin = new Thickness(12, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Decorator _links = new();
    private readonly Decorator _draft = new();
    private readonly UniformGrid _quickTimes = new() { Rows = 1, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button _noReminderButton = new() { Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Decorator _band = new();
    private readonly StackPanel _editing = new();
    private readonly TextBlock _saved = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _undo = new() { Content = "Undo", Padding = new Thickness(12, 2, 12, 2), VerticalAlignment = VerticalAlignment.Center };
    private readonly DockPanel _confirmation = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _rememberText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    private readonly Button _rememberYes = new() { Content = "Yes", Padding = new Thickness(12, 2, 12, 2), VerticalAlignment = VerticalAlignment.Center };
    private readonly DockPanel _remember = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
    private readonly DispatcherTimer _typing = new() { Interval = TypingPause };
    private readonly DispatcherTimer _closing = new() { Interval = UndoMoment };

    // What the user picked: a quick time by its name, or "No reminder"; one at most.
    private string? _quick;
    private bool _noReminder;

    // The meeting picked with Tab for a line that waits on a meeting with someone, or null
    // for the daemon's best guess; forgotten when the line changes.
    private string? _meeting;

    // The image pasted into the box, sent with the line when it is saved; the preview does not read it.
    private CaptureImage? _image;

    // The last preview the daemon answered and the line it answers; the quick times and the label of "No reminder" on
    // screen, kept while the daemon refuses a line, so that a pick can still be taken back.
    private CapturePreview? _preview;
    private CaptureLine? _previewOf;
    private IReadOnlyList<CaptureQuickTime> _offered = [];
    private string? _noReminderLabel;

    // The preview being read; cancelled when a newer one is asked for, so that a stale answer is never shown.
    // Only its Cancel is kept: the source itself is disposed by the read that made it, which forgets it first.
    private Action? _asking;
    private CaptureSaved? _savedLine;
    private bool _busy;
    private bool _closed;

    /// <param name="client">The tray API: the preview, the capture, and the drop that undoes it.</param>
    /// <param name="notAnswering">
    /// The daemon did not answer: the tray turns its icon gray and returns the reason the band shows.
    /// </param>
    public CaptureWindow(TrayClient client, Func<Exception, string> notAnswering)
    {
        _client = client;
        _notAnswering = notAnswering;

        Title = "Write something down";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.ToolWindow;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SetResourceReference(StyleProperty, typeof(Window));
        _undo.Click += async (_, _) => await UndoAsync();
        _rememberYes.Click += async (_, _) => await RememberAsync();
        _noReminderButton.Click += (_, _) => Pick(quick: null, noReminder: !_noReminder);
        _typing.Tick += async (_, _) => await ReadAsync();
        _closing.Tick += (_, _) => Close();
        _line.TextChanged += (_, _) =>
        {
            _band.Child = null;
            _meeting = null;
            _typing.Stop();
            _typing.Start();
        };
        PreviewKeyDown += async (_, e) => await KeyAsync(e);

        System.Windows.Automation.AutomationProperties.SetName(_removeImage, "Remove the image");
        _removeImage.Click += (_, _) =>
        {
            ShowImage(null);
            _line.Focus();
        };
        _imageBox.Children.Add(_thumbnail);
        _imageBox.Children.Add(_removeImage);
        var reading = new DockPanel();
        DockPanel.SetDock(_imageBox, Dock.Right);
        reading.Children.Add(_imageBox);
        reading.Children.Add(_readingLine);

        _editing.Children.Add(_line);
        _editing.Children.Add(reading);
        _editing.Children.Add(_links);
        _editing.Children.Add(_draft);
        _editing.Children.Add(_quickTimes);
        _editing.Children.Add(_noReminderButton);

        _saved.Foreground = _taken;
        _saved.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(_undo, Dock.Right);
        _confirmation.Children.Add(_undo);
        _confirmation.Children.Add(_saved);
        DockPanel.SetDock(_rememberYes, Dock.Right);
        _remember.Children.Add(_rememberYes);
        _remember.Children.Add(_rememberText);

        var root = new StackPanel { Margin = new Thickness(Gap) };
        root.Children.Add(_editing);
        root.Children.Add(_confirmation);
        root.Children.Add(_remember);
        root.Children.Add(_band);
        Content = root;
        ShowPreview();

        SizeChanged += (_, _) => PlaceAtBottomRight();
    }

    /// <summary>Brings the box to the front with the focus in the line, whatever it holds.</summary>
    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        if (_editing.Visibility == Visibility.Visible)
        {
            _line.Focus();
            Keyboard.Focus(_line);
        }
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        BringToFront();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closed = true;
        _typing.Stop();
        _closing.Stop();
        _asking?.Invoke();
    }

    private void PlaceAtBottomRight()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - Gap;
        Top = area.Bottom - ActualHeight - Gap;
    }

    // Esc closes; Enter saves; Alt+1 to Alt+4 pick the quick times in the daemon's order; Ctrl+V of an image takes it.
    private async Task KeyAsync(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && _editing.Visibility == Visibility.Visible
            && ClipboardImage() is { } pasted)
        {
            e.Handled = true;
            ShowImage(pasted);
        }
        else if (key == Key.Enter)
        {
            // Once saved, Enter does nothing: a second Enter must not reach "Undo".
            e.Handled = true;
            if (_editing.Visibility == Visibility.Visible)
            {
                await SaveAsync();
            }
        }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && QuickIndex(key) is { } index && _editing.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            if (index < _offered.Count)
            {
                PickQuick(_offered[index].Quick);
            }
        }
        else if (key == Key.Tab && Keyboard.Modifiers is (ModifierKeys.None or ModifierKeys.Shift) && _editing.Visibility == Visibility.Visible
            && _preview is { Meetings: { Count: > 0 } meetings } preview)
        {
            // With meetings found for the line, Tab moves to the next, Shift+Tab to the one before, round and round, and the
            // caret stays in the line; with none, Tab leaves the line as before.
            e.Handled = true;
            var at = Math.Max(0, meetings.ToList().FindIndex(m => m.Id == preview.Meeting));
            var by = Keyboard.Modifiers == ModifierKeys.Shift ? meetings.Count - 1 : 1;
            _meeting = meetings[(at + by) % meetings.Count].Id;
            _band.Child = null;
            _ = ReadAsync();
        }
    }

    private static int? QuickIndex(Key key) => key switch
    {
        >= Key.D1 and <= Key.D4 => key - Key.D1,
        >= Key.NumPad1 and <= Key.NumPad4 => key - Key.NumPad1,
        _ => null,
    };

    // A quick time clicked again is taken back.
    private void PickQuick(string quick) => Pick(quick: _quick == quick ? null : quick, noReminder: false);

    private void Pick(string? quick, bool noReminder)
    {
        _quick = quick;
        _noReminder = noReminder;
        _band.Child = null;
        _ = ReadAsync();
        _line.Focus();
    }

    private CaptureLine Line() => new(_line.Text, _quick, _noReminder, Meeting: _meeting);

    // The image on the clipboard as PNG bytes, or null when it holds none, or text as well, which Ctrl+V pastes into the line
    // as before. The PNG the clipboard holds is taken as it is (the Snipping Tool puts one there); otherwise its bitmap is
    // written as a PNG. The daemon decides what it is from its bytes.
    private static CaptureImage? ClipboardImage()
    {
        try
        {
            if (Clipboard.ContainsText() || !Clipboard.ContainsImage())
            {
                return null;
            }

            if (Clipboard.GetData("PNG") is MemoryStream png)
            {
                return new CaptureImage("image/png", png.ToArray());
            }

            if (Clipboard.GetImage() is not { } bitmap)
            {
                return null;
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return new CaptureImage("image/png", stream.ToArray());
        }
        catch (ExternalException)
        {
            // Another program holds the clipboard: Ctrl+V does what it does in a line.
            return null;
        }
    }

    // The image beside the reading, with its X, or none.
    private void ShowImage(CaptureImage? image)
    {
        var bitmap = image is null ? null : Bitmap(image.Bytes);
        _image = bitmap is null ? null : image;
        _thumbnail.Source = bitmap;
        _imageBox.Visibility = bitmap is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // Asks the daemon what it reads in the line now, the pick included; an empty line asks nothing and shows nothing.
    private async Task ReadAsync()
    {
        _typing.Stop();
        _asking?.Invoke();
        var line = Line();
        if (string.IsNullOrWhiteSpace(line.Text))
        {
            _asking = null;
            _preview = null;
            _previewOf = null;
            ShowPreview();
            return;
        }

        using var reading = new CancellationTokenSource();
        var cancel = _asking = reading.Cancel;
        try
        {
            var (preview, refused) = await _client.PreviewCaptureAsync(line, reading.Token);
            if (reading.IsCancellationRequested || _closed)
            {
                return;
            }

            _preview = preview;
            _previewOf = line;
            ShowPreview(refused);
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested)
        {
            // A newer line, or the box closed: this answer is stale.
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (!reading.IsCancellationRequested && !_closed)
            {
                _preview = null;
                _previewOf = null;
                ShowPreview(_notAnswering(ex));
            }
        }
        finally
        {
            if (_asking == cancel)
            {
                _asking = null;
            }
        }
    }

    // The preview on screen: the reading in words, its links, the quick times with their instants, "No reminder" while it
    // is offered or picked; or why there is none, in red under the line.
    private void ShowPreview(string? none = null)
    {
        var preview = _preview;
        _readingLine.Text = preview?.Reading ?? none ?? string.Empty;
        if (preview is null)
        {
            _readingLine.Foreground = _refusedText;
        }
        else
        {
            _readingLine.ClearValue(TextBlock.ForegroundProperty);
        }

        _readingLine.Visibility = string.IsNullOrEmpty(_readingLine.Text) ? Visibility.Collapsed : Visibility.Visible;
        _links.Child = Links(preview?.Links);

        // A line that sets up a meeting: "Open the draft", Outlook on the web's draft, which answers nothing.
        _draft.Child = Links(preview?.Draft is { } draft ? [draft] : null);

        if (preview is not null)
        {
            _offered = preview.QuickTimes;
            _noReminderLabel = preview.NoReminder ?? (_noReminder ? _noReminderLabel : null);
        }
        else if (_previewOf is null && none is null)
        {
            // Nothing typed: nothing offered.
            _offered = [];
            _noReminderLabel = _noReminder ? _noReminderLabel : null;
        }

        _quickTimes.Children.Clear();
        _quickTimes.Columns = Math.Max(1, _offered.Count);
        for (var i = 0; i < _offered.Count; i++)
        {
            // Which quick time applies is the daemon's to say; while it refuses the line, the pick stays marked.
            var applied = preview is not null ? preview.Quick == _offered[i].Quick : _quick == _offered[i].Quick;
            _quickTimes.Children.Add(QuickButton(_offered[i], i, applied));
        }

        _quickTimes.Visibility = _offered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _noReminderButton.Content = _noReminderLabel;
        _noReminderButton.Visibility = _noReminderLabel is null ? Visibility.Collapsed : Visibility.Visible;
        Mark(_noReminderButton, _noReminder);
    }

    // One quick time: its label, its instant in grey under it, the shortcut on hover.
    private Button QuickButton(CaptureQuickTime time, int index, bool applied)
    {
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = time.Label, HorizontalAlignment = HorizontalAlignment.Center });
        var when = new TextBlock { Text = time.When, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center };
        if (!applied)
        {
            when.Foreground = _muted;
        }

        content.Children.Add(when);
        var button = new Button
        {
            Content = content,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, index < _offered.Count - 1 ? 6 : 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            ToolTip = $"Alt+{index + 1}",
        };
        button.Click += (_, _) => PickQuick(time.Quick);
        Mark(button, applied);
        return button;
    }

    private void Mark(Button button, bool picked)
    {
        if (_picked is not null)
        {
            if (picked)
            {
                button.Style = _picked;
            }
            else
            {
                button.ClearValue(StyleProperty);
            }
        }
        else
        {
            button.FontWeight = picked ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    // Enter: refused while the preview of this very line says it cannot be saved (the daemon's rule);
    // otherwise the line goes to the daemon with the image pasted, if any, and the daemon refuses it anyway if it must, even
    // before its preview came. An empty line with an image is sent, so that the daemon says why it is not saved.
    private async Task SaveAsync()
    {
        var line = Line();
        if (_busy || (string.IsNullOrWhiteSpace(line.Text) && _image is null))
        {
            return;
        }

        if (_previewOf == line && _preview is { Saveable: false })
        {
            SystemSounds.Beep.Play();
            return;
        }

        _typing.Stop();
        _busy = true;
        _line.IsReadOnly = true;
        try
        {
            var (saved, refused) = await _client.CaptureAsync(line with { Image = _image }, CancellationToken.None);
            if (saved is null)
            {
                Refused(new Refusal(refused ?? "loom refused the line.", WrittenByTray: false), "Not sent");
                return;
            }

            Saved(saved);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Refused(new Refusal(_notAnswering(ex), WrittenByTray: true), "Not sent");
        }
        finally
        {
            _busy = false;
            _line.IsReadOnly = false;
        }
    }

    // Saved: the line gives way to "✓ Saved: <reading>" and "Undo"; the box closes when the moment ends. With an offer to
    // remember a name it stays until "Yes" or Esc, so that the offer is not lost to the timer.
    private void Saved(CaptureSaved saved)
    {
        if (_closed)
        {
            // Esc while it was being saved: saved all the same, nothing left to show.
            return;
        }

        _savedLine = saved;
        _asking?.Invoke();
        _band.Child = null;
        _editing.Visibility = Visibility.Collapsed;
        _saved.Text = "✓ Saved: " + saved.Reading;
        _undo.IsEnabled = true;
        _undo.Visibility = Visibility.Visible;
        _confirmation.Visibility = Visibility.Visible;
        _rememberText.Text = saved.Remember?.Text ?? string.Empty;
        _rememberYes.IsEnabled = true;
        _remember.Visibility = saved.Remember is null ? Visibility.Collapsed : Visibility.Visible;
        if (saved.Remember is null)
        {
            _closing.Start();
        }
    }

    // "Yes" to "Remember ... ?": the daemon adds the person, the offer goes and the box closes
    // when the moment ends, counted from "Yes"; refused, the band says why and the box stays until Esc.
    private async Task RememberAsync()
    {
        if (_savedLine?.Remember is not { } person || _busy)
        {
            return;
        }

        _busy = true;
        _rememberYes.IsEnabled = false;
        try
        {
            if (await _client.AddPersonAsync(person, CancellationToken.None) is { } refused)
            {
                Refused(new Refusal(refused, WrittenByTray: false), "Not sent");
                return;
            }

            _remember.Visibility = Visibility.Collapsed;
            _closing.Start();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Refused(new Refusal(_notAnswering(ex), WrittenByTray: true), "Not sent");
        }
        finally
        {
            _busy = false;
        }
    }

    // Undo drops the step just saved: nothing is deleted, and the box comes back with the line as it was, to be
    // written again. Not taken, the band says why and the box stays until Esc.
    private async Task UndoAsync()
    {
        if (_savedLine is not { } saved || _busy)
        {
            return;
        }

        _closing.Stop();
        _busy = true;
        _undo.IsEnabled = false;
        try
        {
            if (await _client.UndoCaptureAsync(saved.Step, CancellationToken.None) is { } refused)
            {
                Refused(new Refusal(refused, WrittenByTray: false), "Not undone");
                return;
            }

            _savedLine = null;
            _confirmation.Visibility = Visibility.Collapsed;
            _remember.Visibility = Visibility.Collapsed;
            _editing.Visibility = Visibility.Visible;
            BringToFront();
            _line.CaretIndex = _line.Text.Length;
            _ = ReadAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Refused(new Refusal(_notAnswering(ex), WrittenByTray: true), "Not undone");
        }
        finally
        {
            _busy = false;
        }
    }

    private void Refused(Refusal refusal, string what)
    {
        if (!_closed)
        {
            _band.Child = RefusalBand(what, refusal, _refusedText, _refusedBackground);
        }
    }
}
