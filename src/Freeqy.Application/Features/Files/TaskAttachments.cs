using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Application.Features.Kanban;
using Freeqy.Domain.Common;
using Freeqy.Domain.Files;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeqy.Application.Features.Files;

/// <param name="CanDelete">The caller uploaded it (and is a member) or manages the project, and the project isn't read-only.</param>
public sealed record TaskAttachmentResponse(Guid Id, Guid TaskId, FileDownloadResponse File, TaskUserResponse UploadedBy, bool CanDelete, DateTime CreatedAt);

/// <summary>A task's files, newest first. Members and supervisors.</summary>
public sealed record ListTaskAttachmentsQuery(Guid TaskId) : IQuery<IReadOnlyList<TaskAttachmentResponse>>;

public sealed class ListTaskAttachmentsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser, IFileStorage storage, TimeProvider timeProvider)
    : IQueryHandler<ListTaskAttachmentsQuery, IReadOnlyList<TaskAttachmentResponse>>
{
    public async ValueTask<Result<IReadOnlyList<TaskAttachmentResponse>>> Handle(ListTaskAttachmentsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadTaskAsync(query.TaskId, userId, cancellationToken, withChildren: false) is not ({ } task, { } board))
            return TaskErrors.NotFound;

        if (board.Guard(userId, TaskErrors.NotFound) is { } denied)
            return denied;

        var attachments = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.TaskId == task.Id)
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(cancellationToken);

        var uploaderIds = attachments.Select(a => a.UploadedById).Distinct().ToList();
        var uploaders = await db.UserResponses(uploaderIds).ToDictionaryAsync(u => u.UserId, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        return attachments.Select(a => new TaskAttachmentResponse(
            a.Id,
            a.TaskId,
            storage.Sign(a.StorageKey, a.FileName, a.ContentType, a.SizeBytes, now),
            uploaders[a.UploadedById],
            a.CanDelete(board.Scope, userId) && !board.Scope.IsReadOnly,
            DateTime.SpecifyKind(a.CreatedAt, DateTimeKind.Utc))).ToList();
    }
}

/// <summary>Any member attaches a file (up to 20 per task).</summary>
public sealed record UploadTaskAttachmentCommand(Guid TaskId, FileUpload File) : ICommand<Guid>;

internal sealed class UploadTaskAttachmentCommandValidator : AbstractValidator<UploadTaskAttachmentCommand>
{
    public UploadTaskAttachmentCommandValidator() => RuleFor(x => x.File).ValidUpload();
}

public sealed class UploadTaskAttachmentCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage storage,
    TimeProvider timeProvider,
    ILogger<UploadTaskAttachmentCommandHandler> logger) : ICommandHandler<UploadTaskAttachmentCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(UploadTaskAttachmentCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadTaskAsync(command.TaskId, userId, cancellationToken, withChildren: false) is not ({ } task, { } board))
            return TaskErrors.NotFound;

        if (board.Guard(userId, TaskErrors.NotFound) is { } denied)
            return denied;

        var count = await db.TaskAttachments.CountAsync(a => a.TaskId == task.Id, cancellationToken);
        var used = await db.ProjectStorageUsedAsync(task.ProjectId, cancellationToken);
        if (TaskAttachment.CheckCanAdd(board.Scope, userId, count, used, command.File.Length) is { } refused)
            return refused;

        var checkedFiles = await FileUploads.CheckAsync([command.File], cancellationToken);
        if (checkedFiles.IsFailure)
            return checkedFiles.Error;

        var stored = await storage.StoreAsync(checkedFiles.Value, $"projects/{task.ProjectId}/tasks/{task.Id}", logger, cancellationToken);
        var added = TaskAttachment.Add(board.Scope, userId, task, stored[0], count, used, timeProvider.GetUtcNow().UtcDateTime);
        if (added.IsFailure)
        {
            await storage.DeleteQuietlyAsync([stored[0].StorageKey], logger, CancellationToken.None);
            return added.Error;
        }

        db.TaskAttachments.Add(added.Value);
        await db.SaveOrDiscardAsync(storage, stored, logger, cancellationToken);
        return added.Value.Id;
    }
}

/// <summary>The uploader or a manager. The file is deleted from storage too.</summary>
public sealed record DeleteTaskAttachmentCommand(Guid TaskId, Guid AttachmentId) : ICommand;

public sealed class DeleteTaskAttachmentCommandHandler(
    IApplicationDbContext db,
    ICurrentUser currentUser,
    IFileStorage storage,
    ILogger<DeleteTaskAttachmentCommandHandler> logger) : ICommandHandler<DeleteTaskAttachmentCommand>
{
    public async ValueTask<Result> Handle(DeleteTaskAttachmentCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadTaskAsync(command.TaskId, userId, cancellationToken, withChildren: false) is not ({ } task, { } board))
            return TaskErrors.NotFound;

        if (board.Guard(userId, TaskErrors.NotFound) is { } denied)
            return denied;

        var attachment = await db.TaskAttachments.FirstOrDefaultAsync(a => a.Id == command.AttachmentId && a.TaskId == task.Id, cancellationToken);
        if (attachment is null)
            return AttachmentErrors.NotFound;

        var deleted = attachment.Delete(board.Scope, userId);
        if (deleted.IsFailure)
            return deleted;

        db.TaskAttachments.Remove(attachment);
        await db.SaveChangesAsync(cancellationToken);
        await storage.DeleteQuietlyAsync([attachment.StorageKey], logger, cancellationToken);
        return Result.Success();
    }
}

/// <summary>
/// Deleting a task deletes its attachments; deleting a project deletes all its files (resources, task attachments and
/// attachments in its channels; the archived channels keep the messages). Rows go first, then the stored files.
/// Failures are logged, not thrown: the deletion is already committed.
/// </summary>
public sealed class FileCleanupHandler(IApplicationDbContext db, IFileStorage storage, ILogger<FileCleanupHandler> logger) :
    Mediator.INotificationHandler<TaskDeleted>,
    Mediator.INotificationHandler<ProjectDeleted>
{
    public async ValueTask Handle(TaskDeleted notification, CancellationToken cancellationToken)
    {
        try
        {
            var attachments = await db.TaskAttachments.Where(a => a.TaskId == notification.TaskId).ToListAsync(cancellationToken);
            if (attachments.Count == 0)
                return;

            db.TaskAttachments.RemoveRange(attachments);
            await db.SaveChangesAsync(cancellationToken);
            await storage.DeleteQuietlyAsync(attachments.Select(a => a.StorageKey), logger, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Deleting the files of task {TaskId} failed", notification.TaskId);
        }
    }

    public async ValueTask Handle(ProjectDeleted notification, CancellationToken cancellationToken)
    {
        try
        {
            var projectId = notification.ProjectId;
            var resources = await db.ProjectResources.Where(r => r.ProjectId == projectId).ToListAsync(cancellationToken);
            var taskFiles = await db.TaskAttachments.Where(a => a.ProjectId == projectId).ToListAsync(cancellationToken);
            var messageFiles = await db.MessageAttachments.Where(a => a.ProjectId == projectId).ToListAsync(cancellationToken);
            if (resources.Count + taskFiles.Count + messageFiles.Count == 0)
                return;

            db.ProjectResources.RemoveRange(resources);
            db.TaskAttachments.RemoveRange(taskFiles);
            db.MessageAttachments.RemoveRange(messageFiles);
            await db.SaveChangesAsync(cancellationToken);

            var keys = resources.Select(r => r.StorageKey)
                .Concat(taskFiles.Select(a => a.StorageKey))
                .Concat(messageFiles.Select(a => a.StorageKey));
            await storage.DeleteQuietlyAsync(keys, logger, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Deleting the files of project {ProjectId} failed", notification.ProjectId);
        }
    }
}
