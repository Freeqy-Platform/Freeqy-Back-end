namespace Freeqy.Application.Abstractions.Storage;

/// <summary>
/// Checks uploads by their first bytes, not by the client's content type or extension, which can be faked.
/// </summary>
public static class ImageFiles
{
    public const long MaxBytes = 5 * 1024 * 1024;

    public static readonly IReadOnlyList<string> AllowedContentTypes = ["image/jpeg", "image/png", "image/webp"];

    /// <summary>Returns true when the stream starts with a JPEG, PNG or WebP signature. Leaves the position at 0.</summary>
    public static async Task<bool> HasImageSignatureAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek)
            throw new ArgumentException("The stream must be seekable.", nameof(stream));

        var header = new byte[12];
        stream.Position = 0;
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
        stream.Position = 0;

        return IsImage(header.AsSpan(0, read));
    }

    public static bool IsImage(ReadOnlySpan<byte> header) =>
        // JPEG: FF D8 FF
        header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ||
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        header.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ||
        // WebP: "RIFF" ???? "WEBP"
        header.Length >= 12 &&
        header[..4].SequenceEqual("RIFF"u8) &&
        header[8..12].SequenceEqual("WEBP"u8);
}
