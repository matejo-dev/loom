using Loom.Core.Application;
using Loom.Core.Plans;

namespace Loom.Core.Images;

// An image the user pastes into the capture box, kept with
// the step its line makes, read by no model and sent nowhere, its file deleted a number of days after the step is done or
// dropped. No Loom.Llm project and no source or tracker adapter may name this namespace (ArchitectureTests).

/// <summary>The kinds of image loom keeps, recognised by their first bytes.</summary>
public enum ImageMediaType
{
    /// <summary><c>image/png</c>, kept as <c>images/&lt;id&gt;.png</c>.</summary>
    Png,

    /// <summary><c>image/jpeg</c>, kept as <c>images/&lt;id&gt;.jpg</c>.</summary>
    Jpeg,
}

/// <summary>
/// An image as pasted, recognised: PNG or JPEG by its first bytes, never by a name or a declared type, at most
/// <see cref="MaxBytes"/>, its bytes kept exactly as received.
/// </summary>
/// <param name="MediaType">What its first bytes say it is.</param>
/// <param name="Bytes">The bytes as received: no decoding, resizing or re-encoding.</param>
public sealed record PastedImage(ImageMediaType MediaType, byte[] Bytes)
{
    /// <summary>The largest image kept: 10 MB, counted as 10 × 1024 × 1024 bytes.</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>Recognises <paramref name="bytes"/> as a PNG or a JPEG.</summary>
    /// <exception cref="Application.LoomCommandException">
    /// Neither a PNG nor a JPEG by its first bytes, or larger than <see cref="MaxBytes"/>; the reason says which and that
    /// nothing was saved.
    /// </exception>
    public static PastedImage Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var mediaType = bytes.AsSpan() switch
        {
            var b when b.StartsWith(PngSignature) => ImageMediaType.Png,
            var b when b.StartsWith(JpegStart) => ImageMediaType.Jpeg,
            _ => throw new LoomCommandException("The image is neither a PNG nor a JPEG, so it is not kept. Nothing was saved."),
        };

        return bytes.Length <= MaxBytes
            ? new PastedImage(mediaType, bytes)
            : throw new LoomCommandException("The image is larger than 10 MB, so it is not kept. Nothing was saved.");
    }

    // A PNG's eight-byte signature; a JPEG's start of image marker followed by the first byte of the next marker.
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> JpegStart => [0xFF, 0xD8, 0xFF];
}

/// <summary>
/// The row of one image kept with a step: its file is <c>images/&lt;id&gt;.&lt;png|jpg&gt;</c>
/// in loom's data folder; the bytes never enter the database. The row is never removed: deleting the image deletes
/// its file and sets <paramref name="DeletedAt"/>.
/// </summary>
/// <param name="Id">The image.</param>
/// <param name="Step">The step it was written down with; one image per step, born with it and never moved.</param>
/// <param name="MediaType">What its first bytes said it is.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="ReceivedAt">When the daemon received it with its line.</param>
/// <param name="DeletedAt">When its file was deleted, or null while it is kept.</param>
public sealed record StepImage(
    ImageId Id, StepId Step, ImageMediaType MediaType, long Size, DateTimeOffset ReceivedAt, DateTimeOffset? DeletedAt = null);

/// <summary>An image kept, with its bytes, as the panel and the tray read it through the tray API.</summary>
/// <param name="Image">Its row.</param>
/// <param name="Bytes">Its file's bytes, as received.</param>
public sealed record ImageContent(StepImage Image, byte[] Bytes);

/// <summary>
/// How long an image is kept after its step is done or dropped: <c>Capture:ImageDaysKept</c>
/// whole days, from <see cref="LeastDaysKept"/> to <see cref="MostDaysKept"/>, <see cref="DefaultDaysKept"/> by default. A
/// pure function of the clock, the step and its plan's history: the count starts at the step's latest done or drop, so a
/// step answered again (an undo, a drop taken back) starts it again from its next done or drop.
/// </summary>
public static class ImageRetention
{
    /// <summary>The days kept when the user sets none.</summary>
    public const int DefaultDaysKept = 2;

    /// <summary>The fewest days a user may set.</summary>
    public const int LeastDaysKept = 1;

    /// <summary>The most days a user may set.</summary>
    public const int MostDaysKept = 30;

    /// <summary>
    /// True when the image of <paramref name="step"/> is to be deleted at <paramref name="now"/>: the step is done or dropped,
    /// and has been for longer than <paramref name="daysKept"/> days, counted from its latest done or drop in
    /// <paramref name="history"/> (its plan's history; events of other steps do not count).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="daysKept"/> is outside 1 to 30.</exception>
    public static bool Expired(Step step, IReadOnlyList<PlanEvent> history, int daysKept, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentOutOfRangeException.ThrowIfLessThan(daysKept, LeastDaysKept);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(daysKept, MostDaysKept);
        if (step.State is not (StepState.Done or StepState.Dropped))
        {
            return false;
        }

        // NOTE: a step done or dropped with no such event of its own in the history keeps its image, having no time to count
        // from; every command and answer that ends a step of a line written down writes one (mark_step_done, drop_step, a
        // decision's or the list's answer).
        var closed = history
            .Where(e => e.Step == step.Id && e.Kind is PlanEventKind.StepDone or PlanEventKind.StepDropped)
            .Select(e => (DateTimeOffset?)e.At)
            .Max();
        return closed is { } at && now - at > TimeSpan.FromDays(daysKept);
    }
}
