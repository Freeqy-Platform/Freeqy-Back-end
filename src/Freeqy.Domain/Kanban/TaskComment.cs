using System.Text.RegularExpressions;
using Freeqy.Domain.Common;

namespace Freeqy.Domain.Kanban;

/// <param name="AssigneeIds">The task's assignees when the comment was posted.</param>
/// <param name="MentionedIds">Project members mentioned with @username (on an edit, only the newly mentioned).</param>
public sealed record TaskCommentPosted(
    Guid CommentId, Guid TaskId, Guid ProjectId, Guid AuthorId, IReadOnlyList<Guid> AssigneeIds, IReadOnlyList<Guid> MentionedIds) : IDomainEvent;

/// <param name="NewlyMentionedIds">Members mentioned by the edit who weren't mentioned before.</param>
public sealed record TaskCommentEdited(Guid CommentId, Guid TaskId, Guid ProjectId, Guid AuthorId, IReadOnlyList<Guid> NewlyMentionedIds) : IDomainEvent;

public sealed record TaskCommentDeleted(Guid CommentId, Guid TaskId, Guid ProjectId, Guid DeletedById) : IDomainEvent;

/// <summary>
/// A comment on a task. Any project member comments; the author edits; the author or a project manager deletes
/// (hard delete). @username mentions of project members are notified.
/// </summary>
public sealed partial class TaskComment : Entity, IAuditable
{
    public const int ContentMaxLength = 2000;

    private TaskComment() { }

    public Guid TaskId { get; private set; }
    public Guid AuthorId { get; private set; }
    public string Content { get; private set; } = string.Empty;
    public DateTime? EditedAt { get; private set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    /// <summary>
    /// <paramref name="mentioned"/>: the project members the content mentions (resolved from <see cref="MentionedUserNames"/>).
    /// </summary>
    public static Result<TaskComment> Post(BoardScope scope, TaskItem task, Guid authorId, string content, IReadOnlyCollection<Guid> mentioned)
    {
        if (scope.CanChange(authorId) is { } denied)
            return denied;

        var comment = new TaskComment { TaskId = task.Id, AuthorId = authorId, Content = content.Trim() };
        comment.Raise(new TaskCommentPosted(
            comment.Id, task.Id, task.ProjectId, authorId,
            task.Assignees.Select(a => a.UserId).ToList(),
            mentioned.Where(scope.IsMember).Distinct().ToList()));
        return comment;
    }

    /// <param name="previouslyMentioned">Members the old content mentioned; they aren't notified again.</param>
    public Result Edit(BoardScope scope, Guid actorId, string content, IReadOnlyCollection<Guid> mentioned, IReadOnlyCollection<Guid> previouslyMentioned, DateTime now)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        if (actorId != AuthorId)
            return TaskCommentErrors.NotAuthor;

        Content = content.Trim();
        EditedAt = now;
        var projectId = scope.ProjectId;
        Raise(new TaskCommentEdited(Id, TaskId, projectId, actorId,
            mentioned.Where(scope.IsMember).Except(previouslyMentioned).Distinct().ToList()));
        return Result.Success();
    }

    public Result Delete(BoardScope scope, Guid actorId)
    {
        if (!scope.IsMember(actorId))
            return TaskErrors.NotAllowed;

        if (actorId != AuthorId && !scope.CanManage(actorId))
            return TaskCommentErrors.CannotDelete;

        if (scope.IsReadOnly)
            return TaskErrors.BoardReadOnly;

        Raise(new TaskCommentDeleted(Id, TaskId, scope.ProjectId, actorId));
        return Result.Success();
    }

    /// <summary>The distinct user names written as @username (letters, digits, '.', '_' and '-'), case-insensitive.</summary>
    public static IReadOnlyList<string> MentionedUserNames(string content) =>
        MentionPattern().Matches(content)
            .Select(m => m.Groups[1].Value.TrimEnd('.', '-'))
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // Not preceded by a word character, so emails (a@b.com) aren't mentions
    [GeneratedRegex(@"(?<![\w@])@([A-Za-z0-9._-]{1,64})")]
    private static partial Regex MentionPattern();
}

public static class TaskCommentErrors
{
    public static readonly Error NotFound = Error.NotFound("TaskComment.NotFound", "Comment not found.");
    public static readonly Error NotAuthor = Error.Forbidden("TaskComment.NotAuthor", "Only the author can edit a comment.");
    public static readonly Error CannotDelete = Error.Forbidden("TaskComment.CannotDelete", "Only the author or a project manager can delete a comment.");
}
