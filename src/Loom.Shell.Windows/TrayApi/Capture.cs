namespace Loom.Shell.Windows.TrayApi;

// The capture box's side of the tray API: what POST /tray/capture/preview and POST /tray/capture
// return (Loom.Core.Capturing.CapturePreview and Captured, serialized by the daemon with web defaults), reduced to what the
// box shows or sends back. Kinds stay text: the box echoes them and never branches on them.

/// <summary>
/// What the box shows under the line before it is saved: the reading in words, the links of the PRs and work items loom
/// resolved, the quick times, the quick time applied, whether Enter saves, and the label of "No reminder" while it is
/// offered.
/// </summary>
/// <param name="Reading">The line's reading in words, as the daemon writes it.</param>
/// <param name="Links">The PRs and work items of the line, as links (only <c>https</c> ones are opened).</param>
/// <param name="QuickTimes">The quick times offered now, in the box's order (<c>Alt+1</c> to <c>Alt+4</c>).</param>
/// <param name="Quick">The quick time this reading applied, or null.</param>
/// <param name="Saveable">False while Enter must not save: a line with no date when the user's setting asks for one.</param>
/// <param name="NoReminder">The label of "No reminder" while it is offered, or null.</param>
/// <param name="Meetings">
/// For a line that waits on a meeting with someone, the meetings found with that person,
/// best guess first, which Tab moves through; null or empty otherwise.
/// </param>
/// <param name="Meeting">The id of the meeting this reading binds, or null.</param>
/// <param name="Draft">
/// For a line that sets up a meeting, "Open the draft": the meeting's draft in Outlook on the
/// web; null otherwise.
/// </param>
internal sealed record CapturePreview(
    string Reading,
    IReadOnlyList<FlyoutLink> Links,
    IReadOnlyList<CaptureQuickTime> QuickTimes,
    string? Quick,
    bool Saveable,
    string? NoReminder,
    IReadOnlyList<CaptureMeeting>? Meetings = null,
    string? Meeting = null,
    FlyoutLink? Draft = null);

/// <summary>One meeting the box offers: the id it sends back when Tab picks it, and its words.</summary>
internal sealed record CaptureMeeting(string Id, string Label);

/// <summary>One quick time: what a capture names it by, its button's label, and its instant in words.</summary>
/// <param name="Quick">The name the box sends back: <c>this_afternoon</c>, <c>tomorrow</c>, <c>monday</c>, <c>in_a_week</c>.</param>
/// <param name="Label">The text of its button.</param>
/// <param name="When">Its instant in the user's zone, as the cards write a time.</param>
internal sealed record CaptureQuickTime(string Quick, string Label, string When);

/// <summary>
/// What saving a line made: its one step, which "Undo" drops, the reading saved, which "✓ Saved:" shows, and the offer to
/// remember a name that is no alias yet, or null.
/// </summary>
internal sealed record CaptureSaved(string Step, string Reading, CaptureRemember? Remember = null);

/// <summary>
/// The box's offer to remember a name as a person of the user's list: the person "Yes" adds,
/// and the offer in the daemon's words.
/// </summary>
internal sealed record CaptureRemember(string Alias, string Name, string Address, string Text);

/// <summary>
/// A line to send: the text, the quick time picked (its name) or null, "No reminder", the image pasted into the box, if any,
/// and the meeting picked with Tab, or null for the daemon's best guess.
/// </summary>
internal sealed record CaptureLine(string Text, string? Quick = null, bool NoReminder = false, CaptureImage? Image = null, string? Meeting = null);

/// <summary>
/// An image pasted into the box: its bytes as the clipboard gave them, sent as base64 with
/// the line, and the media type the clipboard declared; the daemon goes by the bytes.
/// </summary>
internal sealed record CaptureImage(string MediaType, byte[] Bytes);
