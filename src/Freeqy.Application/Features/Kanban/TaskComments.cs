using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Kanban;

// ---------- List ----------

/// <summary>A task's comments, oldest first.</summary>
public sealed record ListTaskCommentsQuery(Guid TaskId, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<TaskCommentResponse>>;

internal sealed class ListTaskCommentsQueryValidator : AbstractValidator<ListTaskCommentsQuery>
{
    public ListTaskCommentsQueryValidator() => this.ValidPaging(x => x.Page, x => x.PageSize);
}

public sealed class ListTaskCommentsQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListTaskCommentsQuery, PagedResponse<TaskCommentResponse>>
{
    public async ValueTask<Result<PagedResponse<TaskCommentResponse>>> Handle(ListTaskCommentsQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadTaskAsync(query.TaskId, userId, cancellationToken, withChildren: false) is not ({ } task, { } board))
            return TaskErrors.NotFound;

        if (board.Guard(userId, TaskErrors.NotFound) is { } denied)
            return denied;

        var canManage = board.Scope.CanManage(userId);
        var page = await (
            from c in db.TaskComments
            where c.TaskId == task.Id
            join u in db.Users on c.AuthorId equals u.Id
            orderby c.CreatedAt, c.Id
            select new { c.Id, c.AuthorId, c.Content, c.CreatedAt, c.EditedAt, Author = new TaskUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl) })
            .ToPagedAsync(query.Page, query.PageSize, cancellationToken);

        var items = page.Items
            .Select(c => new TaskCommentResponse(
                c.Id, task.Id, c.Author, c.Content, c.CreatedAt, c.EditedAt,
                CanEdit: c.AuthorId == userId,
                CanDelete: c.AuthorId == userId || canManage))
            .ToList();

        return new PagedResponse<TaskCommentResponse>(items, page.Page, page.PageSize, page.TotalCount);
    }
}

// ---------- Post ----------

/// <summary>Any project member comments. The assignees are notified; members mentioned with @username too.</summary>
public sealed record PostTaskCommentCommand(Guid TaskId, string Content) : ICommand<Guid>;

internal sealed class PostTaskCommentCommandValidator : AbstractValidator<PostTaskCommentCommand>
{
    public PostTaskCommentCommandValidator() => RuleFor(x => x.Content).ValidCommentContent();
}

public sealed class PostTaskCommentCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<PostTaskCommentCommand, Guid>
{
    public async ValueTask<Result<Guid>> Handle(PostTaskCommentCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadTaskAsync(command.TaskId, userId, cancellationToken) is not ({ } task, { } board))
            return TaskErrors.NotFound;

        if (board.Guard(userId, TaskErrors.NotFound) is { } denied)
            return denied;

        var mentioned = await db.MentionedMembersAsync(board.Scope, command.Content, cancellationToken);
        var posted = TaskComment.Post(board.Scope, task, userId, command.Content, mentioned);
        if (posted.IsFailure)
            return posted.Error;

        db.TaskComments.Add(posted.Value);
        await db.SaveChangesAsync(cancellationToken);
        return posted.Value.Id;
    }
}

// ---------- Edit ----------

/// <summary>The author edits their comment. Members newly mentioned by the edit are notified.</summary>
public sealed record EditTaskCommentCommand(Guid TaskId, Guid CommentId, string Content) : ICommand;

internal sealed class EditTaskCommentCommandValidator : AbstractValidator<EditTaskCommentCommand>
{
    public EditTaskCommentCommandValidator() => RuleFor(x => x.Content).ValidCommentContent();
}

public sealed class EditTaskCommentCommandHandler(IApplicationDbContext db, ICurrentUser currentUser, TimeProvider timeProvider)
    : ICommandHandler<EditTaskCommentCommand>
{
    public async ValueTask<Result> Handle(EditTaskCommentCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadCommentAsync(command.TaskId, command.CommentId, userId, cancellationToken) is not ({ } comment, { } board))
            return TaskCommentErrors.NotFound;

        if (board.Guard(userId, TaskCommentErrors.NotFound) is { } denied)
            return denied;

        var before = await db.MentionedMembersAsync(board.Scope, comment.Content, cancellationToken);
        var after = await db.MentionedMembersAsync(board.Scope, command.Content, cancellationToken);
        var edited = comment.Edit(board.Scope, userId, command.Content, after, before, timeProvider.GetUtcNow().UtcDateTime);
        if (edited.IsFailure)
            return edited;

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

// ---------- Delete ----------

/// <summary>The author or a project manager deletes a comment (hard delete).</summary>
public sealed record DeleteTaskCommentCommand(Guid TaskId, Guid CommentId) : ICommand;

public sealed class DeleteTaskCommentCommandHandler(IApplicationDbContext db, ICurrentUser currentUser) : ICommandHandler<DeleteTaskCommentCommand>
{
    public async ValueTask<Result> Handle(DeleteTaskCommentCommand command, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadCommentAsync(command.TaskId, command.CommentId, userId, cancellationToken) is not ({ } comment, { } board))
            return TaskCommentErrors.NotFound;

        if (board.Guard(userId, TaskCommentErrors.NotFound) is { } denied)
            return denied;

        var deleted = comment.Delete(board.Scope, userId);
        if (deleted.IsFailure)
            return deleted;

        db.TaskComments.Remove(comment);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal static class TaskCommentQueries
{
    public static IRuleBuilderOptions<T, string> ValidCommentContent<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty()
            .Must(c => c.Trim().Length <= TaskComment.ContentMaxLength)
            .WithMessage($"Content must be 1 to {TaskComment.ContentMaxLength} characters.");

    /// <summary>A comment of a live task (matching <paramref name="taskId"/>) plus the board. Null when any is missing.</summary>
    public static async Task<(TaskComment Comment, BoardHost Board)?> LoadCommentAsync(
        this IApplicationDbContext db, Guid taskId, Guid commentId, Guid userId, CancellationToken cancellationToken)
    {
        var comment = await db.TaskComments.FirstOrDefaultAsync(c => c.Id == commentId && c.TaskId == taskId, cancellationToken);
        if (comment is null)
            return null;

        return await db.LoadTaskAsync(taskId, userId, cancellationToken, withChildren: false) is ({ }, { } board)
            ? (comment, board)
            : null;
    }
}
