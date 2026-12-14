using System.Text.Unicode;
using Freeqy.Domain.Files;

namespace Freeqy.Application.Abstractions.Storage;

/// <summary>
/// The files accepted as resources and attachments: images (JPEG, PNG, WebP, GIF), PDF, DOCX/XLSX/PPTX, TXT/MD and ZIP,
/// up to <see cref="FileLimits.MaxFileBytes"/>. The extension picks the type and the first bytes must match it, so a
/// renamed executable is refused. The declared content type is ignored.
/// </summary>
public static class AttachmentFiles
{
    private enum Signature { Jpeg, Png, WebP, Gif, Pdf, Zip, Text }

    private static readonly Dictionary<string, (string ContentType, Signature Signature)> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = ("image/jpeg", Signature.Jpeg),
        [".jpeg"] = ("image/jpeg", Signature.Jpeg),
        [".png"] = ("image/png", Signature.Png),
        [".webp"] = ("image/webp", Signature.WebP),
        [".gif"] = ("image/gif", Signature.Gif),
        [".pdf"] = ("application/pdf", Signature.Pdf),
        [".docx"] = ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", Signature.Zip),
        [".xlsx"] = ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", Signature.Zip),
        [".pptx"] = ("application/vnd.openxmlformats-officedocument.presentationml.presentation", Signature.Zip),
        [".zip"] = ("application/zip", Signature.Zip),
        [".txt"] = ("text/plain", Signature.Text),
        [".md"] = ("text/markdown", Signature.Text)
    };

    private const int TextSampleBytes = 8 * 1024;

    public static IReadOnlyCollection<string> Extensions => Types.Keys;

    /// <summary>
    /// The file name without any path, trimmed and cut to <see cref="FileLimits.FileNameMaxLength"/> (keeping the
    /// extension). Null when nothing usable is left.
    /// </summary>
    public static string? CleanFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        var name = fileName.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length == 0 || name.Trim('.').Length == 0)
            return null;

        if (name.Length > FileLimits.FileNameMaxLength)
        {
            var extension = Path.GetExtension(name);
            name = name[..(FileLimits.FileNameMaxLength - extension.Length)] + extension;
        }

        return name;
    }

    /// <summary>
    /// The content type of an accepted file, from its extension, when its first bytes match; null otherwise.
    /// Leaves the stream at position 0.
    /// </summary>
    public static async Task<string?> DetectContentTypeAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        if (!stream.CanSeek)
            throw new ArgumentException("The stream must be seekable.", nameof(stream));

        if (!Types.TryGetValue(Path.GetExtension(fileName), out var type))
            return null;

        var sample = new byte[type.Signature == Signature.Text ? TextSampleBytes : 12];
        stream.Position = 0;
        var read = await stream.ReadAtLeastAsync(sample, sample.Length, throwOnEndOfStream: false, cancellationToken);
        stream.Position = 0;

        return Matches(type.Signature, sample.AsSpan(0, read), wholeFile: read < sample.Length) ? type.ContentType : null;
    }

    private static bool Matches(Signature signature, ReadOnlySpan<byte> header, bool wholeFile) => signature switch
    {
        Signature.Jpeg => header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        Signature.Png => header.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        Signature.WebP => header.Length >= 12 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8),
        Signature.Gif => header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8),
        Signature.Pdf => header.StartsWith("%PDF-"u8),
        // A file entry, or an empty archive
        Signature.Zip => header.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 0x03, 0x04]) || header.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 0x05, 0x06]),
        Signature.Text => IsText(header, wholeFile),
        _ => false
    };

    // UTF-8 without NUL bytes. A sample cut in the middle of a character may end with up to 3 bytes of it.
    private static bool IsText(ReadOnlySpan<byte> sample, bool wholeFile)
    {
        if (sample.Length == 0 || sample.Contains((byte)0))
            return false;

        if (Utf8.IsValid(sample))
            return true;

        if (wholeFile)
            return false;

        for (var cut = 1; cut <= 3 && cut < sample.Length; cut++)
        {
            if (Utf8.IsValid(sample[..^cut]))
                return true;
        }

        return false;
    }
}
