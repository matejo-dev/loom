using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Loom.Shell.Windows.TrayApi;

namespace Loom.Shell.Windows;

/// <summary>
/// What "postpone" shows beside it: a number box with up and down arrows, kept within the range the
/// daemon sends, and a picker of the daemon's units. It starts where the caller says, the daemon's default or what the user
/// had chosen before a redraw, and holds no rule of its own: the daemon refuses anything outside its range anyway.
/// </summary>
internal sealed class PostponeChooser : StackPanel
{
    private readonly FlyoutPostpone _range;
    private readonly TextBox _number;
    private readonly ComboBox _units;
    private int _amount;

    public PostponeChooser(FlyoutPostpone range, int amount, string unit)
    {
        _range = range;
        _amount = Math.Clamp(amount, range.Least, range.Most);
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;

        _number = new TextBox
        {
            Text = _amount.ToString(CultureInfo.InvariantCulture),
            Width = 44,
            MaxLength = range.Most.ToString(CultureInfo.InvariantCulture).Length,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        // Digits only, typed or pasted; the up and down keys and the wheel step the number as the arrows do.
        _number.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
        DataObject.AddPastingHandler(_number, (_, e) =>
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText) is not string pasted || !pasted.All(char.IsAsciiDigit))
            {
                e.CancelCommand();
            }
        });
        _number.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down)
            {
                Step(e.Key == Key.Up ? +1 : -1);
                e.Handled = true;
            }
        };
        _number.MouseWheel += (_, e) =>
        {
            Step(e.Delta > 0 ? +1 : -1);
            e.Handled = true;
        };

        // A number typed is taken clamped to the range; an empty box keeps the last number until it loses the focus,
        // when it shows the number that will be sent.
        _number.TextChanged += (_, _) =>
        {
            if (int.TryParse(_number.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var typed))
            {
                _amount = Math.Clamp(typed, _range.Least, _range.Most);
                Changed?.Invoke();
            }
        };
        _number.LostKeyboardFocus += (_, _) => ShowAmount();

        var up = Arrow("▲", +1);
        var down = Arrow("▼", -1);
        var arrows = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0) };
        arrows.Children.Add(up);
        arrows.Children.Add(down);

        _units = new ComboBox
        {
            ItemsSource = range.Units,
            DisplayMemberPath = nameof(FlyoutUnit.Label),
            SelectedValuePath = nameof(FlyoutUnit.Unit),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 96,
        };
        _units.SelectedValue = range.Units.Any(u => u.Unit == unit) ? unit : range.Unit;
        _units.SelectionChanged += (_, _) => Changed?.Invoke();

        Children.Add(_number);
        Children.Add(arrows);
        Children.Add(_units);
    }

    /// <summary>The number or the unit changed.</summary>
    public event Action? Changed;

    /// <summary>The number to send, always within the daemon's range.</summary>
    public int Amount => _amount;

    /// <summary>The unit's name to send.</summary>
    public string Unit => _units.SelectedValue as string ?? _range.Unit;

    /// <summary>The unit's word, for the confirmation ("✓ Postpone 3 days").</summary>
    public string UnitLabel => (_units.SelectedItem as FlyoutUnit)?.Label ?? Unit;

    private RepeatButton Arrow(string glyph, int by)
    {
        var arrow = new RepeatButton
        {
            Content = glyph,
            FontSize = 7,
            Padding = new Thickness(6, 0, 6, 0),
            MinHeight = 0,
            MinWidth = 0,
            Height = 15,
            Focusable = false,
        };
        arrow.Click += (_, _) => Step(by);
        return arrow;
    }

    private void Step(int by)
    {
        _amount = Math.Clamp(_amount + by, _range.Least, _range.Most);
        ShowAmount();
        Changed?.Invoke();
    }

    private void ShowAmount()
    {
        var text = _amount.ToString(CultureInfo.InvariantCulture);
        if (_number.Text != text)
        {
            _number.Text = text;
            _number.CaretIndex = text.Length;
        }
    }
}
