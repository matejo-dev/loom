using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Loom.Shell.Windows.TrayApi;

namespace Loom.Shell.Windows;

/// <summary>
/// What the tray's windows, the flyout and the capture box, draw alike: the theme's colours, links that open only
/// <c>https</c> pages in the system's browser, and the band of something loom did not take.
/// </summary>
internal static class WindowParts
{
    /// <summary>
    /// A colour of the Fluent theme when it is on (Program), so that it follows light and dark; <paramref name="fallback"/>
    /// otherwise. Asked for by each window as it is made, so that a window made after the system changed theme follows it.
    /// </summary>
    public static Brush Themed(string key, Brush fallback) => Application.Current?.TryFindResource(key) as Brush ?? fallback;

    /// <summary>
    /// The PRs and work items a step or a line names, one line of links, or null when it names none.
    /// </summary>
    public static TextBlock? Links(IReadOnlyList<FlyoutLink>? links)
    {
        if (links is not { Count: > 0 })
        {
            return null;
        }

        var line = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        for (var i = 0; i < links.Count; i++)
        {
            if (i > 0)
            {
                line.Inlines.Add("  ·  ");
            }

            line.Inlines.Add(Link(links[i].Text, links[i].Url));
        }

        return line;
    }

    /// <summary>
    /// A link that opens the page in the system's browser, only for an https address; anything else is plain text, so that
    /// a window never hands the shell a file, a program or another scheme to open.
    /// </summary>
    public static Inline Link(string text, string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return new Run(text);
        }

        var link = new Hyperlink(new Run(text)) { ToolTip = uri.AbsoluteUri };
        link.Click += (_, _) =>
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // No browser to open it with: the link simply does nothing, and the window stays as it is.
            }
        };
        return link;
    }

    /// <summary>
    /// The image of <paramref name="bytes"/>, decoded by WPF for drawing (the daemon keeps it as received); null when WPF cannot read it.
    /// </summary>
    public static BitmapSource? Bitmap(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Something not taken, in a band that says so (a small red line went unnoticed), opened by
    /// <paramref name="what"/> ("Not sent"). The tray's own reasons come with the icon turning gray, hence what to do.
    /// </summary>
    public static Border RefusalBand(string what, Refusal refusal, Brush text, Brush background)
    {
        var line = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = text };
        line.Inlines.Add(new Run($"⚠  {what}: ") { FontWeight = FontWeights.SemiBold });
        line.Inlines.Add(refusal.Reason);
        if (refusal.WrittenByTray)
        {
            line.Inlines.Add(" Try again when the tray icon is back in colour.");
        }

        return new Border
        {
            Background = background,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 10, 0, 0),
            Child = line,
        };
    }
}
