using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Domain.Common;
using Freeqy.Domain.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Files;

/// <summary>
/// A stored file as clients see it. <paramref name="DownloadUrl"/> is signed and stops working at
/// <paramref name="DownloadUrlExpiresAt"/> (UTC); load the item again for a fresh one.
/// </summary>
public sealed record FileDownloadResponse(string FileName, string ContentType, long SizeBytes, string DownloadUrl, DateTime DownloadUrlExpiresAt);

/// <summary>An upload whose name was cleaned and whose bytes match an accepted type.</summary>
internal sealed record CheckedUpload(FileUpload Upload, string FileName, string ContentType);

internal static class FileLinks
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    public static FileDownloadResponse Sign(this IFileStorage storage, string key, string fileName, string contentType, long sizeBytes, DateTime now)
    {
        var expiresAt = DateTime.SpecifyKind(now, DateTimeKind.Utc) + Lifetime;
        return new FileDownloadResponse(fileName, contentType, sizeBytes, storage.GetDownloadUrl(key, fileName, expiresAt), expiresAt);
    }
}

internal static class FileUploads
{
    /// <summary>1 byte to <see cref="FileLimits.MaxFileBytes"/>, with a file name.</summary>
    public static IRuleBuilderOptions<T, FileUpload> ValidUpload<T>(this IRuleBuilder<T, FileUpload> rule) =>
        rule.NotNull()
            .Must(f => f.Length > 0).WithMessage("The file is empty.")
            .Must(f => f.Length <= FileLimits.MaxFileBytes).WithMessage($"Each file must be {FileLimits.MaxFileBytes / 1024 / 1024} MB or smaller.")
            .Must(f => AttachmentFiles.CleanFileName(f.FileName) is not null).WithMessage("The file needs a name.");

    /// <summary>Checks every file's type from its bytes. Fails with <see cref="FileErrors.UnsupportedType"/> on the first bad one.</summary>
    public static async Task<Result<IReadOnlyList<CheckedUpload>>> CheckAsync(IReadOnlyList<FileUpload> files, CancellationToken cancellationToken)
    {
        var checkedFiles = new List<CheckedUpload>(files.Count);
        foreach (var file in files)
        {
            var name = AttachmentFiles.CleanFileName(file.FileName);
            var contentType = name is null ? null : await AttachmentFiles.DetectContentTypeAsync(file.Content, name, cancellationToken);
            if (contentType is null)
                return FileErrors.UnsupportedType;

            checkedFiles.Add(new CheckedUpload(file, name!, contentType));
        }

        return checkedFiles;
    }

    /// <summary>Stores the files privately under <paramref name="folder"/>. If one fails, the ones already stored are deleted.</summary>
    public static async Task<List<UploadedFile>> StoreAsync(
        this IFileStorage storage, IReadOnlyList<CheckedUpload> files, string folder, ILogger logger, CancellationToken cancellationToken)
    {
        var stored = new List<UploadedFile>(files.Count);
        try
        {
            foreach (var file in files)
            {
                var key = await storage.UploadPrivateFileAsync(file.Upload, file.FileName, folder, cancellationToken);
                stored.Add(new UploadedFile(key, file.FileName, file.ContentType, file.Upload.Length));
            }

            return stored;
        }
        catch
        {
            await storage.DeleteQuietlyAsync(stored.Select(f => f.StorageKey), logger, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Saves; if saving fails, deletes the files just stored so they don't sit orphaned, then rethrows.</summary>
    public static async Task SaveOrDiscardAsync(
        this IApplicationDbContext db, IFileStorage storage, IEnumerable<UploadedFile> stored, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            await storage.DeleteQuietlyAsync(stored.Select(f => f.StorageKey), logger, CancellationToken.None);
            throw;
        }
    }
}

internal static class FileCleanup
{
    /// <summary>
    /// The rows are already gone, so a failed delete only leaves an orphaned file: log it instead of failing the request.
    /// </summary>
    public static async Task DeleteQuietlyAsync(this IFileStorage storage, IEnumerable<string?> keys, ILogger logger, CancellationToken cancellationToken)
    {
        foreach (var key in keys.OfType<string>().Distinct())
        {
            try
            {
                await storage.DeleteAsync(key, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not delete stored file {Key}", key);
            }
        }
    }
}

internal static class FileQueries
{
    /// <summary>Bytes stored for a project: its file resources, task attachments and attachments in its channels.</summary>
    public static async Task<long> ProjectStorageUsedAsync(this IApplicationDbContext db, Guid projectId, CancellationToken cancellationToken)
    {
        var resources = await db.ProjectResources.Where(r => r.ProjectId == projectId).SumAsync(r => r.SizeBytes ?? 0, cancellationToken);
        var tasks = await db.TaskAttachments.Where(a => a.ProjectId == projectId).SumAsync(a => a.SizeBytes, cancellationToken);
        var messages = await db.MessageAttachments.Where(a => a.ProjectId == projectId).SumAsync(a => a.SizeBytes, cancellationToken);
        return resources + tasks + messages;
    }

    /// <summary>Bytes a user sent in direct and team conversations.</summary>
    public static Task<long> PersonalStorageUsedAsync(this IApplicationDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.MessageAttachments.Where(a => a.UploadedById == userId && a.ProjectId == null).SumAsync(a => a.SizeBytes, cancellationToken);
}
