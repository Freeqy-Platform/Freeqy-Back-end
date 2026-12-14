namespace Freeqy.Application.Abstractions.Storage;

/// <summary>A file received from the client. The handler owns the stream only for the duration of the call.</summary>
public sealed record FileUpload(Stream Content, string FileName, string ContentType, long Length);

/// <summary>Where a stored file lives. <see cref="Key"/> is what <see cref="IFileStorage.DeleteAsync"/> needs.</summary>
public sealed record StoredFile(string Key, string Url);

/// <summary>
/// Stores user uploads. Implemented with Cloudinary in Infrastructure.
/// </summary>
public interface IFileStorage
{
    /// <summary>A public image (profile photo, banner), resized by the storage.</summary>
    /// <param name="folder">Logical folder, such as "users/{id}/photo".</param>
    Task<StoredFile> UploadImageAsync(FileUpload file, string folder, CancellationToken cancellationToken = default);

    /// <summary>
    /// A private file (resources and attachments), stored as is. Nobody can open it without a link from
    /// <see cref="GetDownloadUrl"/>. Returns the key to keep.
    /// </summary>
    /// <param name="fileName">The cleaned name; its extension is kept so downloads open with the right app.</param>
    Task<string> UploadPrivateFileAsync(FileUpload file, string fileName, string folder, CancellationToken cancellationToken = default);

    /// <summary>A signed link to download a private file, valid until <paramref name="expiresAt"/>. Computed locally.</summary>
    string GetDownloadUrl(string key, string fileName, DateTimeOffset expiresAt);

    /// <summary>Deletes a file (public or private). Missing files are ignored.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
}
