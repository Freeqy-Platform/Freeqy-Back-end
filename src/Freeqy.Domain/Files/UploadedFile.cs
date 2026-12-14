using Freeqy.Domain.Common;

namespace Freeqy.Domain.Files;

/// <summary>
/// A file already stored (on Cloudinary, privately). <see cref="StorageKey"/> is opaque to the domain: storage uses it to
/// delete the file and to sign download links. <see cref="ContentType"/> is the one detected from the bytes.
/// </summary>
public sealed record UploadedFile(string StorageKey, string FileName, string ContentType, long SizeBytes);

/// <summary>Limits shared by project resources, task attachments and message attachments.</summary>
public static class FileLimits
{
    public const long MaxFileBytes = 10 * 1024 * 1024;

    /// <summary>All files of a project: resources, task attachments and attachments in its channels.</summary>
    public const long MaxProjectBytes = 250L * 1024 * 1024;

    /// <summary>Files a user sent in direct and team conversations (they belong to no project).</summary>
    public const long MaxPersonalBytes = 250L * 1024 * 1024;

    public const int FileNameMaxLength = 255;
    public const int StorageKeyMaxLength = 500;
    public const int ContentTypeMaxLength = 100;

    /// <summary>Null when <paramref name="newBytes"/> fits next to <paramref name="usedBytes"/>.</summary>
    public static Error? CheckQuota(long usedBytes, long newBytes, long limit, Error full) =>
        usedBytes + newBytes > limit ? full : null;
}

public static class FileErrors
{
    public static readonly Error UnsupportedType = Error.Validation(
        "File.UnsupportedType", "Upload an image (JPEG, PNG, WebP, GIF), a PDF, a Word, Excel or PowerPoint file, a text file (TXT, MD) or a ZIP.");
    public static readonly Error ProjectStorageFull = Error.Conflict(
        "File.ProjectStorageFull", $"The project's files would go over {FileLimits.MaxProjectBytes / 1024 / 1024} MB. Delete some files first.");
    public static readonly Error PersonalStorageFull = Error.Conflict(
        "File.PersonalStorageFull", $"Your files in direct and team conversations would go over {FileLimits.MaxPersonalBytes / 1024 / 1024} MB.");
}
