using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Kanban;
using Freeqy.Domain.Common;
using Freeqy.Domain.Files;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Files;

/// <param name="Url">Set for links.</param>
/// <param name="File">Set for files, with a signed download link.</param>
/// <param name="CanEdit">The caller added it (and is a member) or manages the project, and the project isn't read-only.</param>
public sealed record ProjectResourceResponse(
    Guid Id,
    Guid ProjectId,
    ResourceKind Kind,
    string Title,
    string? Description,
    string? Url,
    FileDownloadResponse? File,
    TaskUserResponse CreatedBy,
    bool CanEdit,
    DateTime CreatedAt,
    DateTime? UpdatedAt);

/// <param name="UsedBytes">All the project's stored files (resources, task attachments, channel attachments).</param>
/// <param name="CanAdd">The caller is a member and the project isn't read-only.</param>
public sealed record ProjectResourcesResponse(
    IReadOnlyList<ProjectResourceResponse> Items, int ResourceCount, int MaxResources, long UsedBytes, long MaxBytes, bool CanAdd);

// ---------- Queries ----------

/// <summary>The project's links and files, newest first. Members and supervisors.</summary>
public sealed record ListProjectResourcesQuery(Guid ProjectId, ResourceKind? Kind = null) : IQuery<ProjectResourcesResponse>;

public sealed class ListProjectResourcesQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, IFileStorage storage, TimeProvider timeProvider)
    : IQueryHandler<ListProjectResourcesQuery, ProjectResourcesResponse>
{
    public async ValueTask<Result<ProjectResourcesResponse>> Handle(ListProjectResourcesQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(query.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var all = db.ProjectResources.AsNoTracking().Where(r => r.ProjectId == query.ProjectId);
        var resources = await (query.Kind is { } kind ? all.Where(r => r.Kind == kind) : all)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        var items = await db.ToResponsesAsync(resources, board, userId, storage, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        return new ProjectResourcesResponse(
            items,
            await all.CountAsync(cancellationToken),
            ProjectResource.MaxPerProject,
            await db.ProjectStorageUsedAsync(query.ProjectId, cancellationToken),
            FileLimits.MaxProjectBytes,
            board.Scope.CanChange(userId) is null);
    }
}

public sealed record GetProjectResourceQuery(Guid ResourceId) : IQuery<ProjectResourceResponse>;

public sealed class GetProjectResourceQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, IFileStorage storage, TimeProvider timeProvider)
    : IQueryHandler<GetProjectResourceQuery, ProjectResourceResponse>
{
    public async ValueTask<Result<ProjectResourceResponse>> Handle(GetProjectResourceQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadResourceAsync(query.ResourceId, userId, cancellationToken) is not ({ } resource, { } board))
            return ResourceErrors.NotFound;

        if (board.Guard(userId, ResourceErrors.NotFound) is { } denied)
            return denied;

        return (await db.ToResponsesAsync([resource], board, userId, storage, timeProvider.GetUtcNow().UtcDateTime, cancellationToken))[0];
    }
}

// ---------- Add ----------

/// <summary>Any member adds a link (http or https).</summary>
public sealed record AddLinkResourceCommand(Guid ProjectId, string Title, string? Description, string Url) : ICommand<Guid>;

internal sealed class AddLinkResourceCommandValidator : AbstractValidator<AddLinkResourceCommand>
{
    public AddLinkResourceCommandValidator()
    {
        RuleFor(x => x.Title).ResourceTitle();
        RuleFor(x => x.Description).MaximumLength(ProjectResource.DescriptionMaxLength);
        RuleFor(x => x.Url).NotEmpty().ResourceUrl();
    }
}

public sealed class AddLinkResourceCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<AddLinkResourceCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(AddLinkResourceCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(command.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var count = await db.ProjectResources.CountAsync(r => r.ProjectId == command.ProjectId, cancellationToken);
        var added = ProjectResource.AddLink(board.Scope, userId, command.Title, command.Description, command.Url, count);
        if (added.IsFailure)
            return added.Error;

        db.ProjectResources.Add(added.Value);
        await db.SaveChangesAsync(cancellationToken);
        return added.Value.Id;
    }
}

/// <summary>Any member uploads a file (see <see cref="AttachmentFiles"/>). The title defaults to the file name.</summary>
public sealed record UploadResourceFileCommand(Guid ProjectId, FileUpload File, string? Title = null, string? Description = null) : ICommand<Guid>;

internal sealed class UploadResourceFileCommandValidator : AbstractValidator<UploadResourceFileCommand>
{
    public UploadResourceFileCommandValidator()
    {
        RuleFor(x => x.File).ValidUpload();
        RuleFor(x => x.Title).MaximumLength(ProjectResource.TitleMaxLength);
        RuleFor(x => x.Description).MaximumLength(ProjectResource.DescriptionMaxLength);
    }
}

public sealed class UploadResourceFileCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage storage,
    ILogger<UploadResourceFileCommandHandler> logger) : ICommandHandler<UploadResourceFileCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(UploadResourceFileCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(command.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        // Everything that can refuse the file is checked before it's stored
        var count = await db.ProjectResources.CountAsync(r => r.ProjectId == command.ProjectId, cancellationToken);
        var used = await db.ProjectStorageUsedAsync(command.ProjectId, cancellationToken);
        if (ProjectResource.CheckCanAdd(board.Scope, userId, count, used, command.File.Length) is { } refused)
            return refused;

        var checkedFiles = await FileUploads.CheckAsync([command.File], cancellationToken);
        if (checkedFiles.IsFailure)
            return checkedFiles.Error;

        var stored = await storage.StoreAsync(checkedFiles.Value, $"projects/{command.ProjectId}/resources", logger, cancellationToken);
        var added = ProjectResource.AddFile(board.Scope, userId, command.Title, command.Description, stored[0], count, used);
        if (added.IsFailure)
        {
            await storage.DeleteQuietlyAsync([stored[0].StorageKey], logger, CancellationToken.None);
            return added.Error;
        }

        db.ProjectResources.Add(added.Value);
        await db.SaveOrDiscardAsync(storage, stored, logger, cancellationToken);
        return added.Value.Id;
    }
}

// ---------- Update / delete ----------

/// <summary>The person who added it or a manager. <paramref name="Url"/> is for links only; null keeps the link.</summary>
public sealed record UpdateResourceCommand(Guid ResourceId, string Title, string? Description, string? Url = null) : ICommand;

internal sealed class UpdateResourceCommandValidator : AbstractValidator<UpdateResourceCommand>
{
    public UpdateResourceCommandValidator()
    {
        RuleFor(x => x.Title).ResourceTitle();
        RuleFor(x => x.Description).MaximumLength(ProjectResource.DescriptionMaxLength);
        RuleFor(x => x.Url!).ResourceUrl().When(x => x.Url is not null);
    }
}

public sealed class UpdateResourceCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<UpdateResourceCommand>
{
    public async ValueTask<Result> Handle(UpdateResourceCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadResourceAsync(command.ResourceId, userId, cancellationToken, tracked: true) is not ({ } resource, { } board))
            return ResourceErrors.NotFound;

        if (board.Guard(userId, ResourceErrors.NotFound) is { } denied)
            return denied;

        var updated = resource.Update(board.Scope, userId, command.Title, command.Description, command.Url);
        if (updated.IsFailure)
            return updated;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>The person who added it or a manager. A file is deleted from storage too.</summary>
public sealed record DeleteResourceCommand(Guid ResourceId) : ICommand;

public sealed class DeleteResourceCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage storage,
    ILogger<DeleteResourceCommandHandler> logger) : ICommandHandler<DeleteResourceCommand>
{
    public async ValueTask<Result> Handle(DeleteResourceCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadResourceAsync(command.ResourceId, userId, cancellationToken, tracked: true) is not ({ } resource, { } board))
            return ResourceErrors.NotFound;

        if (board.Guard(userId, ResourceErrors.NotFound) is { } denied)
            return denied;

        var deleted = resource.Delete(board.Scope, userId);
        if (deleted.IsFailure)
            return deleted;

        db.ProjectResources.Remove(resource);
        await db.SaveChangesAsync(cancellationToken);
        await storage.DeleteQuietlyAsync([resource.StorageKey], logger, cancellationToken);
        return Result.Success();
    }
}

// ---------- Shared ----------

internal static class ResourceQueries
{
    /// <summary>A resource of a live project, plus its board. Null (not found) when either is missing.</summary>
    public static async Task<(ProjectResource Resource, BoardHost Board)?> LoadResourceAsync(
        this IApplicationDbContext db, Guid resourceId, Guid userId, CancellationToken cancellationToken, bool tracked = false)
    {
        var resources = tracked ? db.ProjectResources : db.ProjectResources.AsNoTracking();
        var resource = await resources.FirstOrDefaultAsync(r => r.Id == resourceId, cancellationToken);
        if (resource is null)
            return null;

        var board = await db.LoadBoardAsync(resource.ProjectId, userId, cancellationToken);
        return board is null ? null : (resource, board);
    }

    public static async Task<List<ProjectResourceResponse>> ToResponsesAsync(
        this IApplicationDbContext db,
        IReadOnlyList<ProjectResource> resources,
        BoardHost board,
        Guid userId,
        IFileStorage storage,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var creatorIds = resources.Select(r => r.CreatedById).Distinct().ToList();
        var creators = await db.UserResponses(creatorIds).ToDictionaryAsync(u => u.UserId, cancellationToken);

        return resources.Select(r => new ProjectResourceResponse(
            r.Id,
            r.ProjectId,
            r.Kind,
            r.Title,
            r.Description,
            r.Url,
            r.Kind == ResourceKind.File ? storage.Sign(r.StorageKey!, r.FileName!, r.ContentType!, r.SizeBytes ?? 0, now) : null,
            creators[r.CreatedById],
            r.CanEdit(board.Scope, userId) && !board.Scope.IsReadOnly,
            r.CreatedAt,
            r.UpdatedAt)).ToList();
    }

    public static IRuleBuilderOptions<T, string> ResourceTitle<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .Must(t => t.Trim().Length is > 0 and <= ProjectResource.TitleMaxLength)
            .WithMessage($"Title must be 1 to {ProjectResource.TitleMaxLength} characters.");

    public static IRuleBuilderOptions<T, string> ResourceUrl<T>(this IRuleBuilder<T, string> rule) =>
        rule.MaximumLength(ProjectResource.UrlMaxLength)
            .Must(u => Uri.TryCreate(u.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            .WithMessage("Url must be an http or https link.");
}
