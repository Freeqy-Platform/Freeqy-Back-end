using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;

namespace Freeqy.Domain.Files;

public enum ResourceKind
{
    /// <summary>A link to somewhere else (GitHub, Figma, Drive...).</summary>
    Link = 1,

    /// <summary>A file uploaded to storage.</summary>
    File = 2
}

public sealed record ProjectResourceAdded(Guid ResourceId, Guid ProjectId, Guid AddedById, ResourceKind Kind, string Title) : IDomainEvent;

public sealed record ProjectResourceDeleted(Guid ResourceId, Guid ProjectId, Guid DeletedById, ResourceKind Kind, string Title) : IDomainEvent;

/// <summary>
/// A link or a file shared in a project. Rules:
/// <list type="bullet">
/// <item>Any project member adds one; the person who added it (while a member) or a project manager edits or deletes it.</item>
/// <item>Members and supervisors read them. Archived or Completed projects make them read-only.</item>
/// <item>At most <see cref="MaxPerProject"/> per project, and files count toward <see cref="FileLimits.MaxProjectBytes"/>.</item>
/// </list>
/// Deleting is a hard delete; the handler then deletes the stored file.
/// </summary>
public sealed class ProjectResource : Entity, IAuditable
{
    public const int TitleMaxLength = 200;
    public const int DescriptionMaxLength = 1000;
    public const int UrlMaxLength = 2000;

    /// <summary>Links and files. Checked by the handler, which counts them.</summary>
    public const int MaxPerProject = 100;

    private ProjectResource() { }

    public Guid ProjectId { get; private set; }
    public ResourceKind Kind { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? Description { get; private set; }

    /// <summary>Set for links.</summary>
    public string? Url { get; private set; }

    /// <summary>The file's fields are set for files.</summary>
    public string? StorageKey { get; private set; }
    public string? FileName { get; private set; }
    public string? ContentType { get; private set; }
    public long? SizeBytes { get; private set; }

    public Guid CreatedById { get; private set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    /// <summary>
    /// Null when <paramref name="actorId"/> may add a resource of <paramref name="newBytes"/> (0 for a link).
    /// Handlers call it before uploading, so a refused file is never stored.
    /// </summary>
    public static Error? CheckCanAdd(BoardScope scope, Guid actorId, int resourceCount, long usedBytes, long newBytes) =>
        scope.CanChange(actorId)
        ?? (resourceCount >= MaxPerProject ? ResourceErrors.TooMany : null)
        ?? FileLimits.CheckQuota(usedBytes, newBytes, FileLimits.MaxProjectBytes, FileErrors.ProjectStorageFull);

    public static Result<ProjectResource> AddLink(BoardScope scope, Guid actorId, string title, string? description, string url, int resourceCount)
    {
        if (CheckCanAdd(scope, actorId, resourceCount, 0, 0) is { } denied)
            return denied;

        var resource = new ProjectResource { ProjectId = scope.ProjectId, Kind = ResourceKind.Link, CreatedById = actorId, Url = url.Trim() };
        resource.SetText(title, description);
        resource.Raise(new ProjectResourceAdded(resource.Id, resource.ProjectId, actorId, resource.Kind, resource.Title));
        return resource;
    }

    /// <param name="title">Defaults to the file name.</param>
    public static Result<ProjectResource> AddFile(
        BoardScope scope, Guid actorId, string? title, string? description, UploadedFile file, int resourceCount, long usedBytes)
    {
        if (CheckCanAdd(scope, actorId, resourceCount, usedBytes, file.SizeBytes) is { } denied)
            return denied;

        var resource = new ProjectResource
        {
            ProjectId = scope.ProjectId,
            Kind = ResourceKind.File,
            CreatedById = actorId,
            StorageKey = file.StorageKey,
            FileName = file.FileName,
            ContentType = file.ContentType,
            SizeBytes = file.SizeBytes
        };
        resource.SetText(string.IsNullOrWhiteSpace(title) ? file.FileName : title, description);
        resource.Raise(new ProjectResourceAdded(resource.Id, resource.ProjectId, actorId, resource.Kind, resource.Title));
        return resource;
    }

    public bool CanEdit(BoardScope scope, Guid userId) =>
        scope.CanManage(userId) || userId == CreatedById && scope.IsMember(userId);

    /// <param name="url">For links only; null keeps the current link. A file's resource refuses a url.</param>
    public Result Update(BoardScope scope, Guid actorId, string title, string? description, string? url)
    {
        if (CheckCanEdit(scope, actorId) is { } denied)
            return denied;

        if (url is not null && Kind != ResourceKind.Link)
            return ResourceErrors.NotALink;

        SetText(title, description);
        if (url is not null)
            Url = url.Trim();
        return Result.Success();
    }

    /// <summary>The handler removes the row (hard delete); the event still goes out once it's saved.</summary>
    public Result Delete(BoardScope scope, Guid actorId)
    {
        if (CheckCanEdit(scope, actorId) is { } denied)
            return denied;

        Raise(new ProjectResourceDeleted(Id, ProjectId, actorId, Kind, Title));
        return Result.Success();
    }

    private Error? CheckCanEdit(BoardScope scope, Guid actorId) =>
        !scope.IsMember(actorId) ? TaskErrors.NotAllowed
        : !CanEdit(scope, actorId) ? ResourceErrors.NotAllowed
        : scope.IsReadOnly ? TaskErrors.BoardReadOnly
        : null;

    private void SetText(string title, string? description)
    {
        Title = title.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }
}

public static class ResourceErrors
{
    public static readonly Error NotFound = Error.NotFound("Resource.NotFound", "Resource not found.");
    public static readonly Error NotAllowed = Error.Forbidden("Resource.NotAllowed", "Only the person who added it or a project manager can change it.");
    public static readonly Error TooMany = Error.Conflict("Resource.TooMany", $"A project can have at most {ProjectResource.MaxPerProject} resources.");
    public static readonly Error NotALink = Error.Validation("Resource.NotALink", "Only a link resource has a url.");
}
