namespace Loom.Testing;

/// <summary>
/// Images as the capture box receives them, built in code so that no test reads a file or
/// needs an imaging library: loom recognises an image by its first bytes and keeps them as received.
/// </summary>
public static class TestImages
{
    /// <summary>A whole PNG of one pixel, which a browser draws (70 bytes).</summary>
    public static byte[] Png { get; } = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    /// <summary>The start of a JPEG (its SOI marker and a JFIF APP0 segment) and a few bytes: enough to be recognised.</summary>
    public static byte[] Jpeg { get; } =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
        0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9,
    ];

    /// <summary>A GIF's first bytes: an image loom does not keep.</summary>
    public static byte[] Gif { get; } = [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x3B];

    /// <summary>The PNG signature followed by zeros, <paramref name="size"/> bytes in all: recognised as a PNG by its first bytes.</summary>
    public static byte[] PngOfSize(int size)
    {
        var bytes = new byte[size];
        Png.AsSpan(0, 8).CopyTo(bytes);
        return bytes;
    }

    /// <summary>The bytes as the box sends them, base64.</summary>
    public static string Base64(byte[] bytes) => Convert.ToBase64String(bytes);
}
