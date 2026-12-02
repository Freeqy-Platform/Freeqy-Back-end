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
    /// <param name="folder">Logical folder, such as "users/{id}/photo".</param>
    Task<StoredFile> UploadImageAsync(FileUpload file, string folder, CancellationToken cancellationToken = default);

    /// <summary>Deletes a file. Missing files are ignored.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
}
