using Loom.Core.Application;
using Loom.Core.Images;
using Loom.Testing;

namespace Loom.Core.Tests.Images;

/// <summary>
/// What an image pasted into the box is: a PNG or a JPEG by its first bytes, never
/// by a name or a declared type, at most 10 MB, kept exactly as received; anything else is refused with the reason, and
/// nothing is saved.
/// </summary>
public sealed class PastedImageTests
{
    private const string NotAnImage = "The image is neither a PNG nor a JPEG, so it is not kept. Nothing was saved.";
    private const string TooLarge = "The image is larger than 10 MB, so it is not kept. Nothing was saved.";

    [Fact]
    public void A_png_is_recognised_by_its_first_eight_bytes_and_kept_as_received()
    {
        var image = PastedImage.Read(TestImages.Png);

        Assert.Equal(ImageMediaType.Png, image.MediaType);
        Assert.Equal(TestImages.Png, image.Bytes);
    }

    [Fact]
    public void A_jpeg_is_recognised_by_its_first_three_bytes_and_kept_as_received()
    {
        var image = PastedImage.Read(TestImages.Jpeg);

        Assert.Equal(ImageMediaType.Jpeg, image.MediaType);
        Assert.Equal(TestImages.Jpeg, image.Bytes);
    }

    public static TheoryData<string, byte[]> NotImages => new()
    {
        { "a GIF", TestImages.Gif },
        { "nothing", [] },
        { "text naming a PNG", "image.png"u8.ToArray() },
        { "a PNG signature cut one byte short", TestImages.Png[..7] },
        { "a PNG signature one byte off", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0B, 0x00] },
        { "a JPEG's first two bytes alone", [0xFF, 0xD8] },
        { "a JPEG's first two bytes and another marker", [0xFF, 0xD8, 0x00, 0xE0] },
        { "a bitmap", [(byte)'B', (byte)'M', 0x46, 0x00, 0x00, 0x00] },
    };

    [Theory]
    [MemberData(nameof(NotImages))]
    public void Bytes_that_are_neither_a_png_nor_a_jpeg_are_refused_with_the_reason(string what, byte[] bytes)
    {
        var refused = Assert.Throws<LoomCommandException>(() => PastedImage.Read(bytes));

        Assert.True(refused.Message == NotAnImage, $"{what}: {refused.Message}");
    }

    [Fact]
    public void An_image_of_ten_megabytes_is_kept_and_one_byte_more_is_refused_with_the_reason()
    {
        Assert.Equal(10 * 1024 * 1024, PastedImage.MaxBytes);

        var largest = PastedImage.Read(TestImages.PngOfSize(PastedImage.MaxBytes));
        var refused = Assert.Throws<LoomCommandException>(() => PastedImage.Read(TestImages.PngOfSize(PastedImage.MaxBytes + 1)));

        Assert.Equal((ImageMediaType.Png, PastedImage.MaxBytes), (largest.MediaType, largest.Bytes.Length));
        Assert.Equal(TooLarge, refused.Message);
    }
}
