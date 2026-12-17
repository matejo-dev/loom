using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Loom.Shell.Windows;

/// <summary>
/// The image written down with a step, whole: a small window of the tray, opened from the
/// thumbnail on the step's card, showing the image at its real size, one pixel of the image on one pixel of the screen,
/// scaled down only when it would not fit the work area. Esc closes it. The image is the one the flyout read through the
/// daemon; the window never opens a file.
/// </summary>
internal sealed class ImageWindow : Window
{
    private const double Gap = 12;

    private readonly BitmapSource _bitmap;
    private readonly Image _image;

    public ImageWindow(BitmapSource bitmap)
    {
        _bitmap = bitmap;
        _image = new Image { Source = bitmap, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };

        Title = "loom";
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStyle = WindowStyle.ToolWindow;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(StyleProperty, typeof(Window));
        Content = _image;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    // Once the window knows the screen it is on: the image at its pixel size in that screen's units, at most the work area
    // less the window's frame.
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var dpi = VisualTreeHelper.GetDpi(this);
        var area = SystemParameters.WorkArea;
        var width = _bitmap.PixelWidth / dpi.DpiScaleX;
        var height = _bitmap.PixelHeight / dpi.DpiScaleY;
        var scale = Math.Min(1, Math.Min((area.Width - (4 * Gap)) / width, (area.Height - (6 * Gap)) / height));
        _image.Width = Math.Max(1, width * scale);
        _image.Height = Math.Max(1, height * scale);
    }
}
