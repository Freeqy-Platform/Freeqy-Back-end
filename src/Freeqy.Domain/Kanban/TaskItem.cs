using Freeqy.Domain.Common;
using Freeqy.Domain.Projects;
using Freeqy.Domain.Teams;

namespace Freeqy.Domain.Kanban;

/// <summary>The fixed columns of a project's board.</summary>
public enum TaskItemStatus
{
    Todo = 1,
    InProgress = 2,
    Review = 3,
    Done = 4
}

public enum TaskPriority
{
    Low = 1,
    Medium = 2,
    High = 3,
    Urgent = 4
}

/// <summary>A task was created or its content changed (details, assignees, labels, checklist).</summary>
public sealed record TaskChanged(Guid TaskId, Guid ProjectId, Guid ChangedById) : IDomainEvent;

/// <summary>A task was added to the board (raised with <see cref="TaskChanged"/>, for the activity log).</summary>
public sealed record TaskCreated(Guid TaskId, Guid ProjectId, Guid CreatedById, string Title, TaskItemStatus Status) : IDomainEvent;

/// <param name="Position">The task's new 0-based index in <paramref name="Status"/>; the other cards shift around it.</param>
/// <param name="FromStatus">The column it left (equal to <paramref name="Status"/> when it was only reordered).</param>
public sealed record TaskMoved(Guid TaskId, Guid ProjectId, Guid MovedById, TaskItemStatus Status, int Position, TaskItemStatus FromStatus) : IDomainEvent;

public sealed record TaskDeleted(Guid TaskId, Guid ProjectId, Guid DeletedById) : IDomainEvent;

/// <param name="UserIds">Only the users added by the change.</param>
public sealed record TaskAssigned(Guid TaskId, Guid ProjectId, Guid AssignedById, IReadOnlyList<Guid> UserIds) : IDomainEvent;

/// <param name="AssigneeIds">The assignees who didn't turn off the reminder get it.</param>
public sealed record TaskDueSoon(Guid TaskId, Guid ProjectId, IReadOnlyList<Guid> AssigneeIds) : IDomainEvent;

/// <summary>
/// The people of a project, for its board and milestones: members see and edit tasks, managers also delete any task,
/// manage labels and milestones; supervisors read everything and review milestones but change nothing else.
/// Built from <see cref="Project.ActorFor"/>, so the board follows the project's rules (the owning team's Owner/Admins
/// count as Owners). A board of an Archived or Completed project is read-only.
/// </summary>
public sealed class BoardScope
{
    private BoardScope(
        Guid projectId, bool isPublic, bool isReadOnly, IEnumerable<Guid> members, IEnumerable<Guid> managers, IEnumerable<Guid> supervisors)
    {
        ProjectId = projectId;
        IsPublic = isPublic;
        IsReadOnly = isReadOnly;
        Members = members.ToHashSet();
        Managers = managers.Where(Members.Contains).ToHashSet();
        Supervisors = supervisors.Where(id => !Members.Contains(id)).ToHashSet();
    }

    /// <summary>Read everything, review milestones, and comment on them. Not members.</summary>
    public IReadOnlySet<Guid> Supervisors { get; }

    public bool IsSupervisor(Guid userId) => Supervisors.Contains(userId);

    /// <summary>Members and supervisors.</summary>
    public bool CanRead(Guid userId) => IsMember(userId) || IsSupervisor(userId);

    public Guid ProjectId { get; }
    public bool IsPublic { get; }

    /// <summary>The project is Archived or Completed: reads work, every change is refused.</summary>
    public bool IsReadOnly { get; }

    public IReadOnlySet<Guid> Members { get; }

    /// <summary>Project Owner/Leads, with the owning team's Owner/Admins.</summary>
    public IReadOnlySet<Guid> Managers { get; }

    public bool IsMember(Guid userId) => Members.Contains(userId);

    public bool CanManage(Guid userId) => Managers.Contains(userId);

    public static BoardScope ForProject(Project project, Team? owningTeam)
    {
        var actors = project.Members.Select(m => m.UserId)
            .Concat(owningTeam?.Members.Select(m => m.UserId) ?? [])
            .Distinct()
            .Select(id => project.ActorFor(id, owningTeam))
            .Where(actor => actor.Role is not null)
            .ToList();

        return new BoardScope(
            project.Id,
            project.Visibility == ProjectVisibility.Public,
            project.Status is ProjectStatus.Archived or ProjectStatus.Completed,
            actors.Select(a => a.UserId),
            actors.Where(a => a.CanManage).Select(a => a.UserId),
            project.Supervisors.Select(s => s.UserId));
    }

    /// <summary>Null when <paramref name="userId"/> may change the board.</summary>
    public Error? CanChange(Guid userId) =>
        !IsMember(userId) ? TaskErrors.NotAllowed
        : IsReadOnly ? TaskErrors.BoardReadOnly
        : null;
}

/// <summary>The editable part of a task. <paramref name="DueDate"/> is UTC.</summary>
public sealed record TaskDetails(string Title, string? Description, TaskPriority Priority, DateTime? DueDate);

/// <summary>
/// A card on a project's board. Rules:
/// <list type="bullet">
/// <item>Any project member creates, edits and moves tasks; the creator (while a member) or a manager deletes them.</item>
/// <item>Assignees are project members, at most <see cref="MaxAssignees"/>. Labels come from the project.</item>
/// <item>Positions are 0-based and contiguous inside each column; moving a task renumbers the columns it touches.</item>
/// <item>Deleting is a soft delete. An Archived or Completed project makes the board read-only.</item>
/// </list>
/// </summary>
public sealed class TaskItem : Entity, IAuditable, ISoftDeletable
{
    public const int TitleMaxLength = 200;
    public const int DescriptionMaxLength = 5000;
    public const int MaxAssignees = 5;
    public const int MaxLabels = 10;
    public const int MaxChecklistItems = 50;

    /// <summary>Open (not Done) tasks per project. Checked by the handler, which counts them.</summary>
    public const int MaxOpenTasks = 500;

    private readonly List<TaskAssignee> _assignees = [];
    private readonly List<TaskItemLabel> _labels = [];
    private readonly List<TaskChecklistItem> _checklist = [];

    private TaskItem() { }

    public Guid ProjectId { get; private set; }
    public Guid CreatedById { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public TaskItemStatus Status { get; private set; }
    public TaskPriority Priority { get; private set; }

    /// <summary>UTC.</summary>
    public DateTime? DueDate { get; private set; }

    /// <summary>0-based order inside <see cref="Status"/>.</summary>
    public int Position { get; private set; }

    /// <summary>The project milestone the task counts toward, if any.</summary>
    public Guid? MilestoneId { get; private set; }

    /// <summary>When it last went to Done; null while open.</summary>
    public DateTime? CompletedAt { get; private set; }

    public DateTime? ReminderSentAt { get; private set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }

    public IReadOnlyCollection<TaskAssignee> Assignees => _assignees.AsReadOnly();
    public IReadOnlyCollection<TaskItemLabel> Labels => _labels.AsReadOnly();
    public IReadOnlyCollection<TaskChecklistItem> Checklist => _checklist.AsReadOnly();

    public bool IsOpen => Status != TaskItemStatus.Done;

    /// <summary>
    /// Creates a task at the end of <paramref name="status"/>. <paramref name="lastPosition"/> is the highest position
    /// in that column (-1 when empty). <paramref name="projectLabelIds"/> are the project's labels.
    /// </summary>
    public static Result<TaskItem> Create(
        BoardScope scope,
        Guid creatorId,
        TaskDetails details,
        TaskItemStatus status,
        IReadOnlyCollection<Guid>? assigneeIds,
        IReadOnlyCollection<Guid>? labelIds,
        IReadOnlySet<Guid> projectLabelIds,
        int lastPosition,
        DateTime now)
    {
        if (scope.CanChange(creatorId) is { } denied)
            return denied;

        if (!Enum.IsDefined(status))
            return TaskErrors.InvalidStatus;

        var task = new TaskItem
        {
            ProjectId = scope.ProjectId,
            CreatedById = creatorId,
            Status = status,
            Position = lastPosition + 1,
            CompletedAt = status == TaskItemStatus.Done ? now : null
        };
        task.SetDetails(details);

        if (assigneeIds is not null && task.ReplaceAssignees(scope, assigneeIds) is { } assigneeError)
            return assigneeError;

        if (labelIds is not null && task.ReplaceLabels(labelIds, projectLabelIds) is { } labelError)
            return labelError;

        task.Raise(new TaskChanged(task.Id, task.ProjectId, creatorId));
        task.Raise(new TaskCreated(task.Id, task.ProjectId, creatorId, task.Title, task.Status));
        var added = task._assignees.Select(a => a.UserId).ToList();
        if (added.Count > 0)
            task.Raise(new TaskAssigned(task.Id, task.ProjectId, creatorId, added));

        return task;
    }

    /// <summary>The creator while still a member, or a manager.</summary>
    public bool CanDelete(BoardScope scope, Guid userId) =>
        scope.CanManage(userId) || userId == CreatedById && scope.IsMember(userId);

    public Result Update(BoardScope scope, Guid actorId, TaskDetails details)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        if (details.DueDate != DueDate)
            ReminderSentAt = null;

        SetDetails(details);
        Raise(new TaskChanged(Id, ProjectId, actorId));
        return Result.Success();
    }

    /// <summary>Replaces the assignees. Users added by the change are notified.</summary>
    public Result Assign(BoardScope scope, Guid actorId, IReadOnlyCollection<Guid> userIds)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        var before = _assignees.Select(a => a.UserId).ToHashSet();
        if (ReplaceAssignees(scope, userIds) is { } error)
            return error;

        var added = _assignees.Select(a => a.UserId).Where(id => !before.Contains(id)).ToList();
        Raise(new TaskChanged(Id, ProjectId, actorId));
        if (added.Count > 0)
            Raise(new TaskAssigned(Id, ProjectId, actorId, added));

        return Result.Success();
    }

    /// <summary>Links the task to a milestone of its project (the handler checks that), or unlinks it with null.</summary>
    public Result LinkMilestone(BoardScope scope, Guid actorId, Guid? milestoneId)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        MilestoneId = milestoneId;
        Raise(new TaskChanged(Id, ProjectId, actorId));
        return Result.Success();
    }

    public Result SetLabels(BoardScope scope, Guid actorId, IReadOnlyCollection<Guid> labelIds, IReadOnlySet<Guid> projectLabelIds)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        if (ReplaceLabels(labelIds, projectLabelIds) is { } error)
            return error;

        Raise(new TaskChanged(Id, ProjectId, actorId));
        return Result.Success();
    }

    /// <summary>
    /// Moves the task to index <paramref name="position"/> of <paramref name="status"/> (clamped to the column).
    /// <paramref name="board"/> holds the live tasks of the project's columns involved (this one included);
    /// their positions are renumbered.
    /// </summary>
    public Result Move(BoardScope scope, Guid actorId, TaskItemStatus status, int position, IReadOnlyCollection<TaskItem> board, DateTime now)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        if (!Enum.IsDefined(status))
            return TaskErrors.InvalidStatus;

        if (position < 0)
            return TaskErrors.InvalidPosition;

        var source = Status;
        var target = board.Where(t => t.Status == status && t.Id != Id).OrderBy(t => t.Position).ThenBy(t => t.CreatedAt).ToList();
        var index = Math.Min(position, target.Count);
        target.Insert(index, this);

        if (status != source)
        {
            Renumber(board.Where(t => t.Status == source && t.Id != Id).OrderBy(t => t.Position).ThenBy(t => t.CreatedAt));
            CompletedAt = status == TaskItemStatus.Done ? now : null;
            Status = status;
        }

        Renumber(target);
        Raise(new TaskMoved(Id, ProjectId, actorId, Status, index, source));
        return Result.Success();
    }

    public Result Delete(BoardScope scope, Guid actorId)
    {
        if (!CanDelete(scope, actorId))
            return scope.IsMember(actorId) ? TaskErrors.CannotDelete : TaskErrors.NotAllowed;

        if (scope.IsReadOnly)
            return TaskErrors.BoardReadOnly;

        Raise(new TaskDeleted(Id, ProjectId, actorId));
        return Result.Success();
    }

    public Result<TaskChecklistItem> AddChecklistItem(BoardScope scope, Guid actorId, string text)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        if (_checklist.Count >= MaxChecklistItems)
            return TaskErrors.TooManyChecklistItems;

        var position = _checklist.Count == 0 ? 0 : _checklist.Max(i => i.Position) + 1;
        var item = TaskChecklistItem.Create(Id, text, position);
        _checklist.Add(item);
        Raise(new TaskChanged(Id, ProjectId, actorId));
        return item;
    }

    public Result UpdateChecklistItem(BoardScope scope, Guid actorId, Guid itemId, string text, bool isDone)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        var item = _checklist.FirstOrDefault(i => i.Id == itemId);
        if (item is null)
            return TaskErrors.ChecklistItemNotFound;

        item.Update(text, isDone);
        Raise(new TaskChanged(Id, ProjectId, actorId));
        return Result.Success();
    }

    public Result RemoveChecklistItem(BoardScope scope, Guid actorId, Guid itemId)
    {
        if (scope.CanChange(actorId) is { } denied)
            return denied;

        if (_checklist.RemoveAll(i => i.Id == itemId) == 0)
            return TaskErrors.ChecklistItemNotFound;

        Raise(new TaskChanged(Id, ProjectId, actorId));
        return Result.Success();
    }

    /// <summary>Takes people who are no longer project members off the task. Returns how many were removed.</summary>
    public int RemoveAssigneesOutside(BoardScope scope) => _assignees.RemoveAll(a => !scope.IsMember(a.UserId));

    /// <summary>A label was deleted from the project.</summary>
    public bool RemoveLabel(Guid labelId) => _labels.RemoveAll(l => l.LabelId == labelId) > 0;

    /// <summary>
    /// Marks the reminder as sent when an open task is due within <paramref name="lead"/> and none was sent yet.
    /// Returns false when no reminder is due.
    /// </summary>
    public bool SendReminderIfDue(DateTime now, TimeSpan lead)
    {
        if (!IsOpen || DueDate is not { } due || ReminderSentAt is not null || due <= now || due > now + lead)
            return false;

        ReminderSentAt = now;
        Raise(new TaskDueSoon(Id, ProjectId, _assignees.Select(a => a.UserId).ToList()));
        return true;
    }

    private Error? ReplaceAssignees(BoardScope scope, IReadOnlyCollection<Guid> userIds)
    {
        var wanted = userIds.ToHashSet();
        if (wanted.Count > MaxAssignees)
            return TaskErrors.TooManyAssignees;

        if (!wanted.All(scope.IsMember))
            return TaskErrors.AssigneeNotMember;

        _assignees.RemoveAll(a => !wanted.Contains(a.UserId));
        foreach (var userId in wanted.Where(id => _assignees.All(a => a.UserId != id)))
            _assignees.Add(TaskAssignee.Create(Id, userId));

        return null;
    }

    private Error? ReplaceLabels(IReadOnlyCollection<Guid> labelIds, IReadOnlySet<Guid> projectLabelIds)
    {
        var wanted = labelIds.ToHashSet();
        if (wanted.Count > MaxLabels)
            return TaskErrors.TooManyLabels;

        if (!wanted.All(projectLabelIds.Contains))
            return TaskErrors.LabelNotFound;

        _labels.RemoveAll(l => !wanted.Contains(l.LabelId));
        foreach (var labelId in wanted.Where(id => _labels.All(l => l.LabelId != id)))
            _labels.Add(TaskItemLabel.Create(Id, labelId));

        return null;
    }

    private void SetDetails(TaskDetails details)
    {
        Title = details.Title.Trim();
        Description = string.IsNullOrWhiteSpace(details.Description) ? null : details.Description.Trim();
        Priority = details.Priority;
        DueDate = details.DueDate;
    }

    private static void Renumber(IEnumerable<TaskItem> column)
    {
        var position = 0;
        foreach (var task in column)
            task.Position = position++;
    }
}

public sealed class TaskAssignee : Entity
{
    private TaskAssignee() { }

    public Guid TaskId { get; private set; }
    public Guid UserId { get; private set; }

    internal static TaskAssignee Create(Guid taskId, Guid userId) => new() { TaskId = taskId, UserId = userId };
}

public sealed class TaskItemLabel : Entity
{
    private TaskItemLabel() { }

    public Guid TaskId { get; private set; }
    public Guid LabelId { get; private set; }

    internal static TaskItemLabel Create(Guid taskId, Guid labelId) => new() { TaskId = taskId, LabelId = labelId };
}

public sealed class TaskChecklistItem : Entity
{
    public const int TextMaxLength = 300;

    private TaskChecklistItem() { }

    public Guid TaskId { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public bool IsDone { get; private set; }
    public int Position { get; private set; }

    internal static TaskChecklistItem Create(Guid taskId, string text, int position) =>
        new() { TaskId = taskId, Text = text.Trim(), Position = position };

    internal void Update(string text, bool isDone)
    {
        Text = text.Trim();
        IsDone = isDone;
    }
}

public static class TaskErrors
{
    public static readonly Error NotFound = Error.NotFound("Task.NotFound", "Task not found.");
    public static readonly Error NotAllowed = Error.Forbidden("Task.NotAllowed", "Only project members can do this with the board.");
    public static readonly Error CannotDelete = Error.Forbidden("Task.CannotDelete", "Only the task's creator or a project manager can delete it.");
    public static readonly Error BoardReadOnly = Error.Conflict("Task.BoardReadOnly", "The project is archived or completed, so its board is read-only.");
    public static readonly Error TooManyOpenTasks = Error.Conflict("Task.TooManyOpenTasks", $"A project can have at most {TaskItem.MaxOpenTasks} open tasks.");
    public static readonly Error TooManyAssignees = Error.Validation("Task.TooManyAssignees", $"A task can have at most {TaskItem.MaxAssignees} assignees.");
    public static readonly Error AssigneeNotMember = Error.Validation("Task.AssigneeNotMember", "Assignees must be members of the project.");
    public static readonly Error TooManyLabels = Error.Validation("Task.TooManyLabels", $"A task can have at most {TaskItem.MaxLabels} labels.");
    public static readonly Error LabelNotFound = Error.Validation("Task.LabelNotFound", "Labels must belong to the project.");
    public static readonly Error InvalidStatus = Error.Validation("Task.InvalidStatus", "Status must be Todo, InProgress, Review or Done.");
    public static readonly Error InvalidPosition = Error.Validation("Task.InvalidPosition", "Position can't be negative.");
    public static readonly Error TooManyChecklistItems = Error.Conflict("Task.TooManyChecklistItems", $"A task can have at most {TaskItem.MaxChecklistItems} checklist items.");
    public static readonly Error ChecklistItemNotFound = Error.NotFound("Task.ChecklistItemNotFound", "Checklist item not found.");
}
