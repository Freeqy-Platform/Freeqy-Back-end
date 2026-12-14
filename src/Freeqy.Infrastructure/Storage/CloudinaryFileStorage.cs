using CloudinaryDotNet;
using CloudinaryDotNet.Actions;
using Freeqy.Application.Abstractions.Storage;
using Microsoft.Extensions.Options;

namespace Freeqy.Infrastructure.Storage;

/// <summary>
/// Cloudinary credentials. Set them with user-secrets or environment variables, never in appsettings:
/// <c>Cloudinary:CloudName</c>, <c>Cloudinary:ApiKey</c>, <c>Cloudinary:ApiSecret</c>.
/// </summary>
public sealed class CloudinaryOptions
{
    public const string SectionName = "Cloudinary";

    public string CloudName { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public string ApiSecret { get; init; } = string.Empty;

    /// <summary>Prefix for every upload, so environments sharing one account stay apart (e.g. "freeqy-dev").</summary>
    public string RootFolder { get; init; } = "freeqy";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(CloudName) && !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(ApiSecret);
}

/// <summary>
/// Profile images are public uploads; their keys are the plain public id. Resources and attachments are raw files
/// uploaded as <c>authenticated</c> (no public URL); their keys are <c>raw:{publicId}</c> and they're downloaded through
/// expiring signed links (<see cref="GetDownloadUrl"/>).
/// </summary>
internal sealed class CloudinaryFileStorage : IFileStorage
{
    // Profile images never need more than this; Cloudinary resizes on upload so the stored original stays small
    private const int MaxImageDimension = 1600;
    private const string PrivatePrefix = "raw:";
    private const string PrivateType = "authenticated";

    private readonly Cloudinary _cloudinary;
    private readonly string _rootFolder;

    public CloudinaryFileStorage(IOptions<CloudinaryOptions> options)
    {
        var settings = options.Value;
        _cloudinary = new Cloudinary(new Account(settings.CloudName, settings.ApiKey, settings.ApiSecret));
        _cloudinary.Api.Secure = true;
        _rootFolder = settings.RootFolder.Trim('/');
    }

    public async Task<StoredFile> UploadImageAsync(FileUpload file, string folder, CancellationToken cancellationToken = default)
    {
        var upload = new ImageUploadParams
        {
            File = new FileDescription(file.FileName, file.Content),
            Folder = $"{_rootFolder}/{folder.Trim('/')}",
            UniqueFilename = true,
            UseFilename = false,
            Overwrite = false,
            Transformation = new Transformation().Width(MaxImageDimension).Height(MaxImageDimension).Crop("limit")
        };

        var result = await _cloudinary.UploadAsync(upload, cancellationToken);
        if (result.Error is not null)
            throw new InvalidOperationException($"Cloudinary upload failed: {result.Error.Message}");

        return new StoredFile(result.PublicId, result.SecureUrl.ToString());
    }

    public async Task<string> UploadPrivateFileAsync(FileUpload file, string fileName, string folder, CancellationToken cancellationToken = default)
    {
        // Raw public ids keep their extension, which the downloaded file needs
        var upload = new RawUploadParams
        {
            File = new FileDescription(fileName, file.Content),
            PublicId = $"{_rootFolder}/{folder.Trim('/')}/{Guid.CreateVersion7():N}{Path.GetExtension(fileName).ToLowerInvariant()}",
            Type = PrivateType,
            Overwrite = false
        };

        var result = await _cloudinary.UploadAsync(upload, "raw", cancellationToken);
        if (result.Error is not null)
            throw new InvalidOperationException($"Cloudinary upload failed: {result.Error.Message}");

        return PrivatePrefix + result.PublicId;
    }

    public string GetDownloadUrl(string key, string fileName, DateTimeOffset expiresAt)
    {
        if (!key.StartsWith(PrivatePrefix, StringComparison.Ordinal))
            throw new ArgumentException("Only private files have download links.", nameof(key));

        return _cloudinary.DownloadPrivate(
            key[PrivatePrefix.Length..],
            attachment: true,
            format: string.Empty,
            type: PrivateType,
            expiresAt: expiresAt.ToUnixTimeSeconds(),
            resourceType: "raw",
            targetFilename: fileName);
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var parameters = key.StartsWith(PrivatePrefix, StringComparison.Ordinal)
            ? new DeletionParams(key[PrivatePrefix.Length..]) { ResourceType = ResourceType.Raw, Type = PrivateType }
            : new DeletionParams(key) { ResourceType = ResourceType.Image };

        var result = await _cloudinary.DestroyAsync(parameters);
        if (result.Error is not null)
            throw new InvalidOperationException($"Cloudinary delete failed: {result.Error.Message}");
    }
}

/// <summary>
/// Used in Development when Cloudinary keys aren't set, so the rest of the API still runs.
/// Uploads fail with a clear message.
/// </summary>
internal sealed class UnconfiguredFileStorage : IFileStorage
{
    public Task<StoredFile> UploadImageAsync(FileUpload file, string folder, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(
            "File storage isn't configured. Set Cloudinary:CloudName, Cloudinary:ApiKey and Cloudinary:ApiSecret in user-secrets.");

    public Task<string> UploadPrivateFileAsync(FileUpload file, string fileName, string folder, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(
            "File storage isn't configured. Set Cloudinary:CloudName, Cloudinary:ApiKey and Cloudinary:ApiSecret in user-secrets.");

    public string GetDownloadUrl(string key, string fileName, DateTimeOffset expiresAt) => string.Empty;

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
