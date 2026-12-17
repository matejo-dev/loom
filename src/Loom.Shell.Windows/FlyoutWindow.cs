using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Loom.Shell.Windows.TrayApi;
using static Loom.Shell.Windows.WindowParts;

namespace Loom.Shell.Windows;

/// <summary>Why an answer was not taken: the daemon's reason, or one the tray wrote because the daemon did not answer.</summary>
/// <param name="Reason">The text shown on the card.</param>
/// <param name="WrittenByTray">
/// True when the tray wrote it ("loom is not answering."): it is cleared at the next read the daemon answers. A reason the
/// daemon gave stays until its decision leaves the flyout.
/// </param>
internal sealed record Refusal(string Reason, bool WrittenByTray);

/// <summary>
/// The flyout window: renders the flyout exactly as the daemon
/// sent it, one card per decision and per candidate of the digest shown one at a time, then its answered cards, and forwards
/// the user's clicks. Every text of a decision, a candidate or an answered card comes from the daemon, the words of
/// "postpone" and its units and the line saying when loom first saw a card included; the window's own words are few (its
/// title, "Details", "Send", "Undo", "Not sent", "Not undone", what to do when loom does not answer, "Digest", the counter
/// "n of m", "Merge with…", "Merge", "Open the image") and the words of two marks the daemon sends as flags ("stale",
/// "meeting hold inactive"). A step written down with an image shows it as a thumbnail, which opens the image whole in a
/// window of its own, read through the daemon. It sits at the bottom right of the primary
/// screen's work area, above other windows, without taking the focus.
/// </summary>
/// <remarks>
/// The window owns the layout only: which card is on screen, the choices made on a card of several steps, the number
/// and unit of a postponement being chosen, the list of candidates to merge being ticked, and the reason an answer or an
/// undo was not taken. A redraw keeps all of it for the decisions, steps, candidates and answers still in the flyout. An
/// answer is sent at once; its "Undo" is the daemon's.
/// </remarks>
internal sealed class FlyoutWindow : Window
{
    private const double Gap = 12;

    // The daemon's name of the "someone else's" option (snake case, as the tray API writes it).
    private const string SomeoneElse = "someone_else";

    // An answered card's key: never a decision's or a candidate's id, so that the card answered leaves the screen.
    private const string AnswerKey = "answer ";

    // The key of why an image could not be read, shown under its thumbnail: never a card's key.
    private const string ImageKey = "image ";

    // Colours from the Fluent theme when it is on (WindowParts.Themed).
    private readonly Brush _muted = Themed("TextFillColorSecondaryBrush", Brushes.DimGray);
    private readonly Brush _refusedText = Themed("SystemFillColorCriticalBrush", Brushes.Firebrick);
    private readonly Brush _refusedBackground = Themed("SystemFillColorCriticalBackgroundBrush", new SolidColorBrush(Color.FromRgb(0xFD, 0xE7, 0xE9)));
    private readonly Brush _taken = Themed("SystemFillColorSuccessBrush", Brushes.SeaGreen);

    private readonly Func<string, IReadOnlyList<TrayStepAnswer>, Task<Refusal?>> _answer;
    private readonly Func<string, string, Task<Refusal?>> _answerCandidate;
    private readonly Func<IReadOnlyList<string>, Task<Refusal?>> _mergeCandidates;
    private readonly Func<string, Task<Refusal?>> _undo;
    private readonly Func<string, Task<(byte[]? Bytes, Refusal? Refusal)>> _readImage;
    private readonly Action _later;
    private readonly Action _dismissed;
    private readonly Decorator _card = new() { Margin = new Thickness(Gap) };
    private readonly TextBlock _counter = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
    private readonly Button _previous = new() { Content = "‹", Padding = new Thickness(10, 0, 10, 2) };
    private readonly Button _next = new() { Content = "›", Padding = new Thickness(10, 0, 10, 2) };

    // In the bar at the bottom: the window is anchored at the bottom right and grows upward, so the bottom is the one
    // place that does not move when cards differ in height.
    private readonly StackPanel _navigation = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _meetingHold = new()
    {
        Text = "meeting hold inactive",
        FontSize = 11,
        Margin = new Thickness(Gap, 0, Gap, 6),
    };

    private readonly Button _laterButton = new() { Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Right };

    // What the user is doing, kept across redraws for the decisions and steps still there: the choices made on a card of
    // several steps, by decision then step, and why an answer was not taken, by decision.
    private readonly Dictionary<string, Dictionary<string, string>> _choices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Refusal> _refusals = new(StringComparer.Ordinal);

    // Also kept across redraws: the number and unit of each postponement being chosen, by decision and step (the box would
    // otherwise go back to the daemon's default at every redraw), and the candidates ticked in a card's "Merge with…", by
    // candidate, for the cards whose list is open.
    private readonly Dictionary<(string Decision, string Step), (int Amount, string Unit)> _postponements = [];
    private readonly Dictionary<string, HashSet<string>> _merging = new(StringComparer.Ordinal);

    // The thumbnails read, by image id, so that drawing a card again does not read them again; and the window of the image
    // opened last, closed when another opens.
    private readonly Dictionary<string, BitmapSource> _thumbnails = new(StringComparer.Ordinal);
    private ImageWindow? _imageWindow;

    // The candidates just merged: the next redraw shows the one of them still in the flyout, the plan that stays, whose id
    // the window does not know before that read.
    private IReadOnlyList<string>? _merged;

    // The card whose answer was just undone: the next redraw shows it, back among the cards to answer.
    private string? _undone;

    private List<Card> _cards = [];
    private int _index;

    // While an answer or an undo is on its way, a redraw waits, and so does closing because nothing is left: the card stays
    // as it is until the daemon has answered. A count, since the user may answer another card meanwhile.
    private int _confirming;
    private Flyout? _waiting;
    private bool _closeAfterConfirming;
    private bool _closingQuietly;

    /// <param name="answer">Forwards an answer; returns null when the daemon took it, or why it was not taken.</param>
    /// <param name="answerCandidate">
    /// Forwards the answer to a candidate of the digest, its plan and one option of its card; returns as
    /// <paramref name="answer"/> does.
    /// </param>
    /// <param name="mergeCandidates">
    /// Forwards the merge of two or more candidates of the digest, their plans; returns as <paramref name="answer"/> does.
    /// </param>
    /// <param name="undo">
    /// Forwards the "Undo" of an answered card, its answer's id; returns null when the daemon undid it, or why it did not.
    /// </param>
    /// <param name="readImage">
    /// Reads an image through the daemon, by its id: its bytes, none when the daemon keeps no such image, or why it could not
    /// be read.
    /// </param>
    /// <param name="later">The user chose "later"; the window is already closed.</param>
    /// <param name="dismissed">The user closed the window; it counts as "later", logged as dismissed.</param>
    public FlyoutWindow(
        Func<string, IReadOnlyList<TrayStepAnswer>, Task<Refusal?>> answer,
        Func<string, string, Task<Refusal?>> answerCandidate,
        Func<IReadOnlyList<string>, Task<Refusal?>> mergeCandidates,
        Func<string, Task<Refusal?>> undo,
        Func<string, Task<(byte[]? Bytes, Refusal? Refusal)>> readImage,
        Action later,
        Action dismissed)
    {
        _answer = answer;
        _answerCandidate = answerCandidate;
        _mergeCandidates = mergeCandidates;
        _undo = undo;
        _readImage = readImage;
        _later = later;
        _dismissed = dismissed;

        Title = "loom";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - (2 * Gap);
        WindowStyle = WindowStyle.ToolWindow;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // An implicit style applies to its exact type only: the theme's window style is asked for by name.
        SetResourceReference(StyleProperty, typeof(Window));
        _counter.Foreground = _muted;
        _meetingHold.Foreground = _muted;

        // "Later" and the window's X name only the cards still to answer: the answered ones stay answered.
        _laterButton.Click += (_, _) =>
        {
            CloseQuietly();
            _later();
        };

        _previous.Click += (_, _) => Move(-1);
        _next.Click += (_, _) => Move(+1);
        _navigation.Children.Add(_previous);
        _navigation.Children.Add(_counter);
        _navigation.Children.Add(_next);

        // The left and right keys move between cards, except in the field where a name is typed.
        PreviewKeyDown += (_, e) =>
        {
            if ((e.Key == Key.Left || e.Key == Key.Right) && Keyboard.FocusedElement is not TextBox)
            {
                Move(e.Key == Key.Left ? -1 : +1);
                e.Handled = true;
            }
        };

        var bar = new DockPanel { Margin = new Thickness(Gap, 0, Gap, Gap), LastChildFill = false };
        DockPanel.SetDock(_navigation, Dock.Left);
        DockPanel.SetDock(_laterButton, Dock.Right);
        bar.Children.Add(_navigation);
        bar.Children.Add(_laterButton);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        DockPanel.SetDock(_meetingHold, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(_meetingHold);
        root.Children.Add(new ScrollViewer { Content = _card, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        // Placed once its height is known, and again whenever the content changes it.
        SizeChanged += (_, _) => PlaceAtBottomRight();
    }

    /// <summary>
    /// Shows <paramref name="flyout"/>: the card on screen stays while it is in the flyout, with the choices made on its steps
    /// still there; a card answered moves among the answered at the end, and the next card to answer comes.
    /// </summary>
    public void Render(Flyout flyout)
    {
        if (_confirming > 0)
        {
            _waiting = flyout;
            return;
        }

        var cards = Cards(flyout);
        var onScreen = _index < _cards.Count ? _cards[_index].Key : null;
        var stays = onScreen is null ? -1 : cards.FindIndex(c => c.Key == onScreen);
        if (_merged is { } merged)
        {
            // After a merge the card on screen is the plan that stays, whichever card the merge was made from.
            _merged = null;
            var kept = cards.FindIndex(c => c.Candidate is not null && merged.Contains(c.Key, StringComparer.Ordinal));
            stays = kept >= 0 ? kept : stays;
        }

        if (_undone is { } undone)
        {
            // After an undo the card on screen is the one that came back.
            _undone = null;
            var back = cards.FindIndex(c => c.Key == undone);
            stays = back >= 0 ? back : stays;
        }

        _index = Math.Max(0, stays >= 0 ? stays : Math.Min(_index, cards.Count - 1));
        if (stays < 0 && _index < cards.Count && cards[_index].Answered is not null)
        {
            // The card on screen was answered: the nearest card still to answer comes, not an answered one.
            _index = Math.Max(0, cards.FindLastIndex(c => c.Answered is null));
        }

        _cards = cards;
        Forget(cards);

        _laterButton.Content = flyout.Later;
        _meetingHold.Visibility = flyout.MeetingHoldInactive ? Visibility.Visible : Visibility.Collapsed;
        ShowCard();
    }

    /// <summary>The daemon answered a read: a reason the tray wrote because it did not answer is over.</summary>
    public void DaemonAnswered()
    {
        var written = _refusals.Where(r => r.Value.WrittenByTray).Select(r => r.Key).ToList();
        written.ForEach(id => _refusals.Remove(id));
        if (written.Count > 0 && _confirming == 0)
        {
            ShowCard();
        }
    }

    /// <summary>
    /// Nothing is left to show, the last card answered included: the window closes without reporting anything, once the
    /// answer on its way, if any, has its reply.
    /// </summary>
    public void Withdraw()
    {
        if (_confirming > 0)
        {
            _closeAfterConfirming = true;
            return;
        }

        CloseQuietly();
    }

    /// <summary>Closes the window at once without reporting anything: the tray quits.</summary>
    public void CloseQuietly()
    {
        if (_closingQuietly)
        {
            return;
        }

        _closingQuietly = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closingQuietly || e.Cancel)
        {
            return;
        }

        _closingQuietly = true;
        _dismissed();
    }

    private void PlaceAtBottomRight()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - Gap;
        Top = area.Bottom - ActualHeight - Gap;
    }

    // ---- Cards ----

    // One card per decision and per candidate; the digest's lines on a card of their own, before the digest's decisions;
    // the candidates after them, in the daemon's order, so that a long backlog does not bury a deferred decision; the answered cards last, in the daemon's order, the latest first.
    private sealed record Card(
        string Key, FlyoutDecision? Decision, IReadOnlyList<FlyoutLine>? Lines, FlyoutCandidate? Candidate, bool InDigest, FlyoutAnswer? Answered = null);

    private static List<Card> Cards(Flyout flyout)
    {
        var cards = flyout.Decisions.Select(d => new Card(d.Id, d, null, null, InDigest: false)).ToList();
        if (flyout.Digest is { } digest)
        {
            if (digest.Lines.Count > 0)
            {
                cards.Add(new Card("digest " + digest.Until, null, digest.Lines, null, InDigest: true));
            }

            cards.AddRange(digest.Decisions.Select(d => new Card(d.Id, d, null, null, InDigest: true)));
            cards.AddRange(digest.Candidates.Select(c => new Card(c.Id, null, null, c, InDigest: true)));
        }

        cards.AddRange((flyout.Answered ?? []).Select(a => new Card(AnswerKey + a.Id, null, null, null, InDigest: false, a)));
        return cards;
    }

    // What the user did on decisions and candidates that left, or on steps and options no longer there, is forgotten.
    private void Forget(List<Card> cards)
    {
        var keys = cards.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _refusals.Keys.Where(id => !keys.Contains(id)).ToList())
        {
            _refusals.Remove(id);
        }

        var decisions = cards.Where(c => c.Decision is not null).ToDictionary(c => c.Key, c => c.Decision!, StringComparer.Ordinal);

        foreach (var (id, chosen) in _choices.ToList())
        {
            if (!decisions.TryGetValue(id, out var decision))
            {
                _choices.Remove(id);
                continue;
            }

            foreach (var (step, option) in chosen.ToList())
            {
                if (!decision.Steps.Any(s => s.Id == step && s.Options.Any(o => o.Kind == option && o.Available)))
                {
                    chosen.Remove(step);
                }
            }
        }

        foreach (var (decision, step) in _postponements.Keys.ToList())
        {
            if (!decisions.TryGetValue(decision, out var still) || !still.Steps.Any(s => s.Id == step && s.Options.Any(o => o.Postpone is not null)))
            {
                _postponements.Remove((decision, step));
            }
        }

        var candidates = cards.Where(c => c.Candidate is not null).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, ticked) in _merging.ToList())
        {
            if (!candidates.Contains(id))
            {
                _merging.Remove(id);
                continue;
            }

            ticked.IntersectWith(candidates);
        }
    }

    // Moving answers and defers nothing; it waits while an answer is on its way.
    private void Move(int by)
    {
        var to = _index + by;
        if (_confirming > 0 || to < 0 || to >= _cards.Count)
        {
            return;
        }

        _index = to;
        ShowCard();
    }

    // The card on screen, drawn again from the flyout and what the user did on it.
    private void ShowCard()
    {
        _navigation.Visibility = _cards.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _counter.Text = $"{_index + 1} of {_cards.Count}";
        _previous.IsEnabled = _index > 0;
        _next.IsEnabled = _index < _cards.Count - 1;
        _card.Child = _index < _cards.Count ? Build(_cards[_index]) : null;
    }

    private StackPanel Build(Card card)
    {
        var panel = new StackPanel();
        if (card.InDigest)
        {
            panel.Children.Add(new TextBlock { Text = "Digest", Foreground = _muted, FontSize = 11, Margin = new Thickness(0, 0, 0, 2) });
        }

        if (card.Answered is { } answered)
        {
            Answered(answered, card.Key, panel);
        }
        else if (card.Lines is { } lines)
        {
            foreach (var line in lines)
            {
                panel.Children.Add(new TextBlock { Text = line.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
            }
        }
        else if (card.Candidate is { } candidate)
        {
            Candidate(candidate, panel);
        }
        else
        {
            Decision(card.Decision!, panel);
        }

        return panel;
    }

    // An answered card: what the card was about, the option taken in the daemon's words, and
    // "Undo", which the daemon carries out; refused, the card says why ("Not undone"), the later answer to undo first
    // included.
    private void Answered(FlyoutAnswer answered, string key, StackPanel panel)
    {
        panel.Children.Add(StepDescription(answered.Title));
        if (answered.Image is { } image)
        {
            panel.Children.Add(Thumbnail(image));
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        row.Children.Add(new TextBlock
        {
            Text = "✓ " + answered.Taken,
            Foreground = _taken,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        });
        var undo = new Button { Content = "Undo", Padding = new Thickness(12, 2, 12, 2) };
        undo.Click += async (_, _) =>
        {
            var undone = await Send(key, [undo], () => _undo(answered.Id));
            if (undone)
            {
                _undone = answered.CardId;
            }
        };
        row.Children.Add(undo);
        panel.Children.Add(row);
        if (_refusals.TryGetValue(key, out var refusal))
        {
            panel.Children.Add(WindowParts.RefusalBand("Not undone", refusal, _refusedText, _refusedBackground));
        }
    }

    // One candidate of the digest: its title and source line grey, the source line a link to its page when it
    // has one, when loom first saw it, the deep dive on demand (the sources of the candidates merged into it), each step's
    // description large and bold with its kind of work, what it waits for and its links below, then its answers as buttons
    // on equal columns that wrap. One click answers at once, as on a decision's card of one step; an
    // answer the daemon shows unavailable is a disabled button. Then "Merge with…" when other candidates wait. Edits stay in
    // the panel.
    private void Candidate(FlyoutCandidate candidate, StackPanel panel)
    {
        panel.Children.Add(new TextBlock { Text = candidate.Title, Foreground = _muted, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(SourceLine(candidate.SourceLine, candidate.SourceUrl));
        AddFirstSeen(candidate.FirstSeenLine, panel);
        if (!string.IsNullOrWhiteSpace(candidate.DeepDive))
        {
            panel.Children.Add(Details(candidate.DeepDive));
        }

        var controls = new List<Control>();
        var answer = new StackPanel();
        Task SendAsync(Func<Task<Refusal?>> forward) => Send(candidate.Id, controls, forward);
        foreach (var step in candidate.Steps)
        {
            answer.Children.Add(StepDescription(step.Description));
            answer.Children.Add(new TextBlock
            {
                Text = step.When is { } when ? $"{step.ActionLabel} · {when}" : step.ActionLabel,
                Foreground = _muted,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            });
            if (Links(step.Links) is { } links)
            {
                answer.Children.Add(links);
            }
        }

        var options = EqualColumns(new WrapPanel { Margin = new Thickness(0, 10, 0, 0) });
        foreach (var option in candidate.Options)
        {
            var click = new Button
            {
                Content = option.Label,
                Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(0, 0, 6, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = option.Available,
                Tag = option.Available,
            };
            click.Click += async (_, _) => await SendAsync(() => _answerCandidate(candidate.Id, option.Kind));
            options.Children.Add(click);
            controls.Add(click);
        }

        answer.Children.Add(options);
        var others = _cards.Select(c => c.Candidate).OfType<FlyoutCandidate>().Where(c => c.Id != candidate.Id).ToList();
        if (others.Count > 0)
        {
            answer.Children.Add(MergeWith(candidate, others, controls, SendAsync));
        }

        panel.Children.Add(answer);
        if (_refusals.TryGetValue(candidate.Id, out var refusal))
        {
            panel.Children.Add(RefusalBand(refusal));
        }
    }

    // "Merge with…": opens, inside the card, the other candidates waiting in the flyout, each its first
    // step's description and its source line, with a check box, and "Merge", enabled once one is ticked. Merging is sent at
    // once as an answer is; afterwards the card on screen is the plan that stays, from the next read. Which plan stays, and
    // whether the merge is allowed, is the daemon's to say.
    private StackPanel MergeWith(
        FlyoutCandidate candidate, List<FlyoutCandidate> others, List<Control> controls, Func<Func<Task<Refusal?>>, Task> send)
    {
        var area = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var open = new Button { Content = "Merge with…", Padding = new Thickness(10, 2, 10, 2), HorizontalAlignment = HorizontalAlignment.Left };
        controls.Add(open);
        area.Children.Add(open);
        if (!_merging.TryGetValue(candidate.Id, out var ticked))
        {
            open.Click += (_, _) =>
            {
                _merging[candidate.Id] = new HashSet<string>(StringComparer.Ordinal);
                ShowCard();
            };
            return area;
        }

        open.Click += (_, _) =>
        {
            _merging.Remove(candidate.Id);
            ShowCard();
        };

        var merge = new Button { Content = "Merge", Padding = new Thickness(12, 2, 12, 2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        void Mergeable() => merge.IsEnabled = ticked.Count > 0;

        var list = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var other in others)
        {
            var what = new StackPanel();
            what.Children.Add(new TextBlock { Text = other.Steps.Count > 0 ? other.Steps[0].Description : other.Title, TextWrapping = TextWrapping.Wrap });
            what.Children.Add(SourceLine(other.SourceLine, url: null));
            var box = new CheckBox { Content = what, IsChecked = ticked.Contains(other.Id), Margin = new Thickness(0, 0, 0, 6) };
            box.Checked += (_, _) =>
            {
                ticked.Add(other.Id);
                Mergeable();
            };
            box.Unchecked += (_, _) =>
            {
                ticked.Remove(other.Id);
                Mergeable();
            };
            list.Children.Add(box);
            controls.Add(box);
        }

        merge.Click += async (_, _) =>
        {
            IReadOnlyList<string> plans = [candidate.Id, .. others.Select(o => o.Id).Where(ticked.Contains)];
            await send(async () =>
            {
                var refused = await _mergeCandidates(plans);
                if (refused is null)
                {
                    _merging.Remove(candidate.Id);
                    _merged = plans;
                }

                return refused;
            });
        };
        Mergeable();
        controls.Add(merge);
        area.Children.Add(list);
        area.Children.Add(merge);
        return area;
    }

    // One line, cut with an ellipsis; the whole of it on hover. A link to the source's page when the
    // daemon sends one.
    private TextBlock SourceLine(string text, string? url)
    {
        var line = new TextBlock
        {
            Foreground = _muted,
            FontSize = 11,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = new ToolTip { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 400 } },
        };
        line.Inlines.Add(Link(text, url));
        return line;
    }

    private Expander Details(string text) => new()
    {
        Header = "Details",
        Foreground = _muted,
        Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = _muted },
    };

    // Equal columns that wrap: once the items are measured, as many columns as the widest item allows,
    // sharing the card's width, every item filling its column.
    private static WrapPanel EqualColumns(WrapPanel panel)
    {
        panel.Loaded += (_, _) =>
        {
            var widest = panel.Children.OfType<FrameworkElement>().Select(c => c.DesiredSize.Width).DefaultIfEmpty(0).Max();
            if (widest > 0 && panel.ActualWidth > 0)
            {
                var columns = Math.Max(1, Math.Floor(panel.ActualWidth / widest));
                panel.ItemWidth = Math.Floor(panel.ActualWidth / columns);
            }
        };
        return panel;
    }

    // The image written down with a step: a thumbnail at most the card's width, shown once
    // the daemon gave its bytes, that opens the image whole in a window of the tray; why it could not be read under it.
    private StackPanel Thumbnail(string imageId)
    {
        var image = new Image { MaxHeight = 160, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        var open = new Button
        {
            Content = image,
            Padding = new Thickness(2),
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand,
            ToolTip = "Open the image",
            Visibility = Visibility.Collapsed,
        };
        open.Click += async (_, _) => await OpenImageAsync(imageId);
        if (_thumbnails.TryGetValue(imageId, out var known))
        {
            image.Source = known;
            open.Visibility = Visibility.Visible;
        }
        else
        {
            _ = ShowThumbnailAsync(imageId, image, open);
        }

        var block = new StackPanel();
        block.Children.Add(open);
        if (_refusals.TryGetValue(ImageKey + imageId, out var refusal))
        {
            block.Children.Add(RefusalBand(refusal));
        }

        return block;
    }

    private async Task ShowThumbnailAsync(string imageId, Image image, Button open)
    {
        var (bytes, _) = await _readImage(imageId);
        if (bytes is not null && Bitmap(bytes) is { } bitmap)
        {
            _thumbnails[imageId] = bitmap;
            image.Source = bitmap;
            open.Visibility = Visibility.Visible;
        }
    }

    // The image read again through the daemon, never from a file, and shown whole in a window of the tray above the flyout,
    // which stays as it was; not read, the card says why, as for an answer not sent. An image the daemon no longer keeps
    // opens nothing.
    private async Task OpenImageAsync(string imageId)
    {
        var (bytes, refusal) = await _readImage(imageId);
        if (refusal is not null)
        {
            _refusals[ImageKey + imageId] = refusal;
            ShowCard();
            return;
        }

        if (_refusals.Remove(ImageKey + imageId))
        {
            ShowCard();
        }

        if (bytes is null || Bitmap(bytes) is not { } bitmap)
        {
            return;
        }

        _imageWindow?.Close();
        var window = _imageWindow = new ImageWindow(bitmap) { Owner = this };
        window.Closed += (_, _) =>
        {
            if (_imageWindow == window)
            {
                _imageWindow = null;
            }
        };
        window.Show();
    }

    // What to do is read first: a step's description, large and bold.
    private static TextBlock StepDescription(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) };

    // A click sent at once, the same for a decision, a candidate and an answered card's "Undo":
    // the card's controls are disabled until the daemon answers. Taken, the card moves among the answered, or back among
    // those to answer, at the read the tray makes then; refused, it comes back with the reason, kept under the card's key.
    // Returns whether it was taken.
    private async Task<bool> Send(string key, IReadOnlyList<Control> controls, Func<Task<Refusal?>> forward)
    {
        foreach (var control in controls)
        {
            control.IsEnabled = false;
        }

        _refusals.Remove(key);
        _confirming++;
        try
        {
            if (await forward() is { } refused)
            {
                _refusals[key] = refused;
                return false;
            }

            return true;
        }
        finally
        {
            Confirmed();
        }
    }

    // When loom first saw what a card is about and how often it was pushed later, in the daemon's words, under the source
    // line; an older daemon sends none.
    private void AddFirstSeen(string? line, StackPanel panel)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            panel.Children.Add(new TextBlock { Text = line, Foreground = _muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        }
    }

    // One decision. On a card of steps, what to do is read first: each step's description, large and bold, under the
    // decision's title (its trigger or question) and its source in grey; a notice keeps its title first, since the title is
    // what fails. Then the deep dive on demand, each step with its options, or a notice's one
    // button. On a card of one step the options are buttons and one click answers; on a card of several each step's
    // options are choice marks, and the card's "Send" answers it once every step has a choice. Every
    // answer is sent at once.
    private void Decision(FlyoutDecision decision, StackPanel panel)
    {
        var ofSteps = decision.Steps.Count > 0;
        var title = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (ofSteps)
        {
            title.Foreground = _muted;
        }
        else
        {
            title.FontWeight = FontWeights.SemiBold;
            title.FontSize = 14;
        }

        title.Inlines.Add(decision.Title);
        if (decision.Stale)
        {
            title.Inlines.Add(new System.Windows.Documents.Run("  stale") { Foreground = _muted, FontWeight = FontWeights.Normal });
        }

        panel.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(decision.SourceLine))
        {
            panel.Children.Add(SourceLine(decision.SourceLine, decision.SourceUrl));
        }

        AddFirstSeen(decision.FirstSeenLine, panel);
        if (!string.IsNullOrWhiteSpace(decision.DeepDive))
        {
            panel.Children.Add(Details(decision.DeepDive));
        }

        var controls = new List<Control>();
        var answer = new StackPanel();
        Task SendAsync(IReadOnlyList<TrayStepAnswer> answers) => Send(decision.Id, controls, () => _answer(decision.Id, answers));

        // The number and unit of a step's postponement: what the user chose before a redraw, or the daemon's default.
        (int Amount, string Unit) Postponement(string stepId, FlyoutPostpone postpone) =>
            _postponements.TryGetValue((decision.Id, stepId), out var kept) ? kept : (postpone.Amount, postpone.Unit);

        var several = decision.Steps.Count > 1;
        var chosen = !several
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : _choices.TryGetValue(decision.Id, out var kept) ? kept : _choices[decision.Id] = new Dictionary<string, string>(StringComparer.Ordinal);
        Button? sendButton = null;
        if (several)
        {
            sendButton = new Button { Content = "Send", Padding = new Thickness(12, 2, 12, 2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            sendButton.Click += async (_, _) => await SendAsync([.. decision.Steps.Select(s => Chosen(s, chosen[s.Id]))]);
        }

        // A step's choice as it is sent: with its number and unit when the option is a postponement.
        TrayStepAnswer Chosen(FlyoutStep step, string kind) =>
            step.Options.FirstOrDefault(o => o.Kind == kind)?.Postpone is { } postpone
                ? Postponed(step.Id, kind, Postponement(step.Id, postpone))
                : new TrayStepAnswer(step.Id, kind);

        // "Send" is enabled only once every step of the card has a choice; the tag keeps it so after a refusal.
        void Sendable()
        {
            if (sendButton is not null)
            {
                sendButton.IsEnabled = decision.Steps.All(s => chosen.ContainsKey(s.Id));
                sendButton.Tag = sendButton.IsEnabled;
            }
        }

        foreach (var step in decision.Steps)
        {
            answer.Children.Add(StepDescription(step.Description));
            answer.Children.Add(new TextBlock
            {
                Text = step.LateLabel is { } late ? $"{step.ActionLabel} · {late}" : step.ActionLabel,
                Foreground = _muted,
                FontSize = 11,
            });
            if (Links(step.Links) is { } links)
            {
                answer.Children.Add(links);
            }

            // A meeting to set up: "Open the draft" opens Outlook on the web; it answers nothing, "Sent" does.
            if (step.Draft is { } draft && Links([draft]) is { } drafted)
            {
                answer.Children.Add(drafted);
            }

            if (step.Image is { } image)
            {
                answer.Children.Add(Thumbnail(image));
            }

            // One grid of two equal columns, the same on every step of the card, in the daemon's order; an option that
            // carries a postponement on a row of its own below, with its number and unit.
            var options = new UniformGrid { Columns = 2, Margin = new Thickness(0, 6, 0, 0) };
            var postponeRows = new List<StackPanel>();
            StackPanel? whose = null;
            foreach (var option in step.Options)
            {
                ContentControl control;
                PostponeChooser? chooser = null;
                if (option.Postpone is { } postpone)
                {
                    var (amount, unit) = Postponement(step.Id, postpone);
                    chooser = new PostponeChooser(postpone, amount, unit) { IsEnabled = option.Available };
                }

                if (several)
                {
                    // A choice mark (○ / ●), visibly not a button: a click chooses and sends nothing.
                    var mark = new RadioButton
                    {
                        GroupName = decision.Id + "/" + step.Id,
                        IsChecked = chosen.TryGetValue(step.Id, out var was) && was == option.Kind,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 12, 4),
                    };
                    mark.Checked += (_, _) =>
                    {
                        chosen[step.Id] = option.Kind;
                        Sendable();
                    };
                    control = mark;
                }
                else if (option.Kind == SomeoneElse)
                {
                    // "Someone else's" needs a name: the click shows a field for it, sent with its own button.
                    whose = Whose(step.Id, controls, SendAsync, _muted);
                    var ask = new Button { Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 4) };
                    var field = whose;
                    ask.Click += (_, _) =>
                    {
                        field.Visibility = Visibility.Visible;
                        field.Children.OfType<TextBox>().First().Focus();
                    };
                    control = ask;
                }
                else if (chooser is not null)
                {
                    // One click postpones by the number and unit beside it, as every option on a card of one step answers.
                    var click = new Button { Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0) };
                    var box = chooser;
                    click.Click += async (_, _) => await SendAsync([Postponed(step.Id, option.Kind, (box.Amount, box.Unit))]);
                    control = click;
                }
                else
                {
                    var click = new Button { Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 4) };
                    click.Click += async (_, _) => await SendAsync([new TrayStepAnswer(step.Id, option.Kind, Meeting: option.Meeting)]);
                    control = click;
                }

                // An option the daemon lists as not available is shown disabled, and the tag keeps it disabled when the controls are
                // enabled again. A newer daemon lists every decision option available; an older one
                // still lists "loom does it" as not.
                control.Content = option.Label;
                control.IsEnabled = option.Available;
                control.Tag = option.Available;
                control.HorizontalAlignment = HorizontalAlignment.Stretch;
                controls.Add(control);
                if (chooser is null)
                {
                    options.Children.Add(control);
                    continue;
                }

                // The number and unit are kept for a redraw; on a card of several steps, changing them picks the option.
                var mine = control;
                chooser.Changed += () =>
                {
                    _postponements[(decision.Id, step.Id)] = (chooser.Amount, chooser.Unit);
                    if (mine is RadioButton { IsChecked: not true } pick && pick.IsEnabled)
                    {
                        pick.IsChecked = true;
                    }
                };
                control.VerticalAlignment = VerticalAlignment.Center;
                control.Margin = new Thickness(0, 0, 8, 0);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 4) };
                row.Children.Add(control);
                row.Children.Add(chooser);
                postponeRows.Add(row);
            }

            answer.Children.Add(options);
            postponeRows.ForEach(r => answer.Children.Add(r));
            if (whose is not null)
            {
                answer.Children.Add(whose);
            }
        }

        if (sendButton is not null)
        {
            Sendable();
            answer.Children.Add(sendButton);
            controls.Add(sendButton);
        }

        if (decision.Acknowledge is { } acknowledge)
        {
            var ok = new Button { Content = acknowledge, Padding = new Thickness(12, 2, 12, 2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            ok.Click += async (_, _) => await SendAsync([]);
            answer.Children.Add(ok);
            controls.Add(ok);
        }

        panel.Children.Add(answer);
        if (_refusals.TryGetValue(decision.Id, out var refusal))
        {
            panel.Children.Add(RefusalBand(refusal));
        }
    }

    // An answer not taken, in the band that says it was not saved.
    private Border RefusalBand(Refusal refusal) => WindowParts.RefusalBand("Not sent", refusal, _refusedText, _refusedBackground);

    // An answer or an undo has its reply: the redraw that waited for it is shown, or the window closes if nothing is left;
    // without either, the card is drawn again from what the user did, the reason of one not taken included.
    private void Confirmed()
    {
        if (--_confirming > 0)
        {
            return;
        }

        if (_closeAfterConfirming)
        {
            CloseQuietly();
        }
        else if (_waiting is { } flyout)
        {
            _waiting = null;
            Render(flyout);
        }
        else
        {
            ShowCard();
        }
    }

    // A postponement's answer: the option with the number and the unit's name.
    private static TrayStepAnswer Postponed(string stepId, string kind, (int Amount, string Unit) by) =>
        new(stepId, kind, Amount: by.Amount, Unit: by.Unit);

    // The field behind "someone else's": whose the step is, then "Send". The daemon refuses an empty name and says so, like
    // any refused answer; the field is hidden until the option is clicked.
    private static StackPanel Whose(
        string stepId,
        List<Control> controls,
        Func<IReadOnlyList<TrayStepAnswer>, Task> send,
        Brush muted)
    {
        var name = new TextBox { MinWidth = 220, Margin = new Thickness(0, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center };
        var ok = new Button { Content = "Send", Padding = new Thickness(12, 2, 12, 2), IsEnabled = false, Tag = true };
        name.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        ok.Click += async (_, _) => await send([new TrayStepAnswer(stepId, SomeoneElse, Person: name.Text.Trim())]);
        controls.Add(ok);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 4) };
        row.Children.Add(new TextBlock { Text = "Whose?", Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        row.Children.Add(name);
        row.Children.Add(ok);
        return row;
    }
}
