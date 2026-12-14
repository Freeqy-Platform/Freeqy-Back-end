using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;

namespace Freeqy.Domain.Files;

/// <summary>
/// A file attached to a task. Any project member attaches one; the uploader (while a member) or a project manager
/// deletes it. Members and supervisors download them. Files count toward the project's storage. Deleting the task
/// deletes its attachments.
/// </summary>
public sealed class TaskAttachment : Entity
{
    public const int MaxPerTask = 20;

    private TaskAttachment() { }

    public Guid TaskId { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid UploadedById { get; private set; }
    public string StorageKey { get; private set; } = string.Empty;
    public string FileName { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = string.Empty;
    public long SizeBytes { get; private set; }
    public DateTime CreatedAt { get; private set; }

    /// <summary>Null when <paramref name="actorId"/> may attach <paramref name="newBytes"/> to a task with <paramref name="countOnTask"/> files.</summary>
    public static Error? CheckCanAdd(BoardScope scope, Guid actorId, int countOnTask, long usedBytes, long newBytes) =>
        scope.CanChange(actorId)
        ?? (countOnTask >= MaxPerTask ? AttachmentErrors.TooManyOnTask : null)
        ?? FileLimits.CheckQuota(usedBytes, newBytes, FileLimits.MaxProjectBytes, FileErrors.ProjectStorageFull);

    public static Result<TaskAttachment> Add(
        BoardScope scope, Guid actorId, TaskItem task, UploadedFile file, int countOnTask, long usedBytes, DateTime now)
    {
        if (task.ProjectId != scope.ProjectId)
            throw new ArgumentException("The task belongs to another project.", nameof(task));

        if (CheckCanAdd(scope, actorId, countOnTask, usedBytes, file.SizeBytes) is { } denied)
            return denied;

        return new TaskAttachment
        {
            TaskId = task.Id,
            ProjectId = task.ProjectId,
            UploadedById = actorId,
            StorageKey = file.StorageKey,
            FileName = file.FileName,
            ContentType = file.ContentType,
            SizeBytes = file.SizeBytes,
            CreatedAt = now
        };
    }

    public bool CanDelete(BoardScope scope, Guid userId) =>
        scope.CanManage(userId) || userId == UploadedById && scope.IsMember(userId);

    public Result Delete(BoardScope scope, Guid actorId) =>
        !scope.IsMember(actorId) ? TaskErrors.NotAllowed
        : !CanDelete(scope, actorId) ? AttachmentErrors.CannotDelete
        : scope.IsReadOnly ? TaskErrors.BoardReadOnly
        : Result.Success();
}

public static class AttachmentErrors
{
    public static readonly Error NotFound = Error.NotFound("Attachment.NotFound", "Attachment not found.");
    public static readonly Error CannotDelete = Error.Forbidden("Attachment.CannotDelete", "Only the uploader or a project manager can delete this file.");
    public static readonly Error TooManyOnTask = Error.Conflict("Attachment.TooManyOnTask", $"A task can have at most {TaskAttachment.MaxPerTask} files.");
}
