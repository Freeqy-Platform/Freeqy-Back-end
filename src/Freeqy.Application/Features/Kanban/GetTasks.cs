using FluentValidation;
using Freeqy.Application.Abstractions.Authentication;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Abstractions.Messaging;
using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Kanban;

// ---------- Board ----------

/// <summary>
/// A project's board for its members: the labels and the four columns, cards in board order. Open columns are
/// complete; Done shows its first <see cref="KanbanQueries.DoneColumnLimit"/> cards. Optional filters by assignee and label.
/// </summary>
public sealed record GetBoardQuery(Guid ProjectId, Guid? AssigneeId = null, Guid? LabelId = null) : IQuery<BoardResponse>;

public sealed class GetBoardQueryHandler(IApplicationDbContext db, ICurrentUser currentUser) : IQueryHandler<GetBoardQuery, BoardResponse>
{
    public async ValueTask<Result<BoardResponse>> Handle(GetBoardQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(query.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var rows = await db.TaskItems
            .Where(t => t.ProjectId == query.ProjectId)
            .Filter(null, query.AssigneeId, query.LabelId, null)
            .OrderBy(t => t.Position).ThenBy(t => t.CreatedAt)
            .Select(t => new { t.Id, t.Status })
            .ToListAsync(cancellationToken);

        var columns = Enum.GetValues<TaskItemStatus>()
            .Select(status =>
            {
                var ids = rows.Where(r => r.Status == status).Select(r => r.Id).ToList();
                return (Status: status, Ids: status == TaskItemStatus.Done ? ids.Take(KanbanQueries.DoneColumnLimit).ToList() : ids, Total: ids.Count);
            })
            .ToList();

        var cards = (await db.LoadCardsAsync(columns.SelectMany(c => c.Ids).ToList(), cancellationToken)).ToDictionary(c => c.Id);
        var labels = await db.TaskLabels
            .Where(l => l.ProjectId == query.ProjectId)
            .OrderBy(l => l.Name)
            .Select(l => new TaskLabelResponse(l.Id, l.Name, l.Color))
            .ToListAsync(cancellationToken);

        return new BoardResponse(
            query.ProjectId,
            board.Scope.IsReadOnly,
            board.Scope.CanManage(userId),
            labels,
            columns.Select(c => new BoardColumnResponse(c.Status, c.Ids.Where(cards.ContainsKey).Select(id => cards[id]).ToList(), c.Total)).ToList());
    }
}

// ---------- Task list ----------

/// <summary>
/// A project's tasks as a paged list, by column then board order. Filters: status, assignee, label, and
/// <paramref name="Search"/> (contained in the title).
/// </summary>
public sealed record ListTasksQuery(
    Guid ProjectId,
    TaskItemStatus? Status = null,
    Guid? AssigneeId = null,
    Guid? LabelId = null,
    string? Search = null,
    int Page = 1,
    int PageSize = Paging.DefaultPageSize,
    Guid? MilestoneId = null) : IQuery<PagedResponse<TaskCardResponse>>;

internal sealed class ListTasksQueryValidator : AbstractValidator<ListTasksQuery>
{
    public ListTasksQueryValidator()
    {
        this.ValidPaging(x => x.Page, x => x.PageSize);
        RuleFor(x => x.Status).IsInEnum();
        RuleFor(x => x.Search).MaximumLength(TaskItem.TitleMaxLength);
    }
}

public sealed class ListTasksQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListTasksQuery, PagedResponse<TaskCardResponse>>
{
    public async ValueTask<Result<PagedResponse<TaskCardResponse>>> Handle(ListTasksQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        var board = await db.LoadBoardAsync(query.ProjectId, userId, cancellationToken);
        if (board is null)
            return ProjectErrors.NotFound;

        if (board.Guard(userId, ProjectErrors.NotFound) is { } denied)
            return denied;

        var tasks = db.TaskItems
            .Where(t => t.ProjectId == query.ProjectId)
            .Filter(query.Status, query.AssigneeId, query.LabelId, query.Search, query.MilestoneId)
            .OrderBy(t => t.Status).ThenBy(t => t.Position).ThenBy(t => t.CreatedAt);

        return await tasks.ToCardPageAsync(db, query.Page, query.PageSize, cancellationToken);
    }
}

// ---------- My tasks ----------

/// <summary>
/// Tasks assigned to the caller in live projects, soonest due first (no due date last). Done ones only with
/// <paramref name="IncludeDone"/>.
/// </summary>
public sealed record ListMyTasksQuery(bool IncludeDone = false, int Page = 1, int PageSize = Paging.DefaultPageSize)
    : IQuery<PagedResponse<TaskCardResponse>>;

internal sealed class ListMyTasksQueryValidator : AbstractValidator<ListMyTasksQuery>
{
    public ListMyTasksQueryValidator() => this.ValidPaging(x => x.Page, x => x.PageSize);
}

public sealed class ListMyTasksQueryHandler(IApplicationDbContext db, ICurrentUser currentUser)
    : IQueryHandler<ListMyTasksQuery, PagedResponse<TaskCardResponse>>
{
    public async ValueTask<Result<PagedResponse<TaskCardResponse>>> Handle(ListMyTasksQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        // Leaving a project unassigns the user, so assignments only exist where they are members
        var tasks = db.TaskItems
            .Where(t => t.Assignees.Any(a => a.UserId == userId))
            .Where(t => db.Projects.Any(p => p.Id == t.ProjectId));
        if (!query.IncludeDone)
            tasks = tasks.Where(t => t.Status != TaskItemStatus.Done);

        return await tasks
            .OrderBy(t => t.DueDate == null).ThenBy(t => t.DueDate).ThenBy(t => t.CreatedAt)
            .ToCardPageAsync(db, query.Page, query.PageSize, cancellationToken);
    }
}

// ---------- One task ----------

public sealed record GetTaskQuery(Guid TaskId) : IQuery<TaskDetailsResponse>;

public sealed class GetTaskQueryHandler(IApplicationDbContext db, ICurrentUser currentUser) : IQueryHandler<GetTaskQuery, TaskDetailsResponse>
{
    public async ValueTask<Result<TaskDetailsResponse>> Handle(GetTaskQuery query, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;
        if (await db.LoadTaskAsync(query.TaskId, userId, cancellationToken) is not ({ } task, { } board))
            return TaskErrors.NotFound;

        if (board.Guard(userId, TaskErrors.NotFound) is { } denied)
            return denied;

        return await db.ToDetailsAsync(task, board.Scope, userId, cancellationToken);
    }
}

// ---------- Hub access ----------

/// <summary>Whether <paramref name="UserId"/> may watch the project's board (members and supervisors). Used by the board hub.</summary>
public sealed record CanViewBoardQuery(Guid ProjectId, Guid UserId) : IQuery<bool>;

public sealed class CanViewBoardQueryHandler(IApplicationDbContext db) : IQueryHandler<CanViewBoardQuery, bool>
{
    public async ValueTask<Result<bool>> Handle(CanViewBoardQuery query, CancellationToken cancellationToken)
    {
        var board = await db.LoadBoardAsync(query.ProjectId, query.UserId, cancellationToken);
        return board is not null && board.Scope.CanRead(query.UserId);
    }
}

internal static class TaskPages
{
    public static async Task<PagedResponse<TaskCardResponse>> ToCardPageAsync(
        this IQueryable<TaskItem> tasks, IApplicationDbContext db, int page, int pageSize, CancellationToken cancellationToken)
    {
        var total = await tasks.CountAsync(cancellationToken);
        var ids = await tasks.Skip((page - 1) * pageSize).Take(pageSize).Select(t => t.Id).ToListAsync(cancellationToken);
        return new PagedResponse<TaskCardResponse>(await db.LoadCardsAsync(ids, cancellationToken), page, pageSize, total);
    }
}
