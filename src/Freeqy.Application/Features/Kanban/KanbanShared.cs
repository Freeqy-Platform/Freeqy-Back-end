using FluentValidation;
using Freeqy.Application.Abstractions.Data;
using Freeqy.Application.Features.Activities;
using Freeqy.Application.Features.Projects;
using Freeqy.Domain.Common;
using Freeqy.Domain.Kanban;
using Freeqy.Domain.Projects;
using Microsoft.EntityFrameworkCore;

namespace Freeqy.Application.Features.Kanban;

public sealed record TaskUserResponse(Guid UserId, string UserName, string FirstName, string LastName, string? PhotoUrl);

public sealed record TaskLabelResponse(Guid Id, string Name, string Color);

public sealed record TaskChecklistItemResponse(Guid Id, string Text, bool IsDone, int Position);

/// <summary>A card on the board. <paramref name="Position"/> is the 0-based order inside <paramref name="Status"/>.</summary>
public sealed record TaskCardResponse(
    Guid Id,
    Guid ProjectId,
    string Title,
    TaskItemStatus Status,
    TaskPriority Priority,
    DateTime? DueDate,
    int Position,
    Guid? MilestoneId,
    IReadOnlyList<TaskUserResponse> Assignees,
    IReadOnlyList<TaskLabelResponse> Labels,
    int ChecklistTotal,
    int ChecklistDone,
    int CommentCount,
    int AttachmentCount,
    DateTime? CompletedAt,
    DateTime CreatedAt);

/// <param name="CanDelete">The caller is the creator (and a member) or a project manager.</param>
public sealed record TaskDetailsResponse(
    Guid Id,
    Guid ProjectId,
    string Title,
    string? Description,
    TaskItemStatus Status,
    TaskPriority Priority,
    DateTime? DueDate,
    int Position,
    Guid? MilestoneId,
    TaskUserResponse CreatedBy,
    IReadOnlyList<TaskUserResponse> Assignees,
    IReadOnlyList<TaskLabelResponse> Labels,
    IReadOnlyList<TaskChecklistItemResponse> Checklist,
    int CommentCount,
    int AttachmentCount,
    DateTime? CompletedAt,
    bool CanDelete,
    DateTime CreatedAt,
    DateTime? UpdatedAt);

/// <param name="TotalCount">Tasks in the column matching the filters; the Done column returns only the first
/// <see cref="KanbanQueries.DoneColumnLimit"/> (use the task list for the rest).</param>
public sealed record BoardColumnResponse(TaskItemStatus Status, IReadOnlyList<TaskCardResponse> Tasks, int TotalCount);

/// <param name="IsReadOnly">The project is Archived or Completed.</param>
/// <param name="CanManage">The caller manages labels and deletes any task.</param>
public sealed record BoardResponse(
    Guid ProjectId, bool IsReadOnly, bool CanManage, IReadOnlyList<TaskLabelResponse> Labels, IReadOnlyList<BoardColumnResponse> Columns);

public sealed record TaskCommentResponse(
    Guid Id, Guid TaskId, TaskUserResponse Author, string Content, DateTime CreatedAt, DateTime? EditedAt, bool CanEdit, bool CanDelete);

public sealed class TaskOptions
{
    public const string SectionName = "Tasks";

    /// <summary>The due-date reminder goes out this many hours before the due date.</summary>
    public int ReminderHoursBefore { get; init; } = 24;

    public bool RemindersEnabled { get; init; } = true;
    public int ReminderIntervalMinutes { get; init; } = 5;
}

/// <summary>
/// Pushes board changes to the clients watching a project's board. Implemented with SignalR in the Api project.
/// Best effort: callers log failures, and clients can always reload the board.
/// </summary>
public interface IBoardNotifier
{
    Task TaskUpsertedAsync(TaskCardResponse card, CancellationToken cancellationToken);
    Task TaskMovedAsync(Guid projectId, Guid taskId, TaskItemStatus status, int position, CancellationToken cancellationToken);
    Task TaskDeletedAsync(Guid projectId, Guid taskId, CancellationToken cancellationToken);
    Task TaskCommentsChangedAsync(Guid projectId, Guid taskId, CancellationToken cancellationToken);
    Task LabelsChangedAsync(Guid projectId, CancellationToken cancellationToken);

    /// <summary>The user lost access to the board: their connections leave its group.</summary>
    Task MemberRemovedAsync(Guid projectId, Guid userId, CancellationToken cancellationToken);

    /// <summary>A new activity entry, or a merged one again (same id, updated).</summary>
    Task ActivityAddedAsync(ActivityEntryResponse entry, CancellationToken cancellationToken);
}

/// <summary>What create/update requests carry. <see cref="DueDate"/> takes an offset and is stored in UTC.</summary>
public interface ITaskInput
{
    string Title { get; }
    string? Description { get; }
    TaskPriority Priority { get; }
    DateTimeOffset? DueDate { get; }
}

internal static class TaskInputs
{
    public static TaskDetails ToDetails(this ITaskInput input) =>
        new(input.Title, input.Description, input.Priority, input.DueDate?.UtcDateTime);

    public static void ValidTaskInput<T>(this AbstractValidator<T> validator) where T : ITaskInput
    {
        validator.RuleFor(x => x.Title).NotEmpty()
            .Must(t => t.Trim().Length <= TaskItem.TitleMaxLength)
            .WithMessage($"Title must be 1 to {TaskItem.TitleMaxLength} characters.");
        validator.RuleFor(x => x.Description).MaximumLength(TaskItem.DescriptionMaxLength);
        validator.RuleFor(x => x.Priority).IsInEnum();
    }

    public static IRuleBuilderOptions<T, IReadOnlyCollection<Guid>?> ValidIds<T>(this IRuleBuilder<T, IReadOnlyCollection<Guid>?> rule, int max, string what) =>
        rule.Must(ids => ids is null || ids.Count <= max).WithMessage($"At most {max} {what}.")
            .Must(ids => ids is null || ids.All(id => id != Guid.Empty)).WithMessage($"{what} ids can't be empty.");
}

/// <summary>A loaded project's board scope.</summary>
internal sealed record BoardHost(BoardScope Scope)
{
    /// <summary>
    /// Members and supervisors pass. Outsiders get 403 for public projects and <paramref name="notFound"/> for private
    /// ones, which never reveal that they exist.
    /// </summary>
    public Error? Guard(Guid userId, Error notFound) =>
        Scope.CanRead(userId) ? null : Scope.IsPublic ? TaskErrors.NotAllowed : notFound;
}

internal static class KanbanQueries
{
    public const int DoneColumnLimit = 100;

    public static async Task<BoardHost?> LoadBoardAsync(this IApplicationDbContext db, Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        var access = await db.LoadProjectAsync(projectId, userId, cancellationToken);
        return access is null ? null : new BoardHost(BoardScope.ForProject(access.Project, access.Team));
    }

    /// <summary>
    /// A live task of a live project, plus its board. Null (not found) when either is missing.
    /// <paramref name="withChildren"/> loads assignees, labels and the checklist.
    /// </summary>
    public static async Task<(TaskItem Task, BoardHost Board)?> LoadTaskAsync(
        this IApplicationDbContext db, Guid taskId, Guid userId, CancellationToken cancellationToken, bool withChildren = true)
    {
        IQueryable<TaskItem> tasks = withChildren
            ? db.TaskItems.Include(t => t.Assignees).Include(t => t.Labels).Include(t => t.Checklist)
            : db.TaskItems;
        var task = await tasks.FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken);
        if (task is null)
            return null;

        var board = await db.LoadBoardAsync(task.ProjectId, userId, cancellationToken);
        return board is null ? null : (task, board);
    }

    public static async Task<HashSet<Guid>> LabelIdsAsync(this IApplicationDbContext db, Guid projectId, CancellationToken cancellationToken) =>
        (await db.TaskLabels.Where(l => l.ProjectId == projectId).Select(l => l.Id).ToListAsync(cancellationToken)).ToHashSet();

    public static Task<int> OpenTaskCountAsync(this IApplicationDbContext db, Guid projectId, CancellationToken cancellationToken) =>
        db.TaskItems.CountAsync(t => t.ProjectId == projectId && t.Status != TaskItemStatus.Done, cancellationToken);

    /// <summary>The members of the board among the users named by @mentions in <paramref name="content"/>.</summary>
    public static async Task<List<Guid>> MentionedMembersAsync(
        this IApplicationDbContext db, BoardScope scope, string content, CancellationToken cancellationToken)
    {
        var names = TaskComment.MentionedUserNames(content);
        if (names.Count == 0)
            return [];

        var members = scope.Members.ToList();
        return await db.Users
            .Where(u => members.Contains(u.Id) && names.Contains(u.UserName!))
            .Select(u => u.Id)
            .ToListAsync(cancellationToken);
    }

    public static IQueryable<TaskUserResponse> UserResponses(this IApplicationDbContext db, IReadOnlyCollection<Guid> userIds) =>
        db.Users
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new TaskUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl));

    /// <summary>Cards for <paramref name="taskIds"/>, in that order.</summary>
    public static async Task<List<TaskCardResponse>> LoadCardsAsync(
        this IApplicationDbContext db, IReadOnlyList<Guid> taskIds, CancellationToken cancellationToken)
    {
        if (taskIds.Count == 0)
            return [];

        // One query per child collection: a single query with three Includes multiplies the rows
        var ids = taskIds.ToList();
        var tasks = await db.TaskItems.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync(cancellationToken);

        var assignees = await (
            from a in db.TaskAssignees
            where ids.Contains(a.TaskId)
            join u in db.Users on a.UserId equals u.Id
            select new { a.TaskId, User = new TaskUserResponse(u.Id, u.UserName!, u.FirstName, u.LastName, u.PhotoUrl) })
            .ToListAsync(cancellationToken);

        var labels = await (
            from x in db.TaskItemLabels
            where ids.Contains(x.TaskId)
            join l in db.TaskLabels on x.LabelId equals l.Id
            select new { x.TaskId, Label = new TaskLabelResponse(l.Id, l.Name, l.Color) })
            .ToListAsync(cancellationToken);

        var checklists = await db.TaskChecklistItems
            .Where(i => ids.Contains(i.TaskId))
            .GroupBy(i => i.TaskId)
            .Select(g => new { TaskId = g.Key, Total = g.Count(), Done = g.Count(i => i.IsDone) })
            .ToDictionaryAsync(x => x.TaskId, cancellationToken);

        var comments = await db.TaskComments
            .Where(c => ids.Contains(c.TaskId))
            .GroupBy(c => c.TaskId)
            .Select(g => new { TaskId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TaskId, x => x.Count, cancellationToken);

        var attachments = await db.TaskAttachments
            .Where(a => ids.Contains(a.TaskId))
            .GroupBy(a => a.TaskId)
            .Select(g => new { TaskId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TaskId, x => x.Count, cancellationToken);

        var assigneesOf = assignees.ToLookup(a => a.TaskId, a => a.User);
        var labelsOf = labels.ToLookup(l => l.TaskId, l => l.Label);
        var byId = tasks.ToDictionary(t => t.Id);
        return taskIds.Where(byId.ContainsKey).Select(id =>
        {
            var t = byId[id];
            var checklist = checklists.GetValueOrDefault(id);
            return new TaskCardResponse(
                t.Id,
                t.ProjectId,
                t.Title,
                t.Status,
                t.Priority,
                AsUtc(t.DueDate),
                t.Position,
                t.MilestoneId,
                assigneesOf[id].OrderBy(u => u.FirstName).ThenBy(u => u.LastName).ToList(),
                labelsOf[id].OrderBy(l => l.Name).ToList(),
                checklist?.Total ?? 0,
                checklist?.Done ?? 0,
                comments.GetValueOrDefault(id),
                attachments.GetValueOrDefault(id),
                AsUtc(t.CompletedAt),
                t.CreatedAt);
        }).ToList();
    }

    public static async Task<TaskDetailsResponse> ToDetailsAsync(
        this IApplicationDbContext db, TaskItem task, BoardScope scope, Guid userId, CancellationToken cancellationToken)
    {
        var card = (await db.LoadCardsAsync([task.Id], cancellationToken)).Single();
        var createdBy = await db.UserResponses([task.CreatedById]).FirstAsync(cancellationToken);

        return new TaskDetailsResponse(
            task.Id,
            task.ProjectId,
            task.Title,
            task.Description,
            task.Status,
            task.Priority,
            AsUtc(task.DueDate),
            task.Position,
            task.MilestoneId,
            createdBy,
            card.Assignees,
            card.Labels,
            task.Checklist.OrderBy(i => i.Position).Select(i => new TaskChecklistItemResponse(i.Id, i.Text, i.IsDone, i.Position)).ToList(),
            card.CommentCount,
            card.AttachmentCount,
            AsUtc(task.CompletedAt),
            task.CanDelete(scope, userId),
            task.CreatedAt,
            task.UpdatedAt);
    }

    /// <summary>Tasks matching the list filters. <paramref name="search"/> is a contains match on the title.</summary>
    public static IQueryable<TaskItem> Filter(
        this IQueryable<TaskItem> tasks, TaskItemStatus? status, Guid? assigneeId, Guid? labelId, string? search, Guid? milestoneId = null)
    {
        if (milestoneId is { } m)
            tasks = tasks.Where(t => t.MilestoneId == m);
        if (status is { } s)
            tasks = tasks.Where(t => t.Status == s);
        if (assigneeId is { } a)
            tasks = tasks.Where(t => t.Assignees.Any(x => x.UserId == a));
        if (labelId is { } l)
            tasks = tasks.Where(t => t.Labels.Any(x => x.LabelId == l));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            tasks = tasks.Where(t => t.Title.Contains(term));
        }

        return tasks;
    }

    // Stored as UTC; mark them so in responses, so the API writes them with a "Z"
    private static DateTime? AsUtc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
